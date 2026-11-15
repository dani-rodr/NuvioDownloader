namespace NuvioDownloader.Core.Abstractions;

public interface ISourceSizeEstimateStore
{
    SourceEstimateContext CaptureContext();
    bool IsCurrent(SourceEstimateContext context);
    Task<SourceSizeEstimate?> GetFreshAsync(string contentId, SourceEstimateContext context, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<string, SourceSizeEstimate>> GetFreshBatchAsync(IReadOnlyCollection<string> contentIds, CancellationToken cancellationToken = default);
    Task SaveAsync(SourceSizeEstimate estimate, SourceEstimateContext context, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<string, InitialSourceCheck>> GetInitialChecksAsync(IReadOnlyCollection<string> contentIds, SourceEstimateContext context, CancellationToken cancellationToken = default);
    Task SaveInitialCheckAsync(InitialSourceCheck check, SourceEstimateContext context, CancellationToken cancellationToken = default);
    Task ClearInitialCheckAsync(string contentId, SourceEstimateContext context, CancellationToken cancellationToken = default);
}

public sealed record SourceEstimateContext(string ProfileGeneration, string SourceGeneration);

public sealed record SourceSizeEstimate(
    string ContentId,
    long? SizeBytes,
    bool HasUsableSource,
    DateTimeOffset CheckedAt,
    DateTimeOffset ExpiresAt);

public sealed record InitialSourceCheck(
    string ContentId,
    InitialSourceCheckStatus Status,
    long? SizeBytes,
    DateTimeOffset CheckedAt,
    int RetryCount = 0,
    DateTimeOffset? NextRetryAt = null);

public enum InitialSourceCheckStatus
{
    Checking,
    Available,
    SizeUnavailable,
    NoSources,
    Failed
}
