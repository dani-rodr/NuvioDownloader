using Microsoft.AspNetCore.Mvc;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Logging;

namespace NuvioDownloader.Web.Api;

[ApiController, Route("api/v1/logs")]
public sealed class LogsController(IApplicationEventLog eventLog) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] int? limit, [FromQuery] long? afterId, [FromQuery] string? severity, [FromQuery] string? code, [FromQuery] string? contentId, CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? 200, 1, 499);
        var scanned = afterId is null ? await eventLog.ReadRecentAsync(take, ct) : await eventLog.ReadAfterAsync(Math.Max(0, afterId.Value), take + 1, ct);
        var hasMore = afterId is not null && scanned.Count > take;
        var events = scanned.Take(take).ToArray();
        var filtered = events.Where(item => (string.IsNullOrWhiteSpace(severity) || item.Severity.Equals(severity, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(code) || item.Code.Equals(code, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(contentId) || item.ContentId?.Equals(contentId, StringComparison.OrdinalIgnoreCase) == true)).ToArray();
        var cursor = events.Length == 0 ? afterId ?? 0 : events.Max(item => item.Id);
        return Ok(new { items = filtered, nextAfterId = cursor, hasMore });
    }

    [HttpDelete]
    public async Task<IActionResult> Clear(CancellationToken ct)
    {
        var deleted = await eventLog.ClearAsync(ct);
        return Ok(new { status = "Cleared", deletedCount = deleted });
    }
}
