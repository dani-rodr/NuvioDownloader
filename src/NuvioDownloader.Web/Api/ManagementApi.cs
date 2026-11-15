using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using NuvioDownloader.Application.Movies;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Logging;
using NuvioDownloader.Core.Settings;
using NuvioDownloader.Core.Storage;

namespace NuvioDownloader.Web.Api;

public static class ManagementApi
{
    public static RouteGroupBuilder MapManagementApi(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1").RequireAuthorization();
        api.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            context.HttpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
            if (!HttpMethods.IsGet(context.HttpContext.Request.Method) && !HttpMethods.IsHead(context.HttpContext.Request.Method))
            {
                try { await context.HttpContext.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context.HttpContext); }
                catch (AntiforgeryValidationException) { return Results.Problem(statusCode: 400, title: "A valid antiforgery token is required."); }
            }
            try { return await next(context); }
            catch (OperationCanceledException) when (context.HttpContext.RequestAborted.IsCancellationRequested) { throw; }
            catch (ArgumentOutOfRangeException) { return Results.Problem(statusCode: 400, title: "Invalid request"); }
            catch (ArgumentException) { return Results.Problem(statusCode: 400, title: "Invalid request"); }
            catch (KeyNotFoundException) { return Results.Problem(statusCode: 404, title: "Not found"); }
            catch (InvalidOperationException) { return Results.Problem(statusCode: 409, title: "Operation unavailable"); }
            catch (StorageUnavailableException) { return Results.Problem(statusCode: 503, title: "Storage unavailable"); }
            catch (IOException) { return Results.Problem(statusCode: 503, title: "Persistent state unavailable"); }
            catch (Exception)
            {
                context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("ManagementApi").LogError("Management API request failed. TraceId={TraceId}", context.HttpContext.TraceIdentifier);
                return Results.Problem(statusCode: 500, title: "The request could not be completed.", extensions: new Dictionary<string, object?> { ["traceId"] = context.HttpContext.TraceIdentifier });
            }
        });

        api.MapGet("/session/csrf", (HttpContext http, IAntiforgery antiforgery) =>
        {
            var tokens = antiforgery.GetAndStoreTokens(http);
            return Results.Ok(new { requestToken = tokens.RequestToken, headerName = tokens.HeaderName });
        });

        api.MapGet("/system/status", async (ILibrarySnapshotStore library, IManagedMovieStorage storage,
            IUpdateControlClient updates, IMaintenanceGate maintenance, CancellationToken ct) =>
        {
            var libraryStatus = await library.GetStatusAsync(ct);
            var storageAvailable = true;
            try { await storage.GetSnapshotAsync(ct); } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } catch { storageAvailable = false; }
            var updater = await updates.ReadStatusAsync(ct);
            return Results.Ok(new { status = storageAvailable ? "Ready" : "Degraded", library = libraryStatus,
                storageAvailable, updater = new { updater.HelperAvailable, updater.Status, updater.LastCheckAt, updater.UpdatedAt },
                maintenance = new { maintenance.IsDraining, maintenance.ActiveOperations } });
        });

        api.MapGet("/movies", async (int? offset, int? limit, string? search, bool? savedOnly,
            MovieLibraryService movies, ISourceSizeEstimateStore estimates, CancellationToken ct) =>
        {
            var take = Math.Clamp(limit ?? 100, 1, 200);
            var skip = Math.Max(0, offset ?? 0);
            var all = await movies.GetMoviesAsync(ct);
            var filtered = all.Where(item => (savedOnly is null || item.IsSaved == savedOnly)
                && (string.IsNullOrWhiteSpace(search) || item.Movie.Title.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || item.Movie.ContentId.Contains(search, StringComparison.OrdinalIgnoreCase))).ToArray();
            var page = filtered.Skip(skip).Take(take).ToArray();
            var cached = await estimates.GetFreshBatchAsync(page.Where(item => item.IsSaved).Select(item => item.Movie.ContentId).ToArray(), ct);
            return Results.Ok(new { items = page.Select(item => new { item.Movie, item.IsSaved, managedFile = SafeManagedFile(item.ManagedFile),
                sourceEstimate = cached.GetValueOrDefault(item.Movie.ContentId) }), offset = skip, limit = take, total = filtered.Length });
        });
        api.MapGet("/movies/{contentId}", async (string contentId, MovieLibraryService movies, ISourceSizeEstimateStore estimates, CancellationToken ct) =>
        {
            var item = (await movies.GetMoviesAsync(ct)).SingleOrDefault(movie => movie.Movie.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase));
            if (item is null) return Results.NotFound();
            var estimate = await estimates.GetFreshAsync(contentId, estimates.CaptureContext(), ct);
            return Results.Ok(new { item.Movie, item.IsSaved, managedFile = SafeManagedFile(item.ManagedFile), sourceEstimate = estimate });
        });
        api.MapGet("/movies/{contentId}/source-estimate", async (string contentId, ISourceSizeEstimateStore estimates, CancellationToken ct) =>
        {
            var estimate = await estimates.GetFreshAsync(contentId, estimates.CaptureContext(), ct);
            return estimate is null ? Results.NotFound() : Results.Ok(estimate);
        });
        api.MapGet("/library/status", async (MovieLibraryService movies, CancellationToken ct) => Results.Ok(await movies.GetStatusAsync(ct)));
        api.MapPost("/library/checks", async (MovieLibraryService movies, CancellationToken ct) => Results.Accepted(value: await movies.CheckNowAsync(ct)));
        api.MapGet("/library/changes", async (int? offset, int? limit, MovieLibraryService movies, CancellationToken ct) =>
        {
            var all = await movies.GetChangesAsync(ct); var skip = Math.Max(0, offset ?? 0); var take = Math.Clamp(limit ?? 100, 1, 200);
            return Results.Ok(new { items = all.Skip(skip).Take(take), offset = skip, limit = take, total = all.Count });
        });
        api.MapGet("/storage", async (IManagedMovieStorage storage, CancellationToken ct) => SafeStorage(await storage.GetSnapshotAsync(ct)));
        api.MapPost("/movies/{contentId}/source-checks", async (string contentId, ILibrarySnapshotStore snapshots,
            IMovieSourcePreviewService previews, CancellationToken ct) =>
        {
            var movie = (await snapshots.GetSnapshotAsync(ct)).Movies.SingleOrDefault(item => item.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase));
            if (movie is null) return Results.NotFound();
            var result = await previews.RefreshAsync(movie, ct);
            return Results.Ok(new { status = result.Status.ToString(), message = result.Message, result.EstimatedSizeBytes, result.CheckedAt, result.ExpiresAt });
        });

        api.MapGet("/downloads", (IDownloadCoordinator downloads) => Results.Ok(downloads.GetJobs()));
        api.MapPost("/movies/{contentId}/downloads", async (string contentId, MovieLibraryService movies, ILibrarySnapshotStore snapshots,
            IDownloadCoordinator downloads, CancellationToken ct) =>
        {
            var movie = (await snapshots.GetSnapshotAsync(ct)).Movies.SingleOrDefault(item => item.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase));
            if (movie is null) return Results.NotFound();
            await snapshots.AdmitSavedMovieAsync(contentId, token => downloads.QueueAsync(movie, token), ct);
            return Results.Accepted($"/api/v1/downloads", new { contentId, status = "Queued" });
        });
        api.MapPost("/movies/{contentId}/download-cancellation", async (string contentId, IDownloadCoordinator downloads, CancellationToken ct) =>
        { await downloads.CancelAsync(contentId, ct); return Results.Accepted(value: new { contentId, status = "CancellationRequested" }); });
        api.MapDelete("/movies/{contentId}/managed-file", async (string contentId, IManagedMovieStorage storage, CancellationToken ct) =>
        { await storage.DeleteManagedMovieAsync(contentId, ct); return Results.NoContent(); });
        api.MapPost("/movie-batches", async (MovieBatch input, ILibrarySnapshotStore snapshots, IManagedMovieStorage storage,
            IDownloadCoordinator downloads, IMovieSourcePreviewService previews, CancellationToken ct) =>
        {
            if (input.ContentIds is null || input.ContentIds.Count is < 1 or > 50 || input.ContentIds.Any(string.IsNullOrWhiteSpace)
                || input.ContentIds.Distinct(StringComparer.OrdinalIgnoreCase).Count() != input.ContentIds.Count
                || input.Action is not ("download" or "delete-managed" or "check-sources")) return Results.BadRequest();
            var current = await snapshots.GetSnapshotAsync(ct);
            var items = new List<object>();
            foreach (var id in input.ContentIds)
            {
                try
                {
                    if (input.Action is "download" or "check-sources")
                    {
                        var movie = current.Movies.SingleOrDefault(item => item.ContentId.Equals(id, StringComparison.OrdinalIgnoreCase));
                        if (movie is null) { items.Add(new { contentId = id, status = "Skipped", reason = "NotSaved" }); continue; }
                        if (input.Action == "download")
                            await snapshots.AdmitSavedMovieAsync(id, token => downloads.QueueAsync(movie, token), ct);
                        else
                        {
                            var preview = await previews.RefreshAsync(movie, ct);
                            items.Add(new { contentId = id, status = preview.Status.ToString(), reason = (string?)null, preview.EstimatedSizeBytes, preview.CheckedAt });
                            continue;
                        }
                    }
                    else await storage.DeleteManagedMovieAsync(id, ct);
                    items.Add(new { contentId = id, status = "Accepted", reason = (string?)null });
                }
                catch (Exception exception) when (exception is InvalidOperationException or IOException)
                { items.Add(new { contentId = id, status = "Failed", reason = exception is IOException ? "StorageUnavailable" : "OperationRejected" }); }
            }
            return Results.Ok(new { action = input.Action, items });
        });

        api.MapGet("/logs", async (int? limit, long? afterId, string? severity, string? code, string? contentId,
            IApplicationEventLog log, CancellationToken ct) =>
        {
            var take = Math.Clamp(limit ?? 200, 1, 500);
            var events = afterId is null ? await log.ReadRecentAsync(take, ct) : await log.ReadAfterAsync(Math.Max(0, afterId.Value), take, ct);
            var filtered = events.Where(item => (string.IsNullOrWhiteSpace(severity) || item.Severity.Equals(severity, StringComparison.OrdinalIgnoreCase))
                && (string.IsNullOrWhiteSpace(code) || item.Code.Equals(code, StringComparison.OrdinalIgnoreCase))
                && (string.IsNullOrWhiteSpace(contentId) || item.ContentId?.Equals(contentId, StringComparison.OrdinalIgnoreCase) == true));
            var items = filtered.ToArray();
            return Results.Ok(new { items, nextAfterId = items.Length == 0 ? afterId ?? 0 : items.Max(item => item.Id), hasMore = items.Length == take });
        });

        api.MapGet("/settings", async (IApplicationSettingsStore settings, ILibraryCheckPreferencesStore libraryChecks,
            IUpdateControlClient updates, IConfiguration config, CancellationToken ct) =>
        {
            var saved = await settings.ReadAsync(ct);
            var updateStatus = await updates.ReadStatusAsync(ct);
            return Results.Ok(new { updatePreferences = saved.Settings, saved.IsCorrupt, saved.IsMissing,
                libraryCheckIntervalMinutes = await libraryChecks.GetIntervalMinutesAsync(ct), updateStatus,
                integrations = new {
                    nuvio = new { emailConfigured = Configured(config, "NUVIO_EMAIL"), passwordConfigured = Configured(config, "NUVIO_PASSWORD"), apiKeyConfigured = Configured(config, "NUVIO_API_KEY") },
                    aioStreams = new { manifestUrlConfigured = Configured(config, "AIOSTREAMS_MANIFEST_URL"), uuidConfigured = Configured(config, "AIOSTREAMS_USER_UUID"), passwordConfigured = Configured(config, "AIOSTREAMS_USER_PASSWORD") },
                    jellyfin = new { baseUrlConfigured = Configured(config, "JELLYFIN_BASE_URL"), apiKeyConfigured = Configured(config, "JELLYFIN_API_KEY"), enabled = false },
                    homeAssistant = new { baseUrlConfigured = Configured(config, "HOME_ASSISTANT_BASE_URL"), apiKeyConfigured = Configured(config, "HOME_ASSISTANT_API_KEY"), enabled = false }
                }});
        });
        api.MapGet("/settings/library/check-interval-minutes", async (ILibraryCheckPreferencesStore store, CancellationToken ct) => Results.Ok(new { value = await store.GetIntervalMinutesAsync(ct), minimum = 5, maximum = 1440 }));
        api.MapPut("/settings/library/check-interval-minutes", async (SettingValue<int> input, ILibraryCheckPreferencesStore store, CancellationToken ct) =>
         { await store.SetIntervalMinutesAsync(input.Value); return Results.Ok(new { value = await store.GetIntervalMinutesAsync(ct) }); });
        api.MapGet("/settings/updates", async (IApplicationSettingsStore store, CancellationToken ct) => Results.Ok(await store.ReadAsync(ct)));
        api.MapGet("/settings/updates/automatic-enabled", async (IApplicationSettingsStore store, CancellationToken ct) =>
        { var result = await store.ReadAsync(ct); return Results.Ok(new { value = result.Settings.AutomaticUpdatesEnabled, result.IsCorrupt, result.IsMissing }); });
        api.MapPut("/settings/updates/automatic-enabled", async (SettingValue<bool> input, IApplicationSettingsStore store, CancellationToken ct) =>
        {
            var current = await store.ReadAsync(ct);
            if (current.IsCorrupt) return Results.Problem(statusCode: 409, title: "Saved update settings are corrupt; repair is required.");
            var updated = current.Settings with { AutomaticUpdatesEnabled = input.Value };
            await store.SaveAsync(updated, ct); return Results.Ok(new { value = updated.AutomaticUpdatesEnabled });
        });
        api.MapGet("/settings/updates/check-frequency", async (IApplicationSettingsStore store, CancellationToken ct) =>
        { var result = await store.ReadAsync(ct); return Results.Ok(new { value = result.Settings.UpdateFrequency, result.IsCorrupt, result.IsMissing }); });
        api.MapPut("/settings/updates/check-frequency", async (SettingValue<UpdateCheckFrequency> input, IApplicationSettingsStore store, CancellationToken ct) =>
        {
            if (!Enum.IsDefined(input.Value)) return Results.BadRequest();
            var current = await store.ReadAsync(ct);
            if (current.IsCorrupt) return Results.Problem(statusCode: 409, title: "Saved update settings are corrupt; repair is required.");
            var updated = current.Settings with { UpdateFrequency = input.Value };
            await store.SaveAsync(updated, ct); return Results.Ok(new { value = updated.UpdateFrequency });
        });
        api.MapPut("/settings/updates", async (ApplicationSettings input, IApplicationSettingsStore store, CancellationToken ct) =>
        {
            if (input.SchemaVersion != 1 || !Enum.IsDefined(input.UpdateFrequency)) return Results.BadRequest();
            var current = await store.ReadAsync(ct);
            if (current.IsCorrupt) return Results.Problem(statusCode: 409, title: "Saved update settings are corrupt; repair is required.");
            await store.SaveAsync(input, ct); return Results.Ok(input);
         });
        api.MapGet("/settings/integrations/{integration}/{field}", (string integration, string field, IConfiguration config) =>
        {
            var key = CredentialKey(integration, field); return key is null ? Results.NotFound() : Results.Ok(new { configured = Configured(config, key), secret = true });
        });
        api.MapPut("/settings/integrations/{integration}/{field}", async (string integration, string field, CredentialUpdate input,
            IIntegrationCredentialClient credentials, CancellationToken ct) =>
        {
            var key = CredentialKey(integration, field); if (key is null) return Results.NotFound();
            if (input.Action == "set" && (string.IsNullOrWhiteSpace(input.Value) || input.Value.Length > 4096 || input.Value.Any(char.IsControl))) return Results.BadRequest();
            if (input.Action is not ("set" or "clear") || (input.Action == "set" && input.Value is null) || (input.Action == "clear" && input.Value is not null)) return Results.BadRequest();
            var id = await credentials.SubmitAsync(input.Action == "set" ? new Dictionary<string,string> { [key] = input.Value! } : new Dictionary<string,string>(),
                input.Action == "clear" ? [key] : [], ct);
            return Results.Accepted(value: new { requestId = id, status = "Queued" });
        });
        api.MapPut("/settings/integrations", async (CredentialBatch input, IIntegrationCredentialClient credentials, CancellationToken ct) =>
        {
            if (input.Changes is null || input.Clear is null || input.Changes.Count + input.Clear.Count is < 1 or > 10) return Results.BadRequest();
            var validKeys = new HashSet<string>(StringComparer.Ordinal) {
                "NUVIO_EMAIL", "NUVIO_PASSWORD", "NUVIO_API_KEY", "AIOSTREAMS_MANIFEST_URL", "AIOSTREAMS_USER_UUID", "AIOSTREAMS_USER_PASSWORD",
                "JELLYFIN_BASE_URL", "JELLYFIN_API_KEY", "HOME_ASSISTANT_BASE_URL", "HOME_ASSISTANT_API_KEY" };
            if (input.Changes.Keys.Any(key => !validKeys.Contains(key)) || input.Clear.Any(key => !validKeys.Contains(key))
                || input.Changes.Keys.Intersect(input.Clear, StringComparer.Ordinal).Any()) return Results.BadRequest();
            var id = await credentials.SubmitAsync(input.Changes, input.Clear, ct);
            return Results.Accepted(value: new { requestId = id, status = "Queued" });
        });

        api.MapGet("/updates/status", async (IUpdateControlClient updates, CancellationToken ct) => Results.Ok(await updates.ReadStatusAsync(ct)));
        api.MapGet("/operations/{operationId}", async (string operationId, IUpdateControlClient updates, CancellationToken ct) =>
        {
            if (!Guid.TryParseExact(operationId, "N", out _)) return Results.NotFound();
            var status = await updates.ReadStatusAsync(ct);
            if (!string.Equals(status.RequestId, operationId, StringComparison.Ordinal)) return Results.NotFound();
            var complete = status.Status is "UpToDate" or "UpdateAvailable" or "Updated" or "RolledBack" or "DeferredBusy" or "TargetDigestNotAvailable";
            return Results.Ok(new { operationId, kind = "Update", status = status.Status, status.Message, status.AvailableDigest,
                status.UpdatedAt, complete });
        });
        api.MapPost("/updates/checks", async (IUpdateControlClient updates, CancellationToken ct) => Results.Accepted(value: new { requestId = await updates.RequestCheckAsync(ct), status = "Requested" }));
        api.MapPost("/updates/applications", async (UpdateApply input, IUpdateControlClient updates, CancellationToken ct) => Results.Accepted(value: new { requestId = await updates.RequestApplyAsync(input.Digest, ct), status = "Requested" }));
        return api;
    }

    private static bool Configured(IConfiguration configuration, string key) => !string.IsNullOrWhiteSpace(configuration[key]);
    private static IResult SafeStorage(NuvioDownloader.Core.Storage.StorageSnapshot storage) => Results.Ok(new
    {
        storage.TotalBytes, storage.AvailableBytes, storage.ManagedBytes, storage.ManagedMovieCount,
        storage.StagingTotalBytes, storage.StagingAvailableBytes, storage.StagingSharesMediaFilesystem
    });
    private static object? SafeManagedFile(NuvioDownloader.Core.Movies.ManagedMovieFile? file) => file is null ? null : new
    { file.ContentId, file.Title, file.FileName, file.SizeBytes, file.DownloadedAt, file.IsPresent };
    private static string? CredentialKey(string integration, string field) => (integration.ToLowerInvariant(), field.ToLowerInvariant()) switch
    {
        ("nuvio", "email") => "NUVIO_EMAIL", ("nuvio", "password") => "NUVIO_PASSWORD", ("nuvio", "api-key") => "NUVIO_API_KEY",
        ("aiostreams", "manifest-url") => "AIOSTREAMS_MANIFEST_URL", ("aiostreams", "uuid") => "AIOSTREAMS_USER_UUID", ("aiostreams", "password") => "AIOSTREAMS_USER_PASSWORD",
        ("jellyfin", "base-url") => "JELLYFIN_BASE_URL", ("jellyfin", "api-key") => "JELLYFIN_API_KEY",
        ("home-assistant", "base-url") => "HOME_ASSISTANT_BASE_URL", ("home-assistant", "api-key") => "HOME_ASSISTANT_API_KEY", _ => null
    };
    public sealed record SettingValue<T>(T Value);
    public sealed record CredentialUpdate(string Action, string? Value);
    public sealed record CredentialBatch(IReadOnlyDictionary<string, string> Changes, IReadOnlyList<string> Clear);
    public sealed record UpdateApply(string Digest);
    public sealed record MovieBatch(string Action, IReadOnlyList<string> ContentIds);
}
