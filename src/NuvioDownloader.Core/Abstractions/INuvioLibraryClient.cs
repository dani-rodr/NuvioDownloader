using NuvioDownloader.Core.Movies;

namespace NuvioDownloader.Core.Abstractions;

public interface INuvioLibraryClient
{
    Task<IReadOnlyList<SavedMovie>> GetSavedMoviesAsync(CancellationToken cancellationToken = default);
}
