namespace NuvioDownloader.Core.Movies;

public sealed record ManagedMovieFile(
    string ContentId,
    string Title,
    string FileName,
    string FullPath,
    long SizeBytes,
    DateTimeOffset DownloadedAt,
    DateTime LastWriteTimeUtc,
    bool IsPresent = true,
    bool IsAutomaticallyManaged = false,
    DateTimeOffset? NuvioAddedAt = null,
    int AutoManageMissingPolls = 0);
