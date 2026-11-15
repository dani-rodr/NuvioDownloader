using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using NuvioDownloader.Application.Movies;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Logging;
using NuvioDownloader.Core.Settings;

namespace NuvioDownloader.Web.Api;

[ApiController]
[Route("api/v1")]
public sealed class ManagementController(
    MovieLibraryService movies,
    ILibrarySnapshotStore snapshots,
    IManagedMovieStorage storage,
    ISourceSizeEstimateStore estimates,
    IMovieSourcePreviewService previews,
    IDownloadCoordinator downloads,
    IApplicationEventLog eventLog,
    IApplicationSettingsStore settings,
    ILibraryCheckPreferencesStore libraryChecks,
    IUpdateControlClient updates,
    IIntegrationCredentialClient credentials,
    IMaintenanceGate maintenance,
    IConfiguration configuration,
    IAntiforgery antiforgery) : ControllerBase
{
    [HttpGet("session/csrf")]
    public IActionResult Csrf()
    {
        var tokens = antiforgery.GetAndStoreTokens(HttpContext);
        return Ok(new { requestToken = tokens.RequestToken, headerName = tokens.HeaderName });
    }

    [HttpGet("system/status")]
    public async Task<IActionResult> SystemStatus(CancellationToken ct)
    {
        var library = await snapshots.GetStatusAsync(ct);
        var storageAvailable = true;
        try { await storage.GetSnapshotAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { storageAvailable = false; }
        var updater = await updates.ReadStatusAsync(ct);
        return Ok(new { status = storageAvailable ? "Ready" : "Degraded", library, storageAvailable,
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

    [HttpGet("movies")]
    public async Task<IActionResult> Movies([FromQuery] int? offset, [FromQuery] int? limit, [FromQuery] string? search, [FromQuery] bool? savedOnly, CancellationToken ct)
    {
        var skip = Math.Max(0, offset ?? 0);
        var take = Math.Clamp(limit ?? 100, 1, 200);
        var all = await movies.GetMoviesAsync(ct);
        var filtered = all.Where(item => (savedOnly is null || item.IsSaved == savedOnly)
            && (string.IsNullOrWhiteSpace(search) || item.Movie.Title.Contains(search, StringComparison.OrdinalIgnoreCase)
                || item.Movie.ContentId.Contains(search, StringComparison.OrdinalIgnoreCase))).ToArray();
        var page = filtered.Skip(skip).Take(take).ToArray();
        var cached = await estimates.GetFreshBatchAsync(page.Where(item => item.IsSaved).Select(item => item.Movie.ContentId).ToArray(), ct);
        return Ok(new { items = page.Select(item => new { item.Movie, item.IsSaved, managedFile = SafeManagedFile(item.ManagedFile), sourceEstimate = cached.GetValueOrDefault(item.Movie.ContentId) }), offset = skip, limit = take, total = filtered.Length });
    }

    [HttpGet("movies/{contentId}")]
    public async Task<IActionResult> Movie(string contentId, CancellationToken ct)
    {
        var item = (await movies.GetMoviesAsync(ct)).SingleOrDefault(movie => movie.Movie.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase));
        if (item is null) return NotFound();
        return Ok(new { item.Movie, item.IsSaved, managedFile = SafeManagedFile(item.ManagedFile), sourceEstimate = await estimates.GetFreshAsync(contentId, estimates.CaptureContext(), ct) });
    }

    [HttpGet("movies/{contentId}/source-estimate")]
    public async Task<IActionResult> SourceEstimate(string contentId, CancellationToken ct)
    {
        var result = await estimates.GetFreshAsync(contentId, estimates.CaptureContext(), ct);
        return result is null ? NotFound() : Ok(result);
    }

    [HttpPost("movies/{contentId}/source-checks")]
    public async Task<IActionResult> CheckSource(string contentId, CancellationToken ct)
    {
        var movie = (await snapshots.GetSnapshotAsync(ct)).Movies.SingleOrDefault(item => item.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase));
        if (movie is null) return NotFound();
        var result = await previews.RefreshAsync(movie, ct);
        return Ok(new { status = result.Status.ToString(), message = result.Message, result.EstimatedSizeBytes, result.CheckedAt, result.ExpiresAt });
    }

    [HttpGet("downloads")]
    public IActionResult Downloads() => Ok(downloads.GetJobs());

    [HttpPost("movies/{contentId}/downloads")]
    public async Task<IActionResult> QueueDownload(string contentId, CancellationToken ct)
    {
        var movie = (await snapshots.GetSnapshotAsync(ct)).Movies.SingleOrDefault(item => item.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase));
        if (movie is null) return NotFound();
        await downloads.QueueAsync(movie, ct);
        return Accepted("/api/v1/downloads", new { contentId, status = "Queued" });
    }

    [HttpPost("movies/{contentId}/download-cancellation")]
    public async Task<IActionResult> CancelDownload(string contentId, CancellationToken ct)
    { await downloads.CancelAsync(contentId, ct); return Accepted(value: new { contentId, status = "CancellationRequested" }); }

    [HttpDelete("movies/{contentId}/managed-file")]
    public async Task<IActionResult> DeleteManagedFile(string contentId, CancellationToken ct)
    { await storage.DeleteManagedMovieAsync(contentId, ct); return NoContent(); }

    [HttpPost("movie-batches")]
    public async Task<IActionResult> HandleMovieBatch([FromBody] MovieBatch input, CancellationToken ct)
    {
        if (input.ContentIds is null || input.ContentIds.Count is < 1 or > 50 || input.ContentIds.Any(string.IsNullOrWhiteSpace)
            || input.ContentIds.Distinct(StringComparer.OrdinalIgnoreCase).Count() != input.ContentIds.Count
            || input.Action is not ("download" or "delete-managed" or "check-sources")) return BadRequest();
        if (input.Action == "check-sources")
        {
            var snapshot = await snapshots.GetSnapshotAsync(ct);
            var checkedItems = new List<object>();
            foreach (var id in input.ContentIds)
            {
                var movie = snapshot.Movies.SingleOrDefault(item => item.ContentId.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (movie is null) { checkedItems.Add(new { contentId = id, status = "Skipped", reason = "NotSaved" }); continue; }
                var preview = await previews.RefreshAsync(movie, ct);
                checkedItems.Add(new { contentId = id, status = preview.Status.ToString(), reason = (string?)null, preview.EstimatedSizeBytes, preview.CheckedAt });
            }
            return Ok(new { action = input.Action, items = checkedItems });
        }

        var current = await movies.GetMoviesAsync(ct);
        var jobStatuses = downloads.GetJobs().ToDictionary(job => job.ContentId, job => job.Status, StringComparer.OrdinalIgnoreCase);
        var result = await BulkMovieBatchExecutor.ExecuteAsync(
            input.ContentIds,
            deleting: input.Action == "delete-managed",
            initialSkipped: 0,
            resolveCurrentTarget: id =>
            {
                var item = current.SingleOrDefault(movie => movie.Movie.ContentId.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (item is null || (input.Action == "download" && !item.IsSaved)) return null;
                return new BulkMovieTarget(id, item.Movie, item.ManagedFile is not null);
            },
            getCurrentStatus: id => jobStatuses.GetValueOrDefault(id),
            queueDownload: downloads.QueueAsync,
            deleteManagedFile: storage.DeleteManagedMovieAsync,
            cancellationToken: ct);
        var successful = result.SucceededContentIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var failed = result.Failures.ToDictionary(item => item.ContentId, item => item.Error, StringComparer.OrdinalIgnoreCase);
        var items = input.ContentIds.Select(id => successful.Contains(id)
            ? new { contentId = id, status = "Accepted", reason = (string?)null }
            : failed.TryGetValue(id, out var error)
                ? new { contentId = id, status = "Failed", reason = (string?)(error is IOException ? "StorageUnavailable" : "OperationRejected") }
                : new { contentId = id, status = "Skipped", reason = (string?)(input.Action == "download" ? "NotSavedOrIneligible" : "NotManagedOrIneligible") });
        return Ok(new { action = input.Action, items });
    }

    [HttpGet("library/status")]
    public async Task<IActionResult> LibraryStatus(CancellationToken ct) => Ok(await movies.GetStatusAsync(ct));
    [HttpPost("library/checks")]
    public async Task<IActionResult> CheckLibrary(CancellationToken ct) => Accepted(value: await movies.CheckNowAsync(ct));

    [HttpGet("logs")]
    public async Task<IActionResult> Logs([FromQuery] int? limit, [FromQuery] long? afterId, [FromQuery] string? severity, [FromQuery] string? code, [FromQuery] string? contentId, CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? 200, 1, 499);
        var scanned = afterId is null
            ? await eventLog.ReadRecentAsync(take, ct)
            : await eventLog.ReadAfterAsync(Math.Max(0, afterId.Value), take + 1, ct);
        var hasMore = afterId is not null && scanned.Count > take;
        var events = scanned.Take(take).ToArray();
        var filtered = events.Where(item => (string.IsNullOrWhiteSpace(severity) || item.Severity.Equals(severity, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(code) || item.Code.Equals(code, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(contentId) || item.ContentId?.Equals(contentId, StringComparison.OrdinalIgnoreCase) == true)).ToArray();
        var cursor = events.Length == 0 ? afterId ?? 0 : events.Max(item => item.Id);
        return Ok(new { items = filtered, nextAfterId = cursor, hasMore });
    }

    [HttpGet("settings")]
    public async Task<IActionResult> Settings(CancellationToken ct)
    {
        var saved = await settings.ReadAsync(ct);
        var updater = await updates.ReadStatusAsync(ct);
        return Ok(new { updatePreferences = saved.Settings, saved.IsCorrupt, saved.IsMissing,
            libraryCheckIntervalMinutes = await libraryChecks.GetIntervalMinutesAsync(ct), updateStatus = updater,
            integrations = new { nuvio = new { emailConfigured = Configured("NUVIO_EMAIL"), passwordConfigured = Configured("NUVIO_PASSWORD"), apiKeyConfigured = Configured("NUVIO_API_KEY") },
                aioStreams = new { manifestUrlConfigured = Configured("AIOSTREAMS_MANIFEST_URL"), uuidConfigured = Configured("AIOSTREAMS_USER_UUID"), passwordConfigured = Configured("AIOSTREAMS_USER_PASSWORD") } } });
    }

    [HttpPut("settings/library")]
    public async Task<IActionResult> SaveLibrarySettings([FromBody] LibrarySettingsInput input, CancellationToken ct)
    {
        await libraryChecks.SetIntervalMinutesAsync(input.CheckIntervalMinutes);
        return Ok(new { checkIntervalMinutes = await libraryChecks.GetIntervalMinutesAsync(ct) });
    }

    [HttpPut("settings/updates")]
    public async Task<IActionResult> SaveUpdateSettings([FromBody] ApplicationSettings input, CancellationToken ct)
    {
        if (input.SchemaVersion != 1 || !Enum.IsDefined(input.UpdateFrequency)) return BadRequest();
        var current = await settings.ReadAsync(ct);
        if (current.IsCorrupt) return Conflict(new ProblemDetails { Status = 409, Title = "Saved update settings are corrupt; repair is required." });
        await settings.SaveAsync(input, ct);
        return Ok(input);
    }

    [HttpPut("settings/integrations")]
    public async Task<IActionResult> SaveCredentials([FromBody] CredentialBatch input, CancellationToken ct)
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal) { "NUVIO_EMAIL", "NUVIO_PASSWORD", "NUVIO_API_KEY", "AIOSTREAMS_MANIFEST_URL", "AIOSTREAMS_USER_UUID", "AIOSTREAMS_USER_PASSWORD" };
        if (input.Changes is null || input.Clear is null || input.Changes.Count + input.Clear.Count is < 1 or > 6
            || input.Changes.Keys.Any(key => !allowed.Contains(key)) || input.Clear.Any(key => !allowed.Contains(key))
            || input.Changes.Keys.Intersect(input.Clear, StringComparer.Ordinal).Any()) return BadRequest();
        var id = await credentials.SubmitAsync(input.Changes, input.Clear, ct);
        return Accepted(value: new { requestId = id, status = "Queued" });
    }

    [HttpGet("updates/status")]
    public async Task<IActionResult> UpdateStatus(CancellationToken ct) => Ok(await updates.ReadStatusAsync(ct));
    [HttpPost("updates/checks")]
    public async Task<IActionResult> RequestUpdateCheck(CancellationToken ct) => Accepted(value: new { requestId = await updates.RequestCheckAsync(ct), status = "Requested" });
    [HttpPost("updates/applications")]
    public async Task<IActionResult> RequestUpdate([FromBody] UpdateApply input, CancellationToken ct) => Accepted(value: new { requestId = await updates.RequestApplyAsync(input.Digest, ct), status = "Requested" });

    private bool Configured(string key) => !string.IsNullOrWhiteSpace(configuration[key]);
    private static object? SafeManagedFile(NuvioDownloader.Core.Movies.ManagedMovieFile? file) => file is null ? null : new { file.ContentId, file.Title, file.FileName, file.SizeBytes, file.DownloadedAt, file.IsPresent };

    public sealed record MovieBatch(string Action, IReadOnlyList<string> ContentIds);
    public sealed record CredentialBatch(IReadOnlyDictionary<string, string> Changes, IReadOnlyList<string> Clear);
    public sealed record LibrarySettingsInput(int CheckIntervalMinutes);
    public sealed record UpdateApply(string Digest);
}
