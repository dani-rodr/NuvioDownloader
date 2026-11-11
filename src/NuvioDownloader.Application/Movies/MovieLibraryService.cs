using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Movies;

namespace NuvioDownloader.Application.Movies;

public sealed class MovieLibraryService(INuvioLibraryClient nuvio, IManagedMovieStorage storage)
{
    public async Task<IReadOnlyList<MovieLibraryItem>> GetMoviesAsync(CancellationToken cancellationToken = default)
    {
        var movies = await nuvio.GetSavedMoviesAsync(cancellationToken);
        var managed = await storage.GetManagedMoviesAsync(cancellationToken);
        var managedById = managed.ToDictionary(file => file.ContentId, StringComparer.OrdinalIgnoreCase);

        return movies
            .OrderByDescending(movie => movie.AddedAt)
            .Select(movie => new MovieLibraryItem(
                movie,
                managedById.GetValueOrDefault(movie.ContentId)))
            .ToArray();
    }
}

public sealed record MovieLibraryItem(SavedMovie Movie, ManagedMovieFile? ManagedFile);
