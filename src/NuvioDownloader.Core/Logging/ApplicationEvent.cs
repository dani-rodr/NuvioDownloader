namespace NuvioDownloader.Core.Logging;

public sealed record ApplicationEvent(
    DateTimeOffset Timestamp,
    string Severity,
    string Code,
    string Message,
    string? ContentId = null,
    string? MovieTitle = null,
    string? CorrelationId = null,
    long Id = 0);

public interface IApplicationEventLog
{
    Task WriteAsync(
        string severity,
        string code,
        string message,
        string? contentId = null,
        string? movieTitle = null,
        string? correlationId = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ApplicationEvent>> ReadRecentAsync(
        int count = 200,
        CancellationToken cancellationToken = default);

    Task<int> ClearAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Clearing application events is not supported by this event log implementation.");

    async Task<IReadOnlyList<ApplicationEvent>> ReadAfterAsync(long afterId, int count = 200, CancellationToken cancellationToken = default) =>
        (await ReadRecentAsync(count, cancellationToken)).Where(item => item.Id > afterId).ToArray();
}
