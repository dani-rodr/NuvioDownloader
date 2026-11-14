using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Movies;

namespace NuvioDownloader.Core.Abstractions;

public interface IMovieSourcePreviewService
{
    Task<MovieSourcePreview> GetAsync(SavedMovie movie, CancellationToken cancellationToken = default);
    Task<MovieSourcePreview> RefreshAsync(SavedMovie movie, CancellationToken cancellationToken = default) => GetAsync(movie, cancellationToken);
}

public sealed record MovieSourcePreview(
    MovieSourcePreviewStatus Status,
    DownloadCandidate? Candidate,
    string Message,
    long? EstimatedSizeBytes = null,
    DateTimeOffset? CheckedAt = null,
    DateTimeOffset? ExpiresAt = null);

public enum MovieSourcePreviewStatus
{
    Available,
    NoSources,
    Failed
}
