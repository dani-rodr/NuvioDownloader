namespace NuvioDownloader.Core.Abstractions;

public interface ISourceSizeEstimateStore
{
    SourceEstimateContext CaptureContext();
    bool IsCurrent(SourceEstimateContext context);
    Task<SourceSizeEstimate?> GetFreshAsync(string contentId, SourceEstimateContext context, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<string, SourceSizeEstimate>> GetFreshBatchAsync(IReadOnlyCollection<string> contentIds, CancellationToken cancellationToken = default);
    Task SaveAsync(SourceSizeEstimate estimate, SourceEstimateContext context, CancellationToken cancellationToken = default);
}

public sealed record SourceEstimateContext(string ProfileGeneration, string SourceGeneration);

public sealed record SourceSizeEstimate(
    string ContentId,
    long? SizeBytes,
    bool HasUsableSource,
    DateTimeOffset CheckedAt,
    DateTimeOffset ExpiresAt);
