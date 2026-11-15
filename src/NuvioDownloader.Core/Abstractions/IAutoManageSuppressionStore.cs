namespace NuvioDownloader.Core.Abstractions;

public interface IAutoManageSuppressionStore
{
    Task<IReadOnlySet<string>> GetSuppressedAsync(IReadOnlyCollection<string> contentIds, CancellationToken cancellationToken = default);
    Task SuppressAsync(string contentId, string reason, CancellationToken cancellationToken = default);
    Task ClearAsync(string contentId, CancellationToken cancellationToken = default);
}
