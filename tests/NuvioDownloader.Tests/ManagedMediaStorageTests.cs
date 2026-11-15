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
    public async Task PublishAutomatically_PersistsAutomaticOwnershipAndNuvioSavedDate()
    {
        var root = CreateTestRoot();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "media"));
            var storage = await CreateStorageAsync(root);
            var addedAt = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
            var movie = new SavedMovie("library-row", "tt1234568", "Automatically Managed", "2023", addedAt, null, null);
            var candidate = new DownloadCandidate(new Uri("https://example.invalid/movie.mkv"), "movie.mkv", "test", 4, true, false, new Dictionary<string, string>());
            var stagingPath = storage.CreateStagingPath(movie.ContentId);
            await File.WriteAllBytesAsync(stagingPath, [1, 2, 3, 4]);

            await storage.PublishAutomaticallyAsync(movie, candidate, stagingPath, 4);
            var persisted = Assert.Single(await storage.GetManagedMoviesAsync());

            Assert.True(persisted.IsAutomaticallyManaged);
            Assert.Equal(addedAt, persisted.NuvioAddedAt);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task SetAutoManageMissingPolls_PersistsConfirmationsForManualManagedFiles()
    {
        var root = CreateTestRoot();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "media"));
            var storage = await CreateStorageAsync(root);
            var movie = new SavedMovie("library-row", "tt1234570", "Manual Download", "2024", DateTimeOffset.UtcNow, null, null);
            var candidate = new DownloadCandidate(new Uri("https://example.invalid/movie.mkv"), "movie.mkv", "test", 4, true, false, new Dictionary<string, string>());
            var stagingPath = storage.CreateStagingPath(movie.ContentId);
            await File.WriteAllBytesAsync(stagingPath, [1, 2, 3, 4]);
            var published = await storage.PublishAsync(movie, candidate, stagingPath, 4);

            await storage.SetAutoManageMissingPollsAsync(movie.ContentId, 1);
            var firstConfirmation = Assert.Single(await storage.GetManagedMoviesAsync());
            Assert.False(firstConfirmation.IsAutomaticallyManaged);
            Assert.Equal(1, firstConfirmation.AutoManageMissingPolls);

            await storage.SetAutoManageMissingPollsAsync(movie.ContentId, 2);
            var secondConfirmation = Assert.Single(await storage.GetManagedMoviesAsync());
            Assert.False(secondConfirmation.IsAutomaticallyManaged);
            Assert.Equal(2, secondConfirmation.AutoManageMissingPolls);
            Assert.True(File.Exists(published.FullPath));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task PublishWithProgress_ReportsCopyBytesBeforeFinishing()
    {
        var root = CreateTestRoot();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "media"));
            var storage = await CreateStorageAsync(root);
            var movie = new SavedMovie("library-row", "tt1234569", "Copy Progress", "2024", DateTimeOffset.UtcNow, null, null);
            var sizeBytes = 4 * 1024 * 1024 + 123;
            var candidate = new DownloadCandidate(new Uri("https://example.invalid/movie.mkv"), "movie.mkv", "test", sizeBytes, true, false, new Dictionary<string, string>());
            var stagingPath = storage.CreateStagingPath(movie.ContentId);
            await File.WriteAllBytesAsync(stagingPath, new byte[sizeBytes]);
            var reportedBytes = new List<long>();
            var finishingCalled = false;

            var published = await storage.PublishWithProgressAsync(movie, candidate, stagingPath, sizeBytes,
                reportedBytes.Add, () => finishingCalled = true);

            Assert.True(reportedBytes.Count >= 2);
            Assert.True(reportedBytes[0] >= 2 * 1024 * 1024);
            Assert.Equal(sizeBytes, reportedBytes[^1]);
            Assert.True(reportedBytes.Zip(reportedBytes.Skip(1), (left, right) => left <= right).All(isMonotonic => isMonotonic));
            Assert.True(finishingCalled);
            Assert.True(File.Exists(published.FullPath));
        }
        finally { Directory.Delete(root, recursive: true); }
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
    public async Task PreviewDeletion_InSharedMediaRootListsOnlyMovieAndBoundSidecars()
    {
        var root = CreateTestRoot();
        try
        {
            var fixture = await CreateStorageFixtureAsync(root);
            var media = Path.Combine(root, "media");
            Directory.CreateDirectory(media);
            var video = Path.Combine(media, "Managed Film [tt2468101].mkv");
            var subtitle = Path.Combine(media, "Managed Film [tt2468101].en.srt");
            var poster = Path.Combine(media, "Managed Film [tt2468101]-poster.jpg");
            var genericPoster = Path.Combine(media, "poster.jpg");
            var otherMovie = Path.Combine(media, "Another Film.mkv");
            await File.WriteAllTextAsync(video, "managed video");
            await File.WriteAllTextAsync(subtitle, "subtitle");
            await File.WriteAllTextAsync(poster, "artwork");
            await File.WriteAllTextAsync(genericPoster, "shared poster");
            await File.WriteAllTextAsync(otherMovie, "other movie");
            await fixture.Registry.WriteAsync([Record("tt2468101", video)]);

            var plan = await fixture.Storage.PreviewManagedMovieDeletionAsync("tt2468101");

            Assert.False(plan.DeletesFolder);
            Assert.Equal(new[] { Path.GetFileName(video), Path.GetFileName(poster), Path.GetFileName(subtitle) }
                .Order(StringComparer.Ordinal), plan.FileNames);
            var result = await fixture.Storage.DeleteManagedMovieAsync("tt2468101", plan.Token);

            Assert.True(result.Succeeded);
            Assert.False(File.Exists(video));
            Assert.False(File.Exists(subtitle));
            Assert.False(File.Exists(poster));
            Assert.True(File.Exists(genericPoster));
            Assert.True(File.Exists(otherMovie));
            Assert.Empty(await fixture.Storage.GetManagedMoviesAsync());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PreviewDeletion_DedicatedMovieFolderListsAndDeletesAllContents()
    {
        var root = CreateTestRoot();
        try
        {
            var fixture = await CreateStorageFixtureAsync(root);
            var folder = Path.Combine(root, "media", "Managed Film");
            Directory.CreateDirectory(folder);
            var video = Path.Combine(folder, "movie.mkv");
            var subtitle = Path.Combine(folder, "movie.en.srt");
            var metadata = Path.Combine(folder, "movie.nfo");
            var attachment = Path.Combine(folder, "associated-extra.bin");
            await File.WriteAllTextAsync(video, "video");
            await File.WriteAllTextAsync(subtitle, "subtitle");
            await File.WriteAllTextAsync(metadata, "metadata");
            await File.WriteAllTextAsync(attachment, "folder content covered by confirmation");
            await fixture.Registry.WriteAsync([Record("tt1357911", video)]);

            var plan = await fixture.Storage.PreviewManagedMovieDeletionAsync("tt1357911");

            Assert.True(plan.DeletesFolder);
            Assert.Equal(4, plan.FileNames.Count);
            var result = await fixture.Storage.DeleteManagedMovieAsync("tt1357911", plan.Token);

            Assert.True(result.DeletedFolder);
            Assert.False(Directory.Exists(folder));
            Assert.Empty(await fixture.Storage.GetManagedMoviesAsync());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ConfirmedDeletion_RefusesWhenAssociatedFileChanges()
    {
        var root = CreateTestRoot();
        try
        {
            var fixture = await CreateStorageFixtureAsync(root);
            var media = Path.Combine(root, "media");
            Directory.CreateDirectory(media);
            var video = Path.Combine(media, "Managed Film [tt1122334].mkv");
            var subtitle = Path.Combine(media, "Managed Film [tt1122334].srt");
            await File.WriteAllTextAsync(video, "managed video");
            await File.WriteAllTextAsync(subtitle, "before");
            await fixture.Registry.WriteAsync([Record("tt1122334", video)]);
            var plan = await fixture.Storage.PreviewManagedMovieDeletionAsync("tt1122334");
            await File.WriteAllTextAsync(subtitle, "changed after preview");

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.Storage.DeleteManagedMovieAsync("tt1122334", plan.Token));

            Assert.True(File.Exists(video));
            Assert.True(File.Exists(subtitle));
            Assert.Single(await fixture.Storage.GetManagedMoviesAsync());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PreviewDeletion_DoesNotIncludeNestedSymlinkInSharedPathPlan()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = CreateTestRoot();
        try
        {
            var fixture = await CreateStorageFixtureAsync(root);
            var folder = Path.Combine(root, "media", "Managed Film");
            var outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(folder);
            Directory.CreateDirectory(outside);
            var video = Path.Combine(folder, "movie.mkv");
            var outsideFile = Path.Combine(outside, "keep.txt");
            await File.WriteAllTextAsync(video, "video");
            await File.WriteAllTextAsync(outsideFile, "must remain");
            Directory.CreateSymbolicLink(Path.Combine(folder, "linked"), outside);
            await fixture.Registry.WriteAsync([Record("tt9988776", video)]);

            var plan = await fixture.Storage.PreviewManagedMovieDeletionAsync("tt9988776");

            Assert.False(plan.DeletesFolder);
            Assert.Equal([Path.GetRelativePath(Path.Combine(root, "media"), video)], plan.FileNames);
            Assert.True(File.Exists(video));
            Assert.True(File.Exists(outsideFile));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PreviewDeletion_RefusesDanglingRegisteredSymlink()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = CreateTestRoot();
        try
        {
            var fixture = await CreateStorageFixtureAsync(root);
            var media = Path.Combine(root, "media");
            Directory.CreateDirectory(media);
            var video = Path.Combine(media, "Managed Film.mkv");
            File.CreateSymbolicLink(video, Path.Combine(root, "missing-target.mkv"));
            await fixture.Registry.WriteAsync([Record("tt9988777", video)]);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.Storage.PreviewManagedMovieDeletionAsync("tt9988777"));

            Assert.True((File.GetAttributes(video) & FileAttributes.ReparsePoint) != 0);
            Assert.Single(await fixture.Storage.GetManagedMoviesAsync());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task IsMediaFilePresentAsync_VerifiesFilesAndRejectsUnsafePaths()
    {
        var root = CreateTestRoot();
        try
        {
            var fixture = await CreateStorageFixtureAsync(root);
            var media = Path.Combine(root, "media");
            Directory.CreateDirectory(media);
            await File.WriteAllTextAsync(Path.Combine(media, "present.mkv"), "video");

            Assert.Equal(MediaFileAvailability.Present, await fixture.Storage.GetMediaFileAvailabilityAsync("present.mkv"));
            Assert.Equal(MediaFileAvailability.Missing, await fixture.Storage.GetMediaFileAvailabilityAsync("missing.mkv"));
            Assert.Equal(MediaFileAvailability.Unknown, await fixture.Storage.GetMediaFileAvailabilityAsync("../outside.mkv"));
            Assert.Equal(MediaFileAvailability.Unknown, await fixture.Storage.GetMediaFileAvailabilityAsync(Path.Combine(media, "present.mkv")));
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
    public async Task GetManagedMoviesAsync_ImportsLegacyRegistryAndRemovesJsonStore()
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
            Assert.False(File.Exists(Path.Combine(state, "managed-movies.json")));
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
    public async Task GetManagedMoviesAsync_UsesSqliteAndRemovesStaleProjection()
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
            Assert.False(File.Exists(Path.Combine(root, "state", "managed-movies.json")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<ManagedMediaStorage> CreateStorageAsync(string root, bool requireStorageMarkers = false, string storageId = "") =>
        (await CreateStorageFixtureAsync(root, requireStorageMarkers, storageId)).Storage;

    private static async Task<StorageFixture> CreateStorageFixtureAsync(string root, bool requireStorageMarkers = false, string storageId = "")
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
        return new StorageFixture(new ManagedMediaStorage(mediaOptions, new MaintenanceGate(), registry), registry);
    }

    private static ManagedMovieFile Record(string contentId, string path) => new(contentId, "Managed Film",
        Path.GetFileName(path), path, new FileInfo(path).Length, DateTimeOffset.UtcNow, File.GetLastWriteTimeUtc(path));

    private sealed record StorageFixture(ManagedMediaStorage Storage, SqliteManagedMovieRegistry Registry);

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
