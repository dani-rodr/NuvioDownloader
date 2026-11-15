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

public sealed record MovieDeletionPlan(string Token, bool DeletesFolder, IReadOnlyList<string> FileNames);

public sealed record MovieDeletionResult(bool Succeeded, IReadOnlyList<string> DeletedFileNames, bool DeletedFolder, string? SafeError);

public enum MediaFileAvailability
{
    Unknown,
    Missing,
    Present
}
