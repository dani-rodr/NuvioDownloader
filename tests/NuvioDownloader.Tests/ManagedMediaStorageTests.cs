using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Core.Storage;
using NuvioDownloader.Infrastructure.Configuration;
using NuvioDownloader.Infrastructure.Storage;
using NuvioDownloader.Infrastructure.Maintenance;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NuvioDownloader.Infrastructure.Library;

namespace NuvioDownloader.Tests;

public sealed class ManagedMediaStorageTests
{
    [Fact]
    public async Task DeleteManagedMovieAsync_RefusesUnregisteredExistingFiles()
    {
        var root = CreateTestRoot();
        try
        {
            var media = Path.Combine(root, "media");
            Directory.CreateDirectory(media);
            var unrelatedFile = Path.Combine(media, "Existing library movie.mkv");
            await File.WriteAllTextAsync(unrelatedFile, "keep");
            var storage = await CreateStorageAsync(root);

            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.DeleteManagedMovieAsync("tt-unmanaged"));

            Assert.True(File.Exists(unrelatedFile));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PublishAndDelete_OnlyTouchesRegisteredManagedCopy()
    {
        var root = CreateTestRoot();
        try
        {
            var media = Path.Combine(root, "media");
            Directory.CreateDirectory(media);
            var unrelatedFile = Path.Combine(media, "Existing library movie.mkv");
            await File.WriteAllTextAsync(unrelatedFile, "keep");
            var storage = await CreateStorageAsync(root);
            var movie = new SavedMovie("library-row", "tt1234567", "A Test Movie", "2026", DateTimeOffset.UtcNow, null, null);
            var candidate = new DownloadCandidate(new Uri("https://example.invalid/movie.mkv"), "movie.mkv", "test", 4, true, false, new Dictionary<string, string>());
            var stagingPath = storage.CreateStagingPath(movie.ContentId);
            await File.WriteAllBytesAsync(stagingPath, [1, 2, 3, 4]);

            var managed = await storage.PublishAsync(movie, candidate, stagingPath, 4);
            await storage.DeleteManagedMovieAsync(movie.ContentId);

            Assert.False(File.Exists(managed.FullPath));
            Assert.True(File.Exists(unrelatedFile));
            Assert.Empty(await storage.GetManagedMoviesAsync());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DeleteManagedMovieAsync_RefusesChangedRegisteredFile()
    {
        var root = CreateTestRoot();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "media"));
            var storage = await CreateStorageAsync(root);
            var movie = new SavedMovie("library-row", "tt7654321", "Replacement Test", "2026", DateTimeOffset.UtcNow, null, null);
            var candidate = new DownloadCandidate(new Uri("https://example.invalid/movie.mkv"), "movie.mkv", "test", 4, true, false, new Dictionary<string, string>());
            var stagingPath = storage.CreateStagingPath(movie.ContentId);
            await File.WriteAllBytesAsync(stagingPath, [1, 2, 3, 4]);
            var managed = await storage.PublishAsync(movie, candidate, stagingPath, 4);
            await File.WriteAllBytesAsync(managed.FullPath, [1, 2, 3, 4, 5]);

            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.DeleteManagedMovieAsync(movie.ContentId));

            Assert.True(File.Exists(managed.FullPath));
            Assert.Single(await storage.GetManagedMoviesAsync());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GetSnapshotAsync_RequiresMatchingMarkersForProductionStorage()
    {
        var root = CreateTestRoot();
        try
        {
            var mediaRoot = Path.Combine(root, "media");
            var stagingRoot = Path.Combine(root, "staging");
            Directory.CreateDirectory(mediaRoot);
            Directory.CreateDirectory(stagingRoot);
            var storage = await CreateStorageAsync(root, requireStorageMarkers: true, storageId: "kingston-test");

            await Assert.ThrowsAsync<StorageUnavailableException>(() => storage.GetSnapshotAsync());

            await File.WriteAllTextAsync(Path.Combine(mediaRoot, ".nuvio-storage-id"), "kingston-test");
            await File.WriteAllTextAsync(Path.Combine(stagingRoot, ".nuvio-storage-id"), "wrong-storage");
            await Assert.ThrowsAsync<StorageUnavailableException>(() => storage.GetSnapshotAsync());

            await File.WriteAllTextAsync(Path.Combine(stagingRoot, ".nuvio-storage-id"), "kingston-test");
            var snapshot = await storage.GetSnapshotAsync();
            Assert.Equal(mediaRoot, snapshot.MediaRoot);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CreateStagingPath_DoesNotCreateFallbackWhenMarkersAreRequired()
    {
        var root = CreateTestRoot();
        try
        {
            var mediaRoot = Path.Combine(root, "media");
            var stagingRoot = Path.Combine(root, "staging");
            var storage = await CreateStorageAsync(root, requireStorageMarkers: true, storageId: "expected-id");

            Assert.Throws<StorageUnavailableException>(() => storage.CreateStagingPath("tt-test"));

            Assert.False(Directory.Exists(mediaRoot));
            Assert.False(Directory.Exists(stagingRoot));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GetManagedMoviesAsync_ImportsLegacyRegistryAndKeepsRollbackProjection()
    {
        var root = CreateTestRoot();
        try
        {
            var media = Path.Combine(root, "media");
            var state = Path.Combine(root, "state");
            Directory.CreateDirectory(media);
            Directory.CreateDirectory(state);
            var path = Path.Combine(media, "Legacy Movie.mkv");
            var downloadedAt = DateTimeOffset.UtcNow;
            await File.WriteAllTextAsync(path, "managed data");
            var timestamp = File.GetLastWriteTimeUtc(path);
            var legacy = new[]
            {
                new ManagedMovieFile("tt-legacy", "Legacy Movie", Path.GetFileName(path), path,
                    new FileInfo(path).Length, downloadedAt, timestamp)
            };
            await File.WriteAllTextAsync(Path.Combine(state, "managed-movies.json"),
                System.Text.Json.JsonSerializer.Serialize(legacy, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
            var storage = await CreateStorageAsync(root);

            var imported = await storage.GetManagedMoviesAsync();

            Assert.Equal(legacy, imported);
            var projection = await File.ReadAllTextAsync(Path.Combine(state, "managed-movies.json"));
            Assert.Contains("tt-legacy", projection, StringComparison.Ordinal);
            await storage.DeleteManagedMovieAsync("tt-legacy");
            Assert.False(File.Exists(path));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GetManagedMoviesAsync_RefusesCorruptLegacyRegistryWithoutDatabaseAuthority()
    {
        var root = CreateTestRoot();
        try
        {
            var state = Path.Combine(root, "state");
            Directory.CreateDirectory(state);
            await File.WriteAllTextAsync(Path.Combine(state, "managed-movies.json"), "{broken");
            var storage = await CreateStorageAsync(root);

            await Assert.ThrowsAsync<InvalidDataException>(() => storage.GetManagedMoviesAsync());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GetManagedMoviesAsync_RepairsCorruptProjectionFromConsistentSqliteRegistry()
    {
        var root = CreateTestRoot();
        try
        {
            var media = Path.Combine(root, "media");
            Directory.CreateDirectory(media);
            var storage = await CreateStorageAsync(root);
            var movie = new SavedMovie("library-row", "tt5678901", "Projection Repair", "2026", DateTimeOffset.UtcNow, null, null);
            var candidate = new DownloadCandidate(new Uri("https://example.invalid/movie.mkv"), "movie.mkv", "test", 4, true, false, new Dictionary<string, string>());
            var stagingPath = storage.CreateStagingPath(movie.ContentId);
            await File.WriteAllBytesAsync(stagingPath, [1, 2, 3, 4]);
            var published = await storage.PublishAsync(movie, candidate, stagingPath, 4);
            await File.WriteAllTextAsync(Path.Combine(root, "state", "managed-movies.json"), "{broken");

            var restored = await storage.GetManagedMoviesAsync();

            Assert.Equal(published.ContentId, Assert.Single(restored).ContentId);
            Assert.Contains("tt5678901", await File.ReadAllTextAsync(Path.Combine(root, "state", "managed-movies.json")), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<ManagedMediaStorage> CreateStorageAsync(string root, bool requireStorageMarkers = false, string storageId = "")
    {
        var stateRoot = Path.Combine(root, "state");
        Directory.CreateDirectory(stateRoot);
        var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(stateRoot, "nuvio.db"), Pooling = false
        }.ToString();
        var generations = new CacheGenerationStore(stateRoot, "profile-test", "source-test");
        var options = new DbContextOptionsBuilder<LibraryDbContext>().UseSqlite(connectionString).Options;
        var factory = new TestContextFactory(options, generations);
        await new LibraryDatabaseInitializer(factory, Options.Create(new LibraryCheckOptions()),
            NullLogger<LibraryDatabaseInitializer>.Instance).StartAsync(CancellationToken.None);
        var mediaOptions = Options.Create(new MediaOptions
        {
            MediaRoot = Path.Combine(root, "media"),
            StagingRoot = Path.Combine(root, "staging"),
            StateRoot = stateRoot,
            MinimumFreeSpaceBytes = 0,
            RequireStorageMarkers = requireStorageMarkers,
            StorageId = storageId
        });
        var registry = new SqliteManagedMovieRegistry(factory, mediaOptions);
        return new ManagedMediaStorage(mediaOptions, new MaintenanceGate(), registry);
    }

    private sealed class TestContextFactory(DbContextOptions<LibraryDbContext> options, CacheGenerationStore generations)
        : IDbContextFactory<LibraryDbContext>
    {
        public LibraryDbContext CreateDbContext() => new(options, generations);
        public Task<LibraryDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private static string CreateTestRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nuvio-downloader-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }
}
