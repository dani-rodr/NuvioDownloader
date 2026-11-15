using Microsoft.AspNetCore.Mvc;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Settings;
using NuvioDownloader.Core.Jellyfin;

namespace NuvioDownloader.Web.Api;

[ApiController, Route("api/v1/settings")]
public sealed class SettingsController(
    IApplicationSettingsStore settings,
    ILibraryCheckPreferencesStore libraryChecks,
    ILibrarySnapshotStore librarySnapshots,
    IUpdateControlClient updates,
    IIntegrationCredentialClient credentials,
    IJellyfinConfigurationStore jellyfinConfiguration,
    IConfiguration configuration) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var saved = await settings.ReadAsync(ct);
        var updater = await updates.ReadStatusAsync(ct);
        var jellyfin = await jellyfinConfiguration.GetStatusAsync(ct);
        return Ok(new { updatePreferences = saved.Settings, saved.IsCorrupt, saved.IsMissing,
            libraryCheckIntervalMinutes = await libraryChecks.GetIntervalMinutesAsync(ct), updateStatus = updater,
            integrations = new { nuvio = new { emailConfigured = Configured("NUVIO_EMAIL"), passwordConfigured = Configured("NUVIO_PASSWORD"), apiKeyConfigured = Configured("NUVIO_API_KEY") },
                aioStreams = new { manifestUrlConfigured = Configured("AIOSTREAMS_MANIFEST_URL"), uuidConfigured = Configured("AIOSTREAMS_USER_UUID"), passwordConfigured = Configured("AIOSTREAMS_USER_PASSWORD") },
                jellyfin = new { configured = jellyfin.Configured, databaseConfigured = jellyfin.DatabaseConfigured,
                    legacyConfigurationAvailable = jellyfin.LegacyConfigurationAvailable,
                    legacyImportCompleted = jellyfin.LegacyImportCompleted, safeError = jellyfin.SafeError } } });
    }

    [HttpPut("library")]
    public async Task<IActionResult> SaveLibrary([FromBody] LibrarySettingsInput input, CancellationToken ct)
    { await libraryChecks.SetIntervalMinutesAsync(input.CheckIntervalMinutes); return Ok(new { checkIntervalMinutes = await libraryChecks.GetIntervalMinutesAsync(ct) }); }

    [HttpPut("updates")]
    public async Task<IActionResult> SaveUpdates([FromBody] ApplicationSettings input, CancellationToken ct)
    {
        if (input.SchemaVersion != 1 || !Enum.IsDefined(input.UpdateFrequency)) return BadRequest();
        var current = await settings.ReadAsync(ct);
        if (current.IsCorrupt) return Conflict(new ProblemDetails { Status = 409, Title = "Saved update settings are corrupt; repair is required." });
        var saved = input with { AutoManageSavedMovies = current.Settings.AutoManageSavedMovies };
        await settings.SaveAsync(saved, ct);
        return Ok(saved);
    }

    [HttpPut("auto-manage")]
    public async Task<IActionResult> SaveAutoManage([FromBody] AutoManageInput input, CancellationToken ct)
    {
        var current = await settings.ReadAsync(ct);
        if (current.IsCorrupt) return Conflict(new ProblemDetails { Status = 409, Title = "Saved settings are corrupt; repair is required." });
        if (input.Enabled)
        {
            var check = await librarySnapshots.RunCheckAsync("manual", ct);
            if (!check.HasSuccessfulSnapshot || check.SafeError is not null)
                return Conflict(new ProblemDetails { Status = 409, Title = "Auto-manage requires a successful Nuvio check to establish its no-backfill baseline." });
        }
        var updated = current.Settings with { AutoManageSavedMovies = input.Enabled };
        await settings.SaveAsync(updated, ct);
        return Ok(new { enabled = updated.AutoManageSavedMovies });
    }

    [HttpPut("integrations")]
    public async Task<IActionResult> SaveCredentials([FromBody] CredentialBatch input, CancellationToken ct)
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal) { "NUVIO_EMAIL", "NUVIO_PASSWORD", "NUVIO_API_KEY", "AIOSTREAMS_MANIFEST_URL", "AIOSTREAMS_USER_UUID", "AIOSTREAMS_USER_PASSWORD" };
        if (input.Changes is null || input.Clear is null || input.Changes.Count + input.Clear.Count is < 1 or > 6
            || input.Changes.Keys.Any(key => !allowed.Contains(key)) || input.Clear.Any(key => !allowed.Contains(key))
            || input.Changes.Keys.Intersect(input.Clear, StringComparer.Ordinal).Any()) return BadRequest();
        return Accepted(value: new { requestId = await credentials.SubmitAsync(input.Changes, input.Clear, ct), status = "Queued" });
    }

    private bool Configured(string key) => !string.IsNullOrWhiteSpace(configuration[key]);
    public sealed record LibrarySettingsInput(int CheckIntervalMinutes);
    public sealed record AutoManageInput(bool Enabled);
    public sealed record CredentialBatch(IReadOnlyDictionary<string, string> Changes, IReadOnlyList<string> Clear);
}
