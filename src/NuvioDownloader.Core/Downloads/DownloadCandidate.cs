namespace NuvioDownloader.Core.Downloads;

public sealed record DownloadCandidate(
    Uri Url,
    string? FileName,
    string? SourceName,
    long? SizeBytes,
    bool Cached,
    bool IsLibraryResult,
    IReadOnlyDictionary<string, string> RequestHeaders);

public sealed record SourceSearchResult(
    IReadOnlyList<DownloadCandidate> Candidates,
    int SourceErrorCount);

public enum DownloadStatus
{
    Queued,
    Paused,
    Searching,
    Downloading,
    Copying,
    Finishing,
    Completed,
    NoSources,
    Failed,
    Cancelled
}

public sealed record DownloadJobSnapshot(
    string ContentId,
    string Title,
    DownloadStatus Status,
    long BytesReceived,
    long? TotalBytes,
    string? Error,
    DateTimeOffset UpdatedAt);
