namespace NuvioDownloader.Core.Logging;

public sealed record ApplicationEvent(
    DateTimeOffset Timestamp,
    string Severity,
    string Code,
    string Message,
    string? ContentId = null,
    string? MovieTitle = null,
    string? CorrelationId = null);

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
}
