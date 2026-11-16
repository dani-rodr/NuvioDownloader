using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Core.Jellyfin;
using NuvioDownloader.Core.Storage;

namespace NuvioDownloader.Application.Movies;

public sealed class MovieLibraryService(ILibrarySnapshotStore snapshots, IManagedMovieStorage storage, IJellyfinLibrary? jellyfin = null)
{
    public async Task<IReadOnlyList<MovieLibraryItem>> GetMoviesAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await snapshots.GetSnapshotAsync(cancellationToken);
        var storageSnapshot = await storage.GetSnapshotAsync(cancellationToken);
        var managed = await storage.GetManagedMoviesAsync(cancellationToken);
        var jellyfinMovies = jellyfin is null ? [] : await jellyfin.GetMoviesAsync(cancellationToken);
        var presentJellyfinItems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var knownJellyfinItems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in jellyfinMovies)
        {
            if (item.RelativePath is null || item.IsLocallyDeleted) continue;
            var availability = await storage.GetMediaFileAvailabilityAsync(item.RelativePath, cancellationToken);
            if (availability == MediaFileAvailability.Present) presentJellyfinItems.Add(item.JellyfinItemId);
            if (availability is MediaFileAvailability.Present or MediaFileAvailability.Missing)
                knownJellyfinItems.Add(item.JellyfinItemId);
        }
        return CombineLibraryMovies(snapshot.Movies, managed, jellyfinMovies, storageSnapshot.MediaRoot,
            presentJellyfinItems, knownJellyfinItems);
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
        string? mediaRoot = null,
        IReadOnlySet<string>? presentJellyfinItems = null,
        IReadOnlySet<string>? knownJellyfinItems = null)
    {
        var byId = jellyfinMovies.ToDictionary(movie => movie.ContentId, StringComparer.OrdinalIgnoreCase);
        var managedByPath = managed.GroupBy(file => Path.GetFullPath(file.FullPath), PathComparer)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), PathComparer);
        var jellyfinPathGroups = jellyfinMovies.Where(movie => !movie.IsLocallyDeleted)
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
            byId.TryGetValue(movie.ContentId, out var matchedLocal);
            var local = matchedLocal is { IsLocallyDeleted: false } ? matchedLocal : null;
            var managedFile = managed.FirstOrDefault(file => file.ContentId.Equals(movie.ContentId, StringComparison.OrdinalIgnoreCase));
            if (managedFile is null && local is not null) managedByJellyfinPath.TryGetValue(local.JellyfinItemId, out managedFile);
            var filePresent = local is not null && presentJellyfinItems?.Contains(local.JellyfinItemId) == true;
            var availabilityKnown = managedFile is not null || matchedLocal?.IsLocallyDeleted == true
                || local is not null && knownJellyfinItems?.Contains(local.JellyfinItemId) == true;
            return new MovieLibraryItem(local is null ? movie : movie with
            {
                Title = string.IsNullOrWhiteSpace(movie.Title) ? local.Title : movie.Title,
                ReleaseInfo = string.IsNullOrWhiteSpace(movie.ReleaseInfo) ? local.ReleaseInfo : movie.ReleaseInfo,
                Description = movie.Description ?? local.Description
            }, managedFile, true, local is not null, filePresent || managedFile?.IsPresent == true,
                local?.JellyfinItemId ?? matchedLocal?.JellyfinItemId, availabilityKnown);
        }).ToArray();
        var savedIds = saved.Select(item => item.Movie.ContentId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var jellyfinOnly = jellyfinMovies.Where(movie => !movie.IsLocallyDeleted && !savedIds.Contains(movie.ContentId)
            && !(knownJellyfinItems?.Contains(movie.JellyfinItemId) == true
                && presentJellyfinItems?.Contains(movie.JellyfinItemId) != true
                && !managed.Any(file => file.ContentId.Equals(movie.ContentId, StringComparison.OrdinalIgnoreCase)))).Select(movie =>
            new MovieLibraryItem(new SavedMovie(movie.JellyfinItemId, movie.ContentId, movie.Title, movie.ReleaseInfo,
                movie.AddedAt, null, movie.Description), null, false, true,
                presentJellyfinItems?.Contains(movie.JellyfinItemId) == true, movie.JellyfinItemId,
                knownJellyfinItems?.Contains(movie.JellyfinItemId) == true));
        var combined = saved.Concat(jellyfinOnly).ToArray();
        var managedById = managed.ToDictionary(file => file.ContentId, StringComparer.OrdinalIgnoreCase);
        var merged = combined.Select(item =>
        {
            var file = item.ManagedFile;
            if (file is null) managedById.TryGetValue(item.Movie.ContentId, out file);
            if (file is null && item.JellyfinItemId is not null) managedByJellyfinPath.TryGetValue(item.JellyfinItemId, out file);
            return file is null ? item : item with { ManagedFile = file,
                IsDownloaded = item.IsDownloaded || file.IsPresent,
                IsLocalAvailabilityKnown = true };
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
    bool IsInJellyfin = false, bool IsDownloaded = false, string? JellyfinItemId = null,
    bool IsLocalAvailabilityKnown = false);
public sealed record MovieLibraryPage(IReadOnlyList<MovieLibraryItem> Items, int Offset, int Limit, int Total);
