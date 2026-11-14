using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Core.Storage;
using NuvioDownloader.Infrastructure.Configuration;
using NuvioDownloader.Infrastructure.Storage;
using NuvioDownloader.Infrastructure.Maintenance;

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
            var storage = CreateStorage(root);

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
            var storage = CreateStorage(root);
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
            var storage = CreateStorage(root);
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
            var storage = CreateStorage(root, requireStorageMarkers: true, storageId: "kingston-test");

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
            var storage = CreateStorage(root, requireStorageMarkers: true, storageId: "expected-id");

            Assert.Throws<StorageUnavailableException>(() => storage.CreateStagingPath("tt-test"));

            Assert.False(Directory.Exists(mediaRoot));
            Assert.False(Directory.Exists(stagingRoot));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static ManagedMediaStorage CreateStorage(string root, bool requireStorageMarkers = false, string storageId = "") => new(Options.Create(new MediaOptions
    {
        MediaRoot = Path.Combine(root, "media"),
        StagingRoot = Path.Combine(root, "staging"),
        StateRoot = Path.Combine(root, "state"),
        MinimumFreeSpaceBytes = 0,
        RequireStorageMarkers = requireStorageMarkers,
        StorageId = storageId
    }), new MaintenanceGate());

    private static string CreateTestRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nuvio-downloader-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }
}
