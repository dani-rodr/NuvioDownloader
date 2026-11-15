using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using NuvioDownloader.Core.Jellyfin;
using NuvioDownloader.Infrastructure.Configuration;

namespace NuvioDownloader.Web.Api;

[ApiController, Authorize(Roles = "Administrator"), Route("api/v1/jellyfin")]
public sealed class JellyfinController(IJellyfinLibrary jellyfin, IJellyfinConfigurationStore configurationStore,
    NuvioDownloader.Core.Abstractions.IManagedMovieStorage storage,
    NuvioDownloader.Core.Abstractions.IDownloadCoordinator downloads) : ControllerBase
{
    [HttpGet("status")]
    public async Task<IActionResult> Status(CancellationToken ct)
    {
        var status = await jellyfin.GetStatusAsync(ct);
        var config = await configurationStore.GetStatusAsync(ct);
        return Ok(new { status.Configured, status.HasSnapshot, status.IsStale, status.LastSucceededAt,
            status.LastAttemptAt, status.SafeError, status.MovieCount, configuration = config });
    }

    [HttpPut("configuration")]
    public async Task<IActionResult> SaveConfiguration([FromBody] JellyfinConfigurationInput input, CancellationToken ct)
    {
        if (input is null || input.BaseUrl is null || input.ApiKey is null)
            return BadRequest(new { error = "configuration-invalid" });
        try { await configurationStore.SaveAsync(new JellyfinServerConfiguration(input.BaseUrl, input.ApiKey), ct); }
        catch (ArgumentException) { return BadRequest(new { error = "configuration-invalid" }); }
        catch (InvalidOperationException) { return Conflict(new { error = "configuration-change-pending" }); }
        return Ok(new { status = "Saved", configured = true });
    }

    [HttpPost("configuration/import-legacy")]
    public async Task<IActionResult> ImportLegacy(CancellationToken ct)
    {
        try { await configurationStore.ImportLegacyAsync(ct); }
        catch (ArgumentException) { return BadRequest(new { error = "legacy-configuration-invalid" }); }
        catch (InvalidOperationException) { return Conflict(new { error = "legacy-import-unavailable" }); }
        return Ok(new { status = "Imported" });
    }

    [HttpDelete("configuration")]
    public async Task<IActionResult> ClearConfiguration(CancellationToken ct)
    {
        try { await configurationStore.ClearAsync(ct); }
        catch (InvalidOperationException) { return Conflict(new { error = "configuration-change-pending" }); }
        return Ok(new { status = "Cleared", configured = false });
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

    [HttpGet("items/{itemId}/primary-image")]
    public async Task<IActionResult> PrimaryImage(string itemId, CancellationToken ct)
    {
        try
        {
            var image = await jellyfin.GetPrimaryImageAsync(itemId, ct);
            return image is null ? NotFound() : File(image.Content, image.ContentType);
        }
        catch (HttpRequestException) { return NotFound(); }
    }

    [HttpDelete("items/{contentId}/{itemId}")]
    public async Task<IActionResult> DeleteMovie(string contentId, string itemId, CancellationToken ct)
    {
        try { await storage.GetSnapshotAsync(ct); }
        catch (NuvioDownloader.Core.Storage.StorageUnavailableException) { return Conflict(new { status = "NotDeleted", reason = "storage-unavailable" }); }
        if (downloads.GetJobs().Any(job => string.Equals(job.ContentId, contentId, StringComparison.OrdinalIgnoreCase)
            && job.Status is NuvioDownloader.Core.Downloads.DownloadStatus.Queued or NuvioDownloader.Core.Downloads.DownloadStatus.Searching
                or NuvioDownloader.Core.Downloads.DownloadStatus.Downloading or NuvioDownloader.Core.Downloads.DownloadStatus.Validating
                or NuvioDownloader.Core.Downloads.DownloadStatus.Paused))
            return Conflict(new { status = "NotDeleted", reason = "download-active" });
        var result = await jellyfin.DeleteMovieAsync(contentId, itemId, ct);
        return result.Succeeded ? Ok(new { status = result.SyncSucceeded ? "Deleted" : "DeletedSyncPending" })
            : Conflict(new { status = "NotDeleted", reason = result.SafeError });
    }
}

public sealed record JellyfinConfigurationInput(string BaseUrl, string ApiKey);
