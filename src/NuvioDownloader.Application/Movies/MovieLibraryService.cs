using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Movies;

namespace NuvioDownloader.Application.Movies;

public sealed class MovieLibraryService(ILibrarySnapshotStore snapshots, IManagedMovieStorage storage)
{
    public async Task<IReadOnlyList<MovieLibraryItem>> GetMoviesAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await snapshots.GetSnapshotAsync(cancellationToken);
        var managed = await storage.GetManagedMoviesAsync(cancellationToken);
        var managedById = managed.ToDictionary(file => file.ContentId, StringComparer.OrdinalIgnoreCase);
        var savedIds = snapshot.Movies.Select(movie => movie.ContentId).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var saved = snapshot.Movies
            .Select(movie => new MovieLibraryItem(
                movie,
                managedById.GetValueOrDefault(movie.ContentId),
                true));
        var localOnly = managed
            .Where(file => !savedIds.Contains(file.ContentId))
            .Select(file => new MovieLibraryItem(
                new SavedMovie(file.ContentId, file.ContentId, file.Title, string.Empty, file.DownloadedAt, null, null),
                file,
                false));

        return saved.Concat(localOnly)
            .OrderByDescending(item => item.IsSaved)
            .ThenByDescending(item => item.Movie.AddedAt)
            .ToArray();
    }

    public Task<LibraryCheckStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        snapshots.GetStatusAsync(cancellationToken);

    public Task<IReadOnlyList<LibraryChange>> GetChangesAsync(CancellationToken cancellationToken = default) =>
        snapshots.GetChangesAsync(cancellationToken);

    public Task<LibraryCheckStatus> CheckNowAsync(CancellationToken cancellationToken = default) =>
        snapshots.RunCheckAsync("manual", cancellationToken);
}

public sealed record MovieLibraryItem(SavedMovie Movie, ManagedMovieFile? ManagedFile, bool IsSaved = true);
