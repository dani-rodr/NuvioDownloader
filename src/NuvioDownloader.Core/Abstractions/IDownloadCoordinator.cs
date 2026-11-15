using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Movies;

namespace NuvioDownloader.Core.Abstractions;

public interface IDownloadCoordinator
{
    Task QueueAsync(SavedMovie movie, CancellationToken cancellationToken = default);
    Task QueueAutomaticallyAsync(SavedMovie movie, CancellationToken cancellationToken = default) => QueueAsync(movie, cancellationToken);
    Task CancelAutomaticallyAsync(string contentId, CancellationToken cancellationToken = default) => CancelAsync(contentId, cancellationToken);
    Task CancelAsync(string contentId, CancellationToken cancellationToken = default);
    IReadOnlyList<DownloadJobSnapshot> GetJobs();
}
