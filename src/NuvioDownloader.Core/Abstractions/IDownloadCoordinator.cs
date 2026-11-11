using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Movies;

namespace NuvioDownloader.Core.Abstractions;

public interface IDownloadCoordinator
{
    Task QueueAsync(SavedMovie movie, CancellationToken cancellationToken = default);
    Task CancelAsync(string contentId, CancellationToken cancellationToken = default);
    IReadOnlyList<DownloadJobSnapshot> GetJobs();
}
