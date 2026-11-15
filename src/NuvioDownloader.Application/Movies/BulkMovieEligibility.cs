using NuvioDownloader.Core.Downloads;

namespace NuvioDownloader.Application.Movies;

public static class BulkMovieEligibility
{
    public static bool IsActive(DownloadStatus? status) => status is
        DownloadStatus.Queued or DownloadStatus.Paused or DownloadStatus.Searching or DownloadStatus.Downloading or DownloadStatus.Validating;

    public static bool CanDownload(bool hasManagedFile, DownloadStatus? status, bool alreadyLocal = false) =>
        !hasManagedFile && !alreadyLocal && !IsActive(status);

    public static bool CanDelete(bool hasManagedFile, DownloadStatus? status) =>
        hasManagedFile && !IsActive(status);
}
