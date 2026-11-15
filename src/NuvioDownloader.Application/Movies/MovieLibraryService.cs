using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Core.Jellyfin;

namespace NuvioDownloader.Application.Movies;

public sealed class MovieLibraryService(ILibrarySnapshotStore snapshots, IManagedMovieStorage storage, IJellyfinLibrary? jellyfin = null)
{
    public async Task<IReadOnlyList<MovieLibraryItem>> GetMoviesAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await snapshots.GetSnapshotAsync(cancellationToken);
        var managed = await storage.GetManagedMoviesAsync(cancellationToken);
        var jellyfinMovies = jellyfin is null ? [] : await jellyfin.GetMoviesAsync(cancellationToken);
        return CombineLibraryMovies(snapshot.Movies, managed, jellyfinMovies);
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

    public static IReadOnlyList<MovieLibraryItem> CombineLibraryMovies(
        IReadOnlyList<SavedMovie> nuvioMovies,
        IReadOnlyList<ManagedMovieFile> managed,
        IReadOnlyList<JellyfinMovie> jellyfinMovies)
    {
        var byId = jellyfinMovies.ToDictionary(movie => movie.ContentId, StringComparer.OrdinalIgnoreCase);
        var saved = nuvioMovies.Select(movie =>
        {
            byId.TryGetValue(movie.ContentId, out var local);
            return new MovieLibraryItem(local is null ? movie : movie with
            {
                Title = string.IsNullOrWhiteSpace(movie.Title) ? local.Title : movie.Title,
                ReleaseInfo = string.IsNullOrWhiteSpace(movie.ReleaseInfo) ? local.ReleaseInfo : movie.ReleaseInfo,
                Description = movie.Description ?? local.Description
            }, null, true, local is not null, local is not null, local?.JellyfinItemId);
        }).ToArray();
        var savedIds = saved.Select(item => item.Movie.ContentId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var jellyfinOnly = jellyfinMovies.Where(movie => !savedIds.Contains(movie.ContentId)).Select(movie =>
            new MovieLibraryItem(new SavedMovie(movie.JellyfinItemId, movie.ContentId, movie.Title, movie.ReleaseInfo,
                movie.AddedAt, null, movie.Description), null, false, true, true, movie.JellyfinItemId));
        var combined = saved.Concat(jellyfinOnly).ToArray();
        var managedById = managed.ToDictionary(file => file.ContentId, StringComparer.OrdinalIgnoreCase);
        var represented = combined.Select(item => item.Movie.ContentId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var merged = combined.Select(item => managedById.TryGetValue(item.Movie.ContentId, out var file)
            ? item with { ManagedFile = file, IsDownloaded = item.IsDownloaded || file.IsPresent }
            : item);
        var managedOnly = managed.Where(file => !represented.Contains(file.ContentId)).Select(file =>
            new MovieLibraryItem(new SavedMovie(file.ContentId, file.ContentId, file.Title, string.Empty, file.DownloadedAt, null, null),
                file, false, false, file.IsPresent));
        return merged.Concat(managedOnly).OrderByDescending(item => item.IsSaved)
            .ThenByDescending(item => item.Movie.AddedAt).ToArray();
    }

    public Task<LibraryCheckStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        snapshots.GetStatusAsync(cancellationToken);

    public Task<LibraryCheckStatus> CheckNowAsync(CancellationToken cancellationToken = default) =>
        snapshots.RunCheckAsync("manual", cancellationToken);
}

public sealed record MovieLibraryItem(SavedMovie Movie, ManagedMovieFile? ManagedFile, bool IsSaved = true,
    bool IsInJellyfin = false, bool IsDownloaded = false, string? JellyfinItemId = null);
public sealed record MovieLibraryPage(IReadOnlyList<MovieLibraryItem> Items, int Offset, int Limit, int Total);
