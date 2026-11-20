using System.Text.Json;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Settings;

namespace NuvioDownloader.Infrastructure.Configuration;

public sealed class FileUpdateControlClient(IOptions<MaintenanceControlOptions> options) : IUpdateControlClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> SafeStates = new(StringComparer.Ordinal)
    {
        "Waiting", "CheckingRegistry", "UpToDate", "UpdateAvailable", "Preparing", "CancellingWork", "Downloading", "Installing", "Restarting", "Restarted", "RestartFailed", "Draining", "Updated", "RolledBack", "Failed", "DeferredBusy",
        "RegistryCredentialMissing", "RegistryCredentialInvalid", "RegistryAuthenticationFailed", "RegistryCheckTimedOut", "DockerUnavailable", "DockerOperationFailed",
        "ComposeUnavailable", "ComposeOperationFailed", "ImageDigestUnavailable", "MediaStorageUnavailable",
        "MediaStorageMarkerMismatch", "ReadinessFailed", "RollbackFailed", "UnexpectedFailure",
        "ControlStorageUnavailable", "ConfigurationUnavailable", "ConfigurationPermissionsInvalid", "UpdateRecoveryRequired", "MaintenanceReleaseFailed",
        "CredentialRequestInvalid", "CredentialsApplied", "CredentialsRolledBack", "CredentialRecoveryRequired", "RollbackReferenceUnavailable",
        "TargetDigestNotAvailable"
    };
    private static readonly IReadOnlyDictionary<string, string> SafeMessages = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Waiting"] = "Waiting for the next scheduled check.",
        ["CheckingRegistry"] = "Checking the latest image metadata.",
        ["UpToDate"] = "The installed image is current.",
        ["UpdateAvailable"] = "A newer image is available.",
        ["Draining"] = "Waiting for active application work to finish.",
        ["Preparing"] = "Preparing the verified update.",
        ["CancellingWork"] = "Cancelling queued work and waiting for safe cleanup.",
        ["Downloading"] = "Downloading the latest verified image.",
        ["Installing"] = "Installing the verified image.",
        ["Restarting"] = "Restarting the application and checking readiness.",
        ["Restarted"] = "The application restarted and passed readiness checks.",
        ["RestartFailed"] = "The application restart did not pass readiness checks; operator attention may be required.",
        ["Failed"] = "The update failed; check updater status and recovery state.",
        ["Updated"] = "The new image passed readiness checks.",
        ["RolledBack"] = "The update failed readiness checks; the previous image was restored.",
        ["DeferredBusy"] = "Application work did not become idle before the deadline; no update was applied.",
        ["RegistryCredentialMissing"] = "A dedicated read-only GHCR credential is not configured.",
        ["RegistryCredentialInvalid"] = "The dedicated GHCR credential file is invalid.",
        ["RegistryAuthenticationFailed"] = "GHCR authentication failed.",
        ["RegistryCheckTimedOut"] = "The image check took too long; try again shortly.",
        ["DockerUnavailable"] = "Docker is unavailable.",
        ["DockerOperationFailed"] = "The image check failed.",
        ["ComposeUnavailable"] = "Docker Compose is unavailable.",
        ["ComposeOperationFailed"] = "The deployment configuration could not be validated or applied.",
        ["ImageDigestUnavailable"] = "The registry image digest could not be determined.",
        ["RollbackReferenceUnavailable"] = "A digest-pinned rollback reference could not be confirmed; the update was not applied.",
        ["MediaStorageUnavailable"] = "The expected SSD mount is unavailable.",
        ["MediaStorageMarkerMismatch"] = "The SSD identity markers do not match.",
        ["ReadinessFailed"] = "The updated container did not become ready.",
        ["RollbackFailed"] = "The previous image could not be restored; operator attention is required.",
        ["UnexpectedFailure"] = "The updater failed unexpectedly; check the safe status code.",
        ["ControlStorageUnavailable"] = "Updater control storage is unavailable.",
        ["ConfigurationUnavailable"] = "Deployment configuration is unavailable.",
        ["ConfigurationPermissionsInvalid"] = "Deployment configuration permissions are unsafe.",
        ["UpdateRecoveryRequired"] = "A prior update transaction requires safe recovery.",
        ["MaintenanceReleaseFailed"] = "Maintenance could not be released; operator attention is required.",
        ["CredentialRequestInvalid"] = "The credential request was rejected.",
        ["CredentialsApplied"] = "Integration credentials were updated and the application restarted.",
        ["CredentialsRolledBack"] = "Credential changes failed after restart; the previous configuration was restored.",
        ["CredentialRecoveryRequired"] = "Credential recovery is required; maintenance remains closed.",
        ["TargetDigestNotAvailable"] = "The requested image is no longer the currently verified available update."
    };
    private string InboxPath => options.Value.InboxPath;
    private string StatusPath => options.Value.StatusPath;

    public async Task<UpdateStatusSnapshot> ReadStatusAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var info = new FileInfo(StatusPath);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length is <= 0 or > 8192)
            {
                return UnavailableStatus();
            }

            await using var stream = new FileStream(StatusPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, useAsync: true);
            var status = await JsonSerializer.DeserializeAsync<HelperStatus>(stream, JsonOptions, cancellationToken);
            if (status is null || status.SchemaVersion != 1 || !SafeStates.Contains(status.Status)
                || !DateTimeOffset.TryParse(status.UpdatedAt, out var updatedAt)
                || updatedAt > DateTimeOffset.UtcNow.AddMinutes(2))
            {
                return UnavailableStatus();
            }

            DateTimeOffset? lastCheck = DateTimeOffset.TryParse(status.LastCheckAt, out var parsedLastCheck) ? parsedLastCheck : null;
            var digest = status.AvailableDigest is { } value && System.Text.RegularExpressions.Regex.IsMatch(value, "^sha256:[0-9a-f]{64}$")
                ? value
                : null;
            var available = status.HelperAvailable && status.Status is not ("RegistryCredentialMissing" or "RegistryAuthenticationFailed" or "RollbackFailed" or "UnexpectedFailure");
            var requestId = Guid.TryParseExact(status.RequestId, "N", out _) ? status.RequestId : null;
            return new UpdateStatusSnapshot(available, status.CredentialEditorAvailable, status.Status, SafeMessages[status.Status], lastCheck, updatedAt, digest, requestId,
                SafeVersion(status.RunningVersion), SafeVersion(status.LatestVersion), status.RestartAvailable);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return UnavailableStatus();
        }
    }

    public async Task<string> RequestCheckAsync(CancellationToken cancellationToken = default)
        => await RequestOperationAsync("CheckOnly", null, cancellationToken);

    public async Task<string> RequestUpdateNowAsync(CancellationToken cancellationToken = default)
    {
        return await RequestOperationAsync("UpdateNow", null, cancellationToken);
    }

    public async Task<string> RequestRestartAsync(CancellationToken cancellationToken = default)
    {
        var status = await ReadStatusAsync(cancellationToken);
        if (!status.HelperAvailable)
            throw new InvalidOperationException("The host updater is not available; no restart was requested.");
        if (!status.RestartAvailable)
            throw new InvalidOperationException("The installed host updater does not support safe restart yet. Install the current verified updater; no unsupported request was submitted.");
        if (status.Status is "Preparing" or "CancellingWork" or "Downloading" or "Installing" or "Restarting" or "Draining")
            throw new InvalidOperationException("The updater is already handling another maintenance operation.");
        return await RequestOperationAsync("RestartNow", null, cancellationToken);
    }

    private async Task<string> RequestOperationAsync(string action, string? digest, CancellationToken cancellationToken)
    {
        try
        {
            var inbox = new DirectoryInfo(InboxPath);
            if (!inbox.Exists || (inbox.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException("The update helper is not ready.");
            }

            var id = Guid.NewGuid().ToString("N");
            var path = Path.Combine(InboxPath, "update-operation.json");
            if (File.Exists(path)) throw new InvalidOperationException("An updater request is already pending.");
            var temp = Path.Combine(InboxPath, $".update-operation-{id}.tmp");
            var payload = JsonSerializer.SerializeToUtf8Bytes(new UpdateOperationRequest(1, id, action,
                DateTimeOffset.UtcNow, digest), JsonOptions);
            try
            {
                await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
                {
                    if (OperatingSystem.IsLinux())
                    {
                        File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    }
                    await stream.WriteAsync(payload, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                }
                File.Move(temp, path);
            }
            finally
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }

            return id;
        }
        catch (IOException) when (File.Exists(Path.Combine(InboxPath, "update-operation.json")))
        {
            throw new InvalidOperationException("An updater request is already pending.");
        }
        catch (IOException)
        {
            throw new InvalidOperationException("The updater request could not be saved. Check that maintenance storage is available.");
        }
    }

    private static UpdateStatusSnapshot UnavailableStatus() =>
        new(false, false, "NotInstalled", "The LXC update helper is not installed or has not reported recently.", null, null);

    private static string? SafeVersion(string? value) => value is { Length: <= 64 }
        && System.Text.RegularExpressions.Regex.IsMatch(value, "^(?:v[0-9][0-9A-Za-z.+-]* · )?[0-9a-f]{7}$")
        ? value : null;

    private sealed record HelperStatus(
        int SchemaVersion,
        bool HelperAvailable,
        bool CredentialEditorAvailable,
        string Status,
        string? UpdatedAt,
        string? LastCheckAt,
        string? AvailableDigest,
        string? RequestId = null,
        string? RunningVersion = null,
        string? LatestVersion = null,
        bool RestartAvailable = false);

    private sealed record UpdateOperationRequest(int SchemaVersion, string RequestId, string Action,
        DateTimeOffset CreatedAtUtc, string? TargetDigest);
}
