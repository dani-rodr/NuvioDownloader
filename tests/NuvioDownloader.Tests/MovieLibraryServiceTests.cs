using NuvioDownloader.Application.Movies;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Core.Storage;
using NuvioDownloader.Core.Jellyfin;

namespace NuvioDownloader.Tests;

public sealed class MovieLibraryServiceTests
{
    [Fact]
    public async Task GetMoviesAsync_SortsNewestFirstAndMergesManagedCopies()
    {
        var newest = Movie("tt-new", DateTimeOffset.UtcNow);
        var older = Movie("tt-old", DateTimeOffset.UtcNow.AddDays(-1));
        var managed = new ManagedMovieFile(
            older.ContentId,
            older.Title,
            "Old Movie [tt-old].mkv",
            "/media/Old Movie [tt-old].mkv",
            123,
            DateTimeOffset.UtcNow,
            DateTime.UtcNow,
            true);
        var service = new MovieLibraryService(
            new FakeLibrarySnapshotStore([older, newest]),
            new FakeStorage([managed]));

        var result = await service.GetMoviesAsync();

        Assert.Equal([newest, older], result.Select(item => item.Movie));
        Assert.Null(result[0].ManagedFile);
        Assert.Equal(managed, result[1].ManagedFile);
    }

    [Fact]
    public async Task QueryMoviesAsync_FiltersBeforePagingAndClampsBounds()
    {
        var newest = Movie("tt-new", DateTimeOffset.UtcNow);
        var older = Movie("tt-old", DateTimeOffset.UtcNow.AddDays(-1));
        var service = new MovieLibraryService(new FakeLibrarySnapshotStore([older, newest]), new FakeStorage([]));

        var page = await service.QueryMoviesAsync(-5, 500, "tt-", savedOnly: true);

        Assert.Equal(0, page.Offset);
        Assert.Equal(200, page.Limit);
        Assert.Equal(2, page.Total);
        Assert.Equal([newest, older], page.Items.Select(item => item.Movie));
    }

    [Fact]
    public void CombineLibraryMovies_DoesNotTreatJellyfinMembershipAsFileAvailability()
    {
        var saved = Movie("tt123", DateTimeOffset.UtcNow);
        var unavailableRegistry = new ManagedMovieFile(saved.ContentId, saved.Title, "movie.mkv", "/media/movie.mkv", 123,
            DateTimeOffset.UtcNow, DateTime.UtcNow, IsPresent: false);
        var local = new JellyfinMovie("tt123", "item-1", "Local title", "2020", DateTimeOffset.UtcNow,
            null, null, DateTimeOffset.UtcNow);

        var result = MovieLibraryService.CombineLibraryMovies([saved], [unavailableRegistry], [local]);

        var merged = Assert.Single(result);
        Assert.True(merged.IsSaved);
        Assert.True(merged.IsInJellyfin);
        Assert.False(merged.IsDownloaded);
        Assert.True(merged.IsLocalAvailabilityKnown);
        Assert.Equal("item-1", merged.JellyfinItemId);
        Assert.Same(unavailableRegistry, merged.ManagedFile);
    }

    [Fact]
    public void CombineLibraryMovies_DoesNotMergeJellyfinOnlyMovieByTitle()
    {
        var saved = new SavedMovie("tt-nuvio", "tt111", "Same title", "2020", DateTimeOffset.UtcNow, null, null);
        var jellyfin = new JellyfinMovie("tt222", "item-2", "Same title", "2020", DateTimeOffset.UtcNow,
            null, null, DateTimeOffset.UtcNow);

        var result = MovieLibraryService.CombineLibraryMovies([saved], [], [jellyfin]);

        Assert.Equal(2, result.Count);
        Assert.Single(result, movie => movie.IsSaved && !movie.IsDownloaded);
        Assert.Single(result, movie => movie.IsInJellyfin && !movie.IsDownloaded && !movie.IsLocalAvailabilityKnown);
    }

    [Fact]
    public void CombineLibraryMovies_MatchesJellyfinOnlyMovieToManagedRecordByMappedPath()
    {
        var managed = new ManagedMovieFile("tt-managed", "Local movie", "Local movie.mkv",
            "/media/Local movie.mkv", 123, DateTimeOffset.UtcNow, DateTime.UtcNow);
        var jellyfin = new JellyfinMovie("jellyfin:item-3", "item-3", "Local movie", "2020",
            DateTimeOffset.UtcNow, null, null, DateTimeOffset.UtcNow, "Local movie.mkv");

        var result = MovieLibraryService.CombineLibraryMovies([], [managed], [jellyfin], "/media",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { jellyfin.JellyfinItemId });

        var item = Assert.Single(result);
        Assert.False(item.IsSaved);
        Assert.True(item.IsInJellyfin);
        Assert.Equal(managed, item.ManagedFile);
        Assert.True(item.IsDownloaded);
    }

    [Fact]
    public void CombineLibraryMovies_TreatsDeletedTombstoneAsKnownAbsentButNotInJellyfin()
    {
        var saved = Movie("tt-deleted", DateTimeOffset.UtcNow);
        var tombstone = new JellyfinMovie("tt-deleted", "item-deleted", "Deleted movie", "2020",
            DateTimeOffset.UtcNow, null, null, DateTimeOffset.UtcNow, "Deleted movie.mkv", IsLocallyDeleted: true);

        var item = Assert.Single(MovieLibraryService.CombineLibraryMovies([saved], [], [tombstone], "/media"));

        Assert.False(item.IsInJellyfin);
        Assert.False(item.IsDownloaded);
        Assert.True(item.IsLocalAvailabilityKnown);
    }

    [Fact]
    public void CombineLibraryMovies_ExposesVerifiedMissingFileForNotDownloadedFilter()
    {
        var saved = Movie("tt-missing", DateTimeOffset.UtcNow);
        var jellyfin = new JellyfinMovie("tt-missing", "item-missing", "Missing movie", "2020",
            DateTimeOffset.UtcNow, null, null, DateTimeOffset.UtcNow, "Missing movie.mkv");
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { jellyfin.JellyfinItemId };

        var item = Assert.Single(MovieLibraryService.CombineLibraryMovies([saved], [], [jellyfin], "/media",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase), known));

        Assert.True(item.IsSaved);
        Assert.True(item.IsInJellyfin);
        Assert.True(item.IsLocalAvailabilityKnown);
        Assert.False(item.IsDownloaded);
    }

    [Fact]
    public void CombineLibraryMovies_HidesConfirmedMissingUnsavedJellyfinOnlyItem()
    {
        var jellyfin = new JellyfinMovie("tt-stale", "item-stale", "Stale movie", "2020",
            DateTimeOffset.UtcNow, null, null, DateTimeOffset.UtcNow, "Stale movie.mkv");
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { jellyfin.JellyfinItemId };

        var result = MovieLibraryService.CombineLibraryMovies([], [], [jellyfin], "/media",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase), known);

        Assert.Empty(result);
    }

    [Fact]
    public void CombineLibraryMovies_KeepsJellyfinOnlyItemWhenAvailabilityIsUnknown()
    {
        var jellyfin = new JellyfinMovie("tt-unknown", "item-unknown", "Unknown movie", "2020",
            DateTimeOffset.UtcNow, null, null, DateTimeOffset.UtcNow, "Unknown movie.mkv");

        var result = MovieLibraryService.CombineLibraryMovies([], [], [jellyfin], "/media");

        Assert.Single(result);
    }

    [Fact]
    public void CombineLibraryMovies_LeavesAmbiguousJellyfinPathUnmatched()
    {
        var managed = new ManagedMovieFile("tt-managed", "Local movie", "Local movie.mkv",
            "/media/Local movie.mkv", 123, DateTimeOffset.UtcNow, DateTime.UtcNow);
        var first = new JellyfinMovie("jellyfin:item-a", "item-a", "Movie A", "2020",
            DateTimeOffset.UtcNow, null, null, DateTimeOffset.UtcNow, "Local movie.mkv");
        var second = new JellyfinMovie("jellyfin:item-b", "item-b", "Movie B", "2021",
            DateTimeOffset.UtcNow, null, null, DateTimeOffset.UtcNow, "Local movie.mkv");

        var result = MovieLibraryService.CombineLibraryMovies([], [managed], [first, second], "/media");

        Assert.Equal(3, result.Count);
        Assert.All(result.Where(item => item.IsInJellyfin), item => Assert.Null(item.ManagedFile));
        Assert.Single(result, item => !item.IsInJellyfin && item.ManagedFile == managed);
    }

    [Fact]
    public void CombineLibraryMovies_LeavesPathOutsideConfiguredRootUnmatched()
    {
        var managed = new ManagedMovieFile("tt-managed", "Local movie", "Local movie.mkv",
            "/media/Local movie.mkv", 123, DateTimeOffset.UtcNow, DateTime.UtcNow);
        var jellyfin = new JellyfinMovie("jellyfin:item-escape", "item-escape", "Outside movie", "2020",
            DateTimeOffset.UtcNow, null, null, DateTimeOffset.UtcNow, "../outside/movie.mkv");

        var result = MovieLibraryService.CombineLibraryMovies([], [managed], [jellyfin], "/media");

        Assert.Equal(2, result.Count);
        Assert.Null(Assert.Single(result, item => item.IsInJellyfin).ManagedFile);
        Assert.Single(result, item => !item.IsInJellyfin && item.ManagedFile == managed);
    }

    private static SavedMovie Movie(string id, DateTimeOffset addedAt) =>
        new(id, id, id, "2026", addedAt, null, null);

    private sealed class FakeLibrarySnapshotStore(IReadOnlyList<SavedMovie> movies) : ILibrarySnapshotStore
    {
        public Task<LibrarySnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new LibrarySnapshot(movies, new LibraryCheckStatus(true, false, null, null, movies.Count, null)));
        public Task<LibraryCheckStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new LibraryCheckStatus(true, false, null, null, movies.Count, null));
        public Task<LibraryCheckStatus> RunCheckAsync(string trigger, CancellationToken cancellationToken = default) =>
            GetStatusAsync(cancellationToken);
        public Task AdmitSavedMovieAsync(string contentId, Func<CancellationToken, Task> admission, CancellationToken cancellationToken = default) =>
            movies.Any(movie => string.Equals(movie.ContentId, contentId, StringComparison.OrdinalIgnoreCase))
                ? admission(cancellationToken)
                : Task.FromException(new InvalidOperationException("Movie is not saved."));
    }

    private sealed class FakeStorage(IReadOnlyList<ManagedMovieFile> files) : IManagedMovieStorage
    {
        public Task<StorageSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new StorageSnapshot("/media", 1000, 900, files.Sum(file => file.SizeBytes), files.Count, 1000, 900, true));

        public Task<IReadOnlyList<ManagedMovieFile>> GetManagedMoviesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(files);

        public string CreateStagingPath(string contentId) => throw new NotSupportedException();

        public Task<ManagedMovieFile> PublishAsync(SavedMovie movie, DownloadCandidate candidate, string stagingPath, long sizeBytes, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task DeleteManagedMovieAsync(string contentId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
