using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Movies;

namespace NuvioDownloader.Application.Movies;

public sealed class MovieLibraryService(ILibrarySnapshotStore snapshots, IManagedMovieStorage storage)
{
    public async Task<IReadOnlyList<MovieLibraryItem>> GetMoviesAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await snapshots.GetSnapshotAsync(cancellationToken);
        var managed = await storage.GetManagedMoviesAsync(cancellationToken);
        return CombineManagedMovies(snapshot.Movies.Select(movie => new MovieLibraryItem(movie, null)), managed);
    }

    public static IReadOnlyList<MovieLibraryItem> CombineManagedMovies(
        IEnumerable<MovieLibraryItem> libraryMovies,
        IReadOnlyList<ManagedMovieFile> managed)
    {
        var savedMovies = libraryMovies.Where(item => item.IsSaved).ToArray();
        var managedById = managed.ToDictionary(file => file.ContentId, StringComparer.OrdinalIgnoreCase);
        var savedIds = savedMovies.Select(item => item.Movie.ContentId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var saved = savedMovies.Select(item => item with { ManagedFile = managedById.GetValueOrDefault(item.Movie.ContentId) });
        var localOnly = managed.Where(file => !savedIds.Contains(file.ContentId))
            .Select(file => new MovieLibraryItem(new SavedMovie(file.ContentId, file.ContentId, file.Title, string.Empty, file.DownloadedAt, null, null), file, false));

        return saved.Concat(localOnly)
            .OrderByDescending(item => item.IsSaved)
            .ThenByDescending(item => item.Movie.AddedAt)
            .ToArray();
    }

    public Task<LibraryCheckStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        snapshots.GetStatusAsync(cancellationToken);

    public Task<LibraryCheckStatus> CheckNowAsync(CancellationToken cancellationToken = default) =>
        snapshots.RunCheckAsync("manual", cancellationToken);
}

public sealed record MovieLibraryItem(SavedMovie Movie, ManagedMovieFile? ManagedFile, bool IsSaved = true);
