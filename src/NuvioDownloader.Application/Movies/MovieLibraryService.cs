using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Core.Jellyfin;

namespace NuvioDownloader.Application.Movies;

public sealed class MovieLibraryService(ILibrarySnapshotStore snapshots, IManagedMovieStorage storage, IJellyfinLibrary? jellyfin = null)
{
    public async Task<IReadOnlyList<MovieLibraryItem>> GetMoviesAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await snapshots.GetSnapshotAsync(cancellationToken);
        var storageSnapshot = await storage.GetSnapshotAsync(cancellationToken);
        var managed = await storage.GetManagedMoviesAsync(cancellationToken);
        var jellyfinMovies = jellyfin is null ? [] : await jellyfin.GetMoviesAsync(cancellationToken);
        return CombineLibraryMovies(snapshot.Movies, managed, jellyfinMovies, storageSnapshot.MediaRoot);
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
        IReadOnlyList<JellyfinMovie> jellyfinMovies,
        string? mediaRoot = null)
    {
        var byId = jellyfinMovies.ToDictionary(movie => movie.ContentId, StringComparer.OrdinalIgnoreCase);
        var managedByPath = managed.GroupBy(file => Path.GetFullPath(file.FullPath), PathComparer)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), PathComparer);
        var jellyfinPathGroups = jellyfinMovies
            .Select(movie => (Movie: movie, Path: ResolveLocalPath(mediaRoot, movie.RelativePath)))
            .Where(pair => pair.Path is not null && managedByPath.ContainsKey(pair.Path))
            .GroupBy(pair => pair.Path!, PathComparer)
            .Where(group => group.Count() == 1)
            .SelectMany(group => group)
            .ToArray();
        var managedByJellyfinPath = jellyfinPathGroups
            .ToDictionary(pair => pair.Movie.JellyfinItemId, pair => managedByPath[pair.Path!], StringComparer.OrdinalIgnoreCase);
        var saved = nuvioMovies.Select(movie =>
        {
            byId.TryGetValue(movie.ContentId, out var local);
            var managedFile = managed.FirstOrDefault(file => file.ContentId.Equals(movie.ContentId, StringComparison.OrdinalIgnoreCase));
            if (managedFile is null && local is not null) managedByJellyfinPath.TryGetValue(local.JellyfinItemId, out managedFile);
            return new MovieLibraryItem(local is null ? movie : movie with
            {
                Title = string.IsNullOrWhiteSpace(movie.Title) ? local.Title : movie.Title,
                ReleaseInfo = string.IsNullOrWhiteSpace(movie.ReleaseInfo) ? local.ReleaseInfo : movie.ReleaseInfo,
                Description = movie.Description ?? local.Description
            }, managedFile, true, local is not null, local is not null || managedFile?.IsPresent == true, local?.JellyfinItemId);
        }).ToArray();
        var savedIds = saved.Select(item => item.Movie.ContentId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var jellyfinOnly = jellyfinMovies.Where(movie => !savedIds.Contains(movie.ContentId)).Select(movie =>
            new MovieLibraryItem(new SavedMovie(movie.JellyfinItemId, movie.ContentId, movie.Title, movie.ReleaseInfo,
                movie.AddedAt, null, movie.Description), null, false, true, true, movie.JellyfinItemId));
        var combined = saved.Concat(jellyfinOnly).ToArray();
        var managedById = managed.ToDictionary(file => file.ContentId, StringComparer.OrdinalIgnoreCase);
        var merged = combined.Select(item =>
        {
            var file = item.ManagedFile;
            if (file is null) managedById.TryGetValue(item.Movie.ContentId, out file);
            if (file is null && item.JellyfinItemId is not null) managedByJellyfinPath.TryGetValue(item.JellyfinItemId, out file);
            return file is null ? item : item with { ManagedFile = file, IsDownloaded = item.IsDownloaded || file.IsPresent };
        }).ToArray();
        var represented = merged.SelectMany(item => new[] { item.Movie.ContentId, item.ManagedFile?.ContentId })
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var managedOnly = managed.Where(file => !represented.Contains(file.ContentId)).Select(file =>
            new MovieLibraryItem(new SavedMovie(file.ContentId, file.ContentId, file.Title, string.Empty, file.DownloadedAt, null, null),
                file, false, false, file.IsPresent));
        return merged.Concat(managedOnly).OrderByDescending(item => item.IsSaved)
            .ThenByDescending(item => item.Movie.AddedAt).ToArray();
    }

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static string? ResolveLocalPath(string? mediaRoot, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(mediaRoot) || string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath)) return null;
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(mediaRoot));
            var path = Path.GetFullPath(Path.Combine(root, relativePath));
            return path.StartsWith(root + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                ? path : null;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    public Task<LibraryCheckStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        snapshots.GetStatusAsync(cancellationToken);

    public Task<LibraryCheckStatus> CheckNowAsync(CancellationToken cancellationToken = default) =>
        snapshots.RunCheckAsync("manual", cancellationToken);
}

public sealed record MovieLibraryItem(SavedMovie Movie, ManagedMovieFile? ManagedFile, bool IsSaved = true,
    bool IsInJellyfin = false, bool IsDownloaded = false, string? JellyfinItemId = null);
public sealed record MovieLibraryPage(IReadOnlyList<MovieLibraryItem> Items, int Offset, int Limit, int Total);
