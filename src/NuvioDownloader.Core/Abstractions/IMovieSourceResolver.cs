using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Movies;

namespace NuvioDownloader.Core.Abstractions;

public interface IMovieSourceResolver
{
    Task<SourceSearchResult> SearchAsync(SavedMovie movie, CancellationToken cancellationToken = default);
}
