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

    public async Task<MovieLibraryPage> QueryMoviesAsync(int offset, int limit, string? search, bool? savedOnly, CancellationToken cancellationToken = default)
    {
        var all = await GetMoviesAsync(cancellationToken);
        var filtered = all.Where(item => (savedOnly is null || item.IsSaved == savedOnly)
            && (string.IsNullOrWhiteSpace(search) || item.Movie.Title.Contains(search, StringComparison.OrdinalIgnoreCase)
                || item.Movie.ContentId.Contains(search, StringComparison.OrdinalIgnoreCase))).ToArray();
        var page = filtered.Skip(Math.Max(offset, 0)).Take(Math.Clamp(limit, 1, 200)).ToArray();
        return new MovieLibraryPage(page, Math.Max(offset, 0), Math.Clamp(limit, 1, 200), filtered.Length);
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
public sealed record MovieLibraryPage(IReadOnlyList<MovieLibraryItem> Items, int Offset, int Limit, int Total);
