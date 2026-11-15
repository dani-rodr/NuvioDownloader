using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Settings;

namespace NuvioDownloader.Web.Api;

[ApiController, Route("api/v1")]
public sealed class SystemController(IAntiforgery antiforgery, ILibrarySnapshotStore library, IManagedMovieStorage storage,
    IUpdateControlClient updates, IMaintenanceGate maintenance) : ControllerBase
{
    [HttpGet("session/csrf")]
    public IActionResult Csrf()
    { var tokens = antiforgery.GetAndStoreTokens(HttpContext); return Ok(new { requestToken = tokens.RequestToken, headerName = tokens.HeaderName }); }

    [HttpGet("system/status")]
    public async Task<IActionResult> Status(CancellationToken ct)
    {
        var libraryStatus = await library.GetStatusAsync(ct);
        var storageAvailable = true;
        try { await storage.GetSnapshotAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { storageAvailable = false; }
        var updater = await updates.ReadStatusAsync(ct);
        return Ok(new { status = storageAvailable ? "Ready" : "Degraded", library = libraryStatus, storageAvailable,
            updater = new { updater.HelperAvailable, updater.Status, updater.LastCheckAt, updater.UpdatedAt },
            maintenance = new { maintenance.IsDraining, maintenance.ActiveOperations } });
    }

    [HttpGet("storage")]
    public async Task<IActionResult> Storage(CancellationToken ct)
    {
        var value = await storage.GetSnapshotAsync(ct);
        return Ok(new { value.TotalBytes, value.AvailableBytes, value.ManagedBytes, value.ManagedMovieCount,
            value.StagingTotalBytes, value.StagingAvailableBytes, value.StagingSharesMediaFilesystem });
    }
}
