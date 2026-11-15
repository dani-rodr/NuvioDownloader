using Microsoft.AspNetCore.Mvc;
using NuvioDownloader.Application.Movies;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Jellyfin;

namespace NuvioDownloader.Web.Api;

[ApiController, Route("api/v1")]
public sealed class MoviesController(
    MovieLibraryService movies,
    ILibrarySnapshotStore snapshots,
    IManagedMovieStorage storage,
    ISourceSizeEstimateStore estimates,
    IMovieSourcePreviewService previews,
    IDownloadCoordinator downloads,
    IJellyfinLibrary jellyfin) : ControllerBase
{
    [HttpGet("movies")]
    public async Task<IActionResult> List([FromQuery] int? offset, [FromQuery] int? limit, [FromQuery] string? search, [FromQuery] bool? savedOnly, CancellationToken ct)
    {
        var skip = Math.Max(0, offset ?? 0);
        var take = Math.Clamp(limit ?? 100, 1, 200);
        var page = await movies.QueryMoviesAsync(skip, take, search, savedOnly, ct);
        var cached = await estimates.GetFreshBatchAsync(page.Items.Where(item => item.IsSaved).Select(item => item.Movie.ContentId).ToArray(), ct);
        return Ok(new { items = page.Items.Select(item => new { item.Movie, item.IsSaved, item.IsInJellyfin, item.IsDownloaded, item.IsLocalAvailabilityKnown, managedFile = SafeManagedFile(item.ManagedFile), sourceEstimate = cached.GetValueOrDefault(item.Movie.ContentId) }), page.Offset, page.Limit, page.Total });
    }

    [HttpGet("movies/{contentId}")]
    public async Task<IActionResult> Get(string contentId, CancellationToken ct)
    {
        var item = (await movies.GetMoviesAsync(ct)).SingleOrDefault(movie => movie.Movie.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase));
        if (item is null) return NotFound();
        return Ok(new { item.Movie, item.IsSaved, item.IsInJellyfin, item.IsDownloaded, item.IsLocalAvailabilityKnown, managedFile = SafeManagedFile(item.ManagedFile), sourceEstimate = await estimates.GetFreshAsync(contentId, estimates.CaptureContext(), ct) });
    }

    [HttpGet("movies/{contentId}/source-estimate")]
    public async Task<IActionResult> SourceEstimate(string contentId, CancellationToken ct)
    { var result = await estimates.GetFreshAsync(contentId, estimates.CaptureContext(), ct); return result is null ? NotFound() : Ok(result); }

    [HttpPost("movies/{contentId}/source-checks")]
    public async Task<IActionResult> CheckSource(string contentId, CancellationToken ct)
    {
        var movie = (await snapshots.GetSnapshotAsync(ct)).Movies.SingleOrDefault(item => item.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase));
        if (movie is null) return NotFound();
        var result = await previews.RefreshAsync(movie, ct);
        return Ok(new { status = SafePreviewStatus(result.Status), message = result.Message, result.EstimatedSizeBytes, result.CheckedAt, result.ExpiresAt });
    }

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
    {
        var item = (await movies.GetMoviesAsync(ct)).SingleOrDefault(movie =>
            movie.Movie.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase));
        if (item?.ManagedFile is null) return NotFound();
        await storage.DeleteManagedMovieAsync(item.ManagedFile.ContentId, ct);
        if (item.IsInJellyfin && item.JellyfinItemId is not null)
            await jellyfin.MarkLocallyDeletedAsync(item.JellyfinItemId, ct);
        var sync = await jellyfin.ScanAndSyncAsync(ct);
        return Ok(new { status = "Deleted", jellyfinSyncSucceeded = sync.Succeeded,
            jellyfinMovieCount = sync.MovieCount, jellyfinSyncError = sync.Succeeded ? null : sync.SafeError });
    }

    [HttpGet("downloads")]
    public IActionResult Downloads() => Ok(downloads.GetJobs());

    [HttpPost("movie-batches")]
    public async Task<IActionResult> MovieBatch([FromBody] MovieBatchRequest input, CancellationToken ct)
    {
        if (input.ContentIds is null || input.ContentIds.Count is < 1 or > 50 || input.ContentIds.Any(string.IsNullOrWhiteSpace)
            || input.ContentIds.Distinct(StringComparer.OrdinalIgnoreCase).Count() != input.ContentIds.Count
            || input.Action is not ("download" or "delete-managed" or "check-sources")) return BadRequest();
        if (input.Action == "check-sources")
        {
            var currentMovies = await movies.GetMoviesAsync(ct);
            var checkedItems = new List<object>();
            foreach (var id in input.ContentIds)
            {
                var item = currentMovies.SingleOrDefault(candidate => candidate.Movie.ContentId.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (item is null || !item.IsSaved) { checkedItems.Add(new { contentId = id, status = "Skipped", reason = "NotSaved" }); continue; }
                if (item.IsDownloaded) { checkedItems.Add(new { contentId = id, status = "Skipped", reason = "AlreadyLocal" }); continue; }
                var preview = await previews.RefreshAsync(item.Movie, ct);
                checkedItems.Add(new { contentId = id, status = SafePreviewStatus(preview.Status), reason = (string?)null, preview.EstimatedSizeBytes, preview.CheckedAt });
            }
            return Ok(new { action = input.Action, items = checkedItems });
        }
        var current = await movies.GetMoviesAsync(ct);
        var statuses = downloads.GetJobs().ToDictionary(job => job.ContentId, job => job.Status, StringComparer.OrdinalIgnoreCase);
        var result = await BulkMovieBatchExecutor.ExecuteAsync(input.ContentIds, input.Action == "delete-managed", 0,
            id =>
            {
                var item = current.SingleOrDefault(movie => movie.Movie.ContentId.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (item is null || (input.Action == "download" && !item.IsSaved)) return null;
                return new BulkMovieTarget(id, item.Movie, item.ManagedFile is not null, item.IsDownloaded);
            }, id =>
            {
                var item = current.SingleOrDefault(movie => movie.Movie.ContentId.Equals(id, StringComparison.OrdinalIgnoreCase));
                return statuses.GetValueOrDefault(item?.ManagedFile?.ContentId ?? id);
            }, downloads.QueueAsync,
            async (id, token) =>
            {
                var item = current.SingleOrDefault(movie => movie.Movie.ContentId.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (item?.ManagedFile is null) throw new InvalidOperationException("Movie has no app-managed registry entry.");
                await storage.DeleteManagedMovieAsync(item.ManagedFile.ContentId, token);
            }, ct);
        var succeeded = result.SucceededContentIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var failures = result.Failures.ToDictionary(item => item.ContentId, item => item.Error, StringComparer.OrdinalIgnoreCase);
        JellyfinSyncResult? jellyfinSync = null;
        if (input.Action == "delete-managed" && succeeded.Count > 0)
        {
            foreach (var id in succeeded)
            {
                var item = current.SingleOrDefault(movie => movie.Movie.ContentId.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (item?.IsInJellyfin == true && item.JellyfinItemId is not null)
                    await jellyfin.MarkLocallyDeletedAsync(item.JellyfinItemId, ct);
            }
            jellyfinSync = await jellyfin.ScanAndSyncAsync(ct);
        }
        var items = input.ContentIds.Select(id => succeeded.Contains(id)
            ? new { contentId = id, status = "Accepted", reason = (string?)null }
            : failures.TryGetValue(id, out var error)
                ? new { contentId = id, status = "Failed", reason = (string?)(error is IOException ? "StorageUnavailable" : "OperationRejected") }
                : new { contentId = id, status = "Skipped", reason = (string?)(input.Action == "download" ? "NotSavedOrIneligible" : "NotManagedOrIneligible") });
        return Ok(new { action = input.Action, items,
            jellyfinSync = jellyfinSync is null ? null : new { jellyfinSync.Succeeded, jellyfinSync.MovieCount, jellyfinSync.SafeError } });
    }

    private static object? SafeManagedFile(NuvioDownloader.Core.Movies.ManagedMovieFile? file) => file is null ? null : new { file.ContentId, file.Title, file.FileName, file.SizeBytes, file.DownloadedAt, file.IsPresent };
    private static string SafePreviewStatus(MovieSourcePreviewStatus status) => status switch
    {
        MovieSourcePreviewStatus.NoSources or MovieSourcePreviewStatus.Failed => "SourceUnavailable",
        _ => status.ToString()
    };
    public sealed record MovieBatchRequest(string Action, IReadOnlyList<string> ContentIds);
}
