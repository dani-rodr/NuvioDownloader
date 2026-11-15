using NuvioDownloader.Application.Movies;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Core.Storage;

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
