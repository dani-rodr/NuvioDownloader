using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Movies;

namespace NuvioDownloader.Core.Abstractions;

public interface IMovieSourcePreviewService
{
    Task<MovieSourcePreview> GetAsync(SavedMovie movie, CancellationToken cancellationToken = default);
}

public sealed record MovieSourcePreview(
    MovieSourcePreviewStatus Status,
    DownloadCandidate? Candidate,
    string Message);

public enum MovieSourcePreviewStatus
{
    Available,
    NoSources,
    Failed
}
