namespace NuvioDownloader.Core.Storage;

public sealed record StorageSnapshot(
    string MediaRoot,
    long TotalBytes,
    long AvailableBytes,
    long ManagedBytes,
    int ManagedMovieCount,
    long StagingTotalBytes,
    long StagingAvailableBytes,
    bool StagingSharesMediaFilesystem);
