namespace NuvioDownloader.Core.Storage;

public sealed class StorageUnavailableException(string message) : IOException(message)
{
}

public sealed record StorageSnapshot(
    string MediaRoot,
    long TotalBytes,
    long AvailableBytes,
    long ManagedBytes,
    int ManagedMovieCount,
    long StagingTotalBytes,
    long StagingAvailableBytes,
    bool StagingSharesMediaFilesystem);
