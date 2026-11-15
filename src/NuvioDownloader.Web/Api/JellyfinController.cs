using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using NuvioDownloader.Core.Jellyfin;
using NuvioDownloader.Infrastructure.Configuration;

namespace NuvioDownloader.Web.Api;

[ApiController, Authorize(Roles = "Administrator"), Route("api/v1/jellyfin")]
public sealed class JellyfinController(IJellyfinLibrary jellyfin, IConfiguration configuration) : ControllerBase
{
    [HttpGet("status")]
    public async Task<IActionResult> Status(CancellationToken ct)
    {
        var status = await jellyfin.GetStatusAsync(ct);
        return Ok(new { status.Configured, status.HasSnapshot, status.IsStale, status.LastSucceededAt,
            status.LastAttemptAt, status.SafeError, status.MovieCount,
            serverConfigured = !string.IsNullOrWhiteSpace(configuration["JELLYFIN_BASE_URL"]),
            apiKeyConfigured = !string.IsNullOrWhiteSpace(configuration["JELLYFIN_API_KEY"]) });
    }

    [HttpPost("connection-checks")]
    public async Task<IActionResult> TestConnection(CancellationToken ct)
    {
        var result = await jellyfin.TestConnectionAsync(ct);
        return result.Succeeded ? Ok(new { status = "Connected" }) : Conflict(new { status = "Unavailable", reason = result.SafeError });
    }

    [HttpPost("syncs")]
    public async Task<IActionResult> Sync(CancellationToken ct)
    {
        var result = await jellyfin.SyncAsync(ct);
        return result.Succeeded ? Ok(new { status = "Synced", result.MovieCount, result.CompletedAt })
            : StatusCode(result.SafeError == "not-configured" ? 409 : 503, new { status = "Unavailable", reason = result.SafeError });
    }
}
