using System.Text.Json;

namespace NuvioDownloader.Updater;

internal sealed class UpdateApplier(string root, IProcessRunner runner, TimeProvider clock, bool enforceLinuxLayout = true,
    string mediaRoot = "/media", string mountInfoPath = "/proc/self/mountinfo", UpdaterTimeouts? timeouts = null)
{
    private const string Image = "ghcr.io/dani-rodr/nuviodownloader";
    private const int MaximumControlFileBytes = 4096;
    private readonly UpdaterTimeouts _timeouts = timeouts ?? UpdaterTimeouts.Production;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private string ControlDirectory => Path.Combine(root, "control");
    private string StatusPath => Path.Combine(ControlDirectory, "status", "update-status.json");
    private string MaintenancePath => Path.Combine(ControlDirectory, "maintenance", "maintenance-request.json");
    private string AcknowledgmentPath => Path.Combine(ControlDirectory, "ack", "maintenance-ack.json");
    private string CredentialAcknowledgmentPath => Path.Combine(ControlDirectory, "status", "credential-cache-ack.json");
    private string TransactionPath => Path.Combine(ControlDirectory, "update-transaction.json");
    private string EnvironmentPath => Path.Combine(root, ".env");
    private string ComposePath => Path.Combine(root, "compose.lxc.yaml");

    public async Task<UpdaterResult> ApplyAsync(UpdaterRequest request, CancellationToken cancellationToken, bool acquireProcessLock = true)
    {
        if (request.Action != "Apply" || request.TargetDigest is null)
            throw new UpdaterOperationException("UnsupportedAction");
        EnsureDeploymentLayout();
        using var updateLock = acquireProcessLock ? UpdateProcessLock.Acquire(root, enforceLinuxLayout) : null;
        var availableDigest = await ReadAvailableDigestAsync(cancellationToken);
        if (!string.Equals(availableDigest, request.TargetDigest, StringComparison.Ordinal))
            throw new UpdaterOperationException("TargetDigestNotAvailable");
        var previousImageId = await DockerAsync(["inspect", "--format", "{{.Image}}", "nuvio-downloader"], cancellationToken);
        previousImageId = previousImageId.Trim();
        var latestDigest = await ReadLatestPlatformDigestAsync(previousImageId, cancellationToken);
        if (!string.Equals(latestDigest, request.TargetDigest, StringComparison.Ordinal))
        {
            await WriteStatusAsync(request.RequestId, "UpdateAvailable", "A newer verified image is available; check again before applying.", latestDigest, cancellationToken);
            throw new UpdaterOperationException("TargetDigestNotAvailable");
        }

        await PullTargetImageAsync(request.TargetDigest, cancellationToken);
        var previousDigest = await ReadImageDigestAsync(previousImageId, cancellationToken);
        var previousTag = "latest@" + previousDigest;
        var newTag = "latest@" + request.TargetDigest;
        ValidateImageTag(previousTag);
        ValidateImageTag(newTag);
        ValidateStorageMarkers();
        await ComposeAsync(["config", "--quiet"], TimeSpan.FromSeconds(60), cancellationToken);
        await WriteStatusAsync(request.RequestId, "Preparing", "Preparing the verified update and recovery state.", request.TargetDigest, cancellationToken);

        var transactionWritten = false;
        DateTimeOffset expiry;
        try
        {
            await WriteStatusAsync(request.RequestId, "CancellingWork", "Cancelling queued work and waiting for safe cleanup.", request.TargetDigest, cancellationToken);
            await WriteMaintenanceRequestAsync(request.RequestId, clock.GetUtcNow() + _timeouts.Drain, cancellationToken);
            if (!await WaitForIdleAsync(request.RequestId, null, _timeouts.Drain, cancellationToken))
            {
                DeleteRegularFile(MaintenancePath);
                await WriteStatusAsync(request.RequestId, "DeferredBusy", "Application work did not become idle; no update was applied.", request.TargetDigest, cancellationToken);
                return new UpdaterResult(1, request.RequestId, "DeferredBusy", "Application work did not become idle; no update was applied.");
            }

            expiry = clock.GetUtcNow() + _timeouts.RecoveryLifetime;
            await WriteTransactionAsync(new UpdateTransaction(1, request.RequestId, previousTag, newTag, expiry), cancellationToken);
            transactionWritten = true;
        }
        catch
        {
            if (!transactionWritten) DeleteRegularFile(MaintenancePath);
            throw;
        }

        try
        {
            await WriteMaintenanceRequestAsync(request.RequestId, expiry, cancellationToken);
            await WriteStatusAsync(request.RequestId, "Installing", "Installing the verified image.", request.TargetDigest, cancellationToken);
            await ReplaceImageTagAsync(newTag, cancellationToken);
            await ComposeAsync(["config", "--quiet"], TimeSpan.FromSeconds(60), cancellationToken);
            await ComposeAsync(["up", "-d", "--force-recreate", "--pull", "never"], TimeSpan.FromSeconds(120), cancellationToken);
            await WriteStatusAsync(request.RequestId, "Restarting", "Restarting the application and checking readiness.", request.TargetDigest, cancellationToken);
            if (!await WaitForHealthyAsync(_timeouts.Readiness, cancellationToken))
                throw new UpdaterOperationException("ReadinessFailed");
            var startedAt = await ReadContainerStartedAtAsync(cancellationToken);
            if (!await WaitForIdleAsync(request.RequestId, startedAt, _timeouts.RestartAck, cancellationToken))
                throw new UpdaterOperationException("ReadinessFailed");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            if (!await RollbackAsync(previousTag, request.RequestId, cancellationToken))
            {
                await WriteStatusAsync(request.RequestId, "RollbackFailed", "Update and rollback readiness checks failed; maintenance remains closed.", request.TargetDigest, CancellationToken.None);
                throw new UpdaterOperationException("RollbackFailed");
            }

            DeleteRegularFile(TransactionPath);
            DeleteRegularFile(MaintenancePath);
            await WriteStatusAsync(request.RequestId, "RolledBack", "The update failed readiness checks; the previous image was restored.", request.TargetDigest, CancellationToken.None);
            return new UpdaterResult(1, request.RequestId, "RolledBack", "The previous image was restored.");
        }

        DeleteRegularFile(TransactionPath);
        DeleteRegularFile(MaintenancePath);
        await WriteStatusAsync(request.RequestId, "Updated", "The new image passed readiness checks.", request.TargetDigest, cancellationToken);
        return new UpdaterResult(1, request.RequestId, "Updated", "The new image passed readiness checks.");
    }

    public async Task<UpdaterResult> RestartAsync(UpdaterRequest request, CancellationToken cancellationToken, bool acquireProcessLock = true)
    {
        if (request.Action != "RestartNow" || request.TargetDigest is not null)
            throw new UpdaterOperationException("UnsupportedAction");
        EnsureDeploymentLayout();
        using var updateLock = acquireProcessLock ? UpdateProcessLock.Acquire(root, enforceLinuxLayout) : null;
        try
        {
            await ComposeAsync(["config", "--quiet"], TimeSpan.FromSeconds(60), cancellationToken);
            await WriteStatusAsync(request.RequestId, "Preparing", "Preparing a safe application restart.", null, cancellationToken);
            await WriteMaintenanceRequestAsync(request.RequestId, clock.GetUtcNow() + _timeouts.Drain,
                cancellationToken, "Restart");
            await WriteStatusAsync(request.RequestId, "CancellingWork",
                "Cancelling queued and active downloads/source checks, then safely finishing cleanup before restart.", null, cancellationToken);
            if (!await WaitForIdleAsync(request.RequestId, null, _timeouts.Drain, cancellationToken))
            {
                DeleteRegularFile(MaintenancePath);
                await WriteStatusAsync(request.RequestId, "DeferredBusy",
                    "Application work did not become idle; no restart was performed.", null, cancellationToken);
                return new UpdaterResult(1, request.RequestId, "DeferredBusy", "Application work did not become idle; no restart was performed.");
            }

            await WriteMaintenanceRequestAsync(request.RequestId, clock.GetUtcNow() + _timeouts.RecoveryLifetime,
                cancellationToken, "Restart");
            await WriteStatusAsync(request.RequestId, "Restarting", "Restarting the application and checking readiness.", null, cancellationToken);
            await ComposeAsync(["restart", "--timeout", "60", "nuvio-downloader"], TimeSpan.FromSeconds(90), cancellationToken);
            if (!await WaitForHealthyAsync(_timeouts.Readiness, cancellationToken))
                throw new UpdaterOperationException("ReadinessFailed");
            var startedAt = await ReadContainerStartedAtAsync(cancellationToken);
            if (!await WaitForIdleAsync(request.RequestId, startedAt, _timeouts.RestartAck, cancellationToken))
                throw new UpdaterOperationException("ReadinessFailed");

            DeleteRegularFile(MaintenancePath);
            await WriteStatusAsync(request.RequestId, "Restarted", "The application restarted and passed readiness checks.", null, cancellationToken);
            return new UpdaterResult(1, request.RequestId, "Restarted", "The application restarted and passed readiness checks.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            await WriteStatusAsync(request.RequestId, "RestartFailed",
                exception is UpdaterOperationException ? "The application did not pass restart readiness checks." : "The application restart failed safely.",
                null, CancellationToken.None);
            return new UpdaterResult(1, request.RequestId, "RestartFailed", "The application restart failed safely.");
        }
    }

    public async Task<UpdaterResult> ApplyCredentialChangeAsync(CredentialChangeRequest request,
        CancellationToken cancellationToken, bool acquireProcessLock = true)
    {
        EnsureDeploymentLayout();
        using var updateLock = acquireProcessLock ? UpdateProcessLock.Acquire(root, enforceLinuxLayout) : null;
        if (request.Invalid)
            return await ResolveCredentialRequestAsync(request.RequestId, "CredentialRequestInvalid",
                "The credential request was rejected.", cancellationToken);
        try
        {
            CredentialRequestReader.ValidateRequest(request, request.RequestId);
            ValidateStorageMarkers();
            EnsureRegularFile(EnvironmentPath, 64 * 1024);
            if (enforceLinuxLayout && !LinuxFileMetadata.HasIdentity(EnvironmentPath, 0, 1000,
                UnixFileMode.UserRead | UnixFileMode.UserWrite))
                throw new UpdaterOperationException("ConfigurationPermissionsInvalid");
            await ComposeAsync(["config", "--quiet"], TimeSpan.FromSeconds(60), cancellationToken);
        }
        catch (UpdaterOperationException exception)
        {
            var resolvedStatus = exception.Code is "MediaStorageUnavailable" or "MediaStorageMarkerMismatch"
                or "ConfigurationUnavailable" or "ConfigurationPermissionsInvalid"
                ? exception.Code
                : "ConfigurationUnavailable";
            return await ResolveCredentialRequestAsync(request.RequestId, resolvedStatus,
                "Credential update could not be validated.", cancellationToken);
        }
        catch (JsonException)
        {
            return await ResolveCredentialRequestAsync(request.RequestId, "CredentialRequestInvalid",
                "The credential request was rejected.", cancellationToken);
        }

        var initialExpiry = clock.GetUtcNow() + _timeouts.Drain;
        await WriteMaintenanceRequestAsync(request.RequestId, initialExpiry, cancellationToken, "CredentialChange");
        await WriteStatusAsync(request.RequestId, "Draining", "Waiting for active application work to finish.", null, cancellationToken);
        if (!await WaitForIdleAsync(request.RequestId, null, _timeouts.Drain, cancellationToken))
        {
            DeleteRegularFile(MaintenancePath);
            return await ResolveCredentialRequestAsync(request.RequestId, "DeferredBusy",
                "Application work did not become idle; no credentials were changed.", cancellationToken);
        }

        var previousEnvironment = await File.ReadAllBytesAsync(EnvironmentPath, cancellationToken);
        var changedKeys = request.Changes!.Keys.Concat(request.Clear!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var expiry = clock.GetUtcNow() + _timeouts.RecoveryLifetime;
        var transaction = new CredentialTransaction(1, "Credentials", request.RequestId, changedKeys, expiry, false);
        await AtomicJsonAsync(TransactionPath, transaction, UnixFileMode.UserRead | UnixFileMode.UserWrite, cancellationToken);
        try
        {
            await WriteMaintenanceRequestAsync(request.RequestId, expiry, cancellationToken, "CredentialChange");
            await ReplaceIntegrationValuesAsync(request, cancellationToken);
            await ComposeAsync(["config", "--quiet"], TimeSpan.FromSeconds(60), cancellationToken);
            DeleteRegularFile(AcknowledgmentPath);
            await ComposeAsync(["up", "-d", "--force-recreate", "--pull", "never"], TimeSpan.FromSeconds(120), cancellationToken);
            if (!await WaitForHealthyAsync(_timeouts.Readiness, cancellationToken))
                throw new UpdaterOperationException("ReadinessFailed");
            var startedAt = await ReadContainerStartedAtAsync(cancellationToken);
            if (!await WaitForIdleAsync(request.RequestId, startedAt, _timeouts.RestartAck, cancellationToken))
                throw new UpdaterOperationException("ReadinessFailed");

            await WriteCredentialAcknowledgmentAsync(request.RequestId, "CredentialsApplied", resolved: true, cancellationToken);
            DeleteRegularFile(TransactionPath);
            DeleteRegularFile(MaintenancePath);
            await WriteStatusAsync(request.RequestId, "CredentialsApplied",
                "Integration credentials were updated and the application restarted.", null, cancellationToken);
            return new UpdaterResult(1, request.RequestId, "CredentialsApplied",
                "Integration credentials were updated and the application restarted.");
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            if (await RestoreIntegrationValuesAsync(previousEnvironment, request.RequestId))
            {
                await WriteCredentialAcknowledgmentAsync(request.RequestId, "CredentialsRolledBack", resolved: true, CancellationToken.None);
                DeleteRegularFile(TransactionPath);
                DeleteRegularFile(MaintenancePath);
                await WriteStatusAsync(request.RequestId, "CredentialsRolledBack",
                    "Credential changes failed after restart; the previous configuration was restored.", null, CancellationToken.None);
                return new UpdaterResult(1, request.RequestId, "CredentialsRolledBack",
                    "Credential changes failed after restart; the previous configuration was restored.");
            }

            await WriteCredentialAcknowledgmentAsync(request.RequestId, "CredentialRecoveryRequired", resolved: false, CancellationToken.None);
            await WriteStatusAsync(request.RequestId, "CredentialRecoveryRequired",
                "Credential recovery is required; maintenance remains closed.", null, CancellationToken.None);
            return new UpdaterResult(1, request.RequestId, "CredentialRecoveryRequired",
                "Credential recovery is required; maintenance remains closed.");
        }
    }

    public async Task<UpdaterResult?> RecoverAsync(CancellationToken cancellationToken, bool acquireProcessLock = true)
    {
        EnsureDeploymentLayout();
        using var updateLock = acquireProcessLock ? UpdateProcessLock.Acquire(root, enforceLinuxLayout) : null;
        var credentialTransaction = await ReadCredentialTransactionAsync(cancellationToken);
        if (credentialTransaction is not null)
            return await RecoverCredentialTransactionAsync(credentialTransaction, cancellationToken);
        var transaction = await ReadTransactionAsync(cancellationToken);
        if (transaction is null) return null;
        if (transaction.RecoveryExpiresAtUtc <= clock.GetUtcNow())
        {
            await WriteStatusAsync(transaction.RequestId, "UpdateRecoveryRequired", "An interrupted update exceeded its recovery window; maintenance remains closed.", null, cancellationToken);
            throw new UpdaterOperationException("RecoveryRequired");
        }

        ValidateStorageMarkers();
        await WriteMaintenanceRequestAsync(transaction.RequestId, transaction.RecoveryExpiresAtUtc, cancellationToken);
        var runningId = await DockerAsync(["inspect", "--format", "{{.Image}}", "nuvio-downloader"], cancellationToken);
        var runningDigest = await ReadImageDigestAsync(runningId.Trim(), cancellationToken);
        var isNewImageRunning = string.Equals("latest@" + runningDigest, transaction.NewTag, StringComparison.Ordinal);
        if (isNewImageRunning && await WaitForHealthyAsync(_timeouts.Readiness, cancellationToken))
        {
            var startedAt = await ReadContainerStartedAtAsync(cancellationToken);
            if (await WaitForIdleAsync(transaction.RequestId, startedAt, _timeouts.RestartAck, cancellationToken))
            {
                DeleteRegularFile(TransactionPath);
                DeleteRegularFile(MaintenancePath);
                await WriteStatusAsync(transaction.RequestId, "Updated", "The interrupted update passed readiness checks.", runningDigest, cancellationToken);
                return new UpdaterResult(1, transaction.RequestId, "Updated", "The interrupted update passed readiness checks.");
            }
        }

        if (!await RollbackAsync(transaction.PreviousTag, transaction.RequestId, cancellationToken))
        {
            await WriteStatusAsync(transaction.RequestId, "RollbackFailed", "Interrupted update recovery failed; maintenance remains closed.", null, CancellationToken.None);
            throw new UpdaterOperationException("RollbackFailed");
        }
        DeleteRegularFile(TransactionPath);
        DeleteRegularFile(MaintenancePath);
        await WriteStatusAsync(transaction.RequestId, "RolledBack", "An interrupted update was rolled back safely.", null, cancellationToken);
        return new UpdaterResult(1, transaction.RequestId, "RolledBack", "The interrupted update was rolled back.");
    }

    private async Task<bool> RollbackAsync(string previousTag, string requestId, CancellationToken cancellationToken)
    {
        try
        {
            ValidateImageTag(previousTag);
            await ReplaceImageTagAsync(previousTag, cancellationToken);
            await ComposeAsync(["config", "--quiet"], TimeSpan.FromSeconds(60), cancellationToken);
            await ComposeAsync(["up", "-d", "--force-recreate", "--pull", "never"], TimeSpan.FromSeconds(120), cancellationToken);
            if (!await WaitForHealthyAsync(_timeouts.Readiness, cancellationToken)) return false;
            var startedAt = await ReadContainerStartedAtAsync(cancellationToken);
            return await WaitForIdleAsync(requestId, startedAt, _timeouts.RestartAck, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool> WaitForHealthyAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = clock.GetUtcNow() + timeout;
        while (clock.GetUtcNow() < deadline)
        {
            try
            {
                if (string.Equals((await DockerAsync(["inspect", "--format", "{{.State.Health.Status}}", "nuvio-downloader"], cancellationToken)).Trim(), "healthy", StringComparison.Ordinal)) return true;
            }
            catch (UpdaterOperationException) { }
            await Task.Delay(_timeouts.PollInterval, cancellationToken);
        }
        return false;
    }

    private async Task<bool> WaitForIdleAsync(string requestId, DateTimeOffset? notBefore, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = clock.GetUtcNow() + timeout;
        while (clock.GetUtcNow() < deadline)
        {
            var acknowledgment = await ReadBoundedJsonAsync<MaintenanceAcknowledgment>(AcknowledgmentPath, cancellationToken);
            if (acknowledgment?.SchemaVersion == 1 && acknowledgment.RequestId == requestId)
            {
                if (acknowledgment.State == "Idle" && acknowledgment.ActiveOperations == 0
                    && acknowledgment.UpdatedAt is { } updatedAt && updatedAt.Offset == TimeSpan.Zero
                    && (notBefore is null || updatedAt >= notBefore)) return true;
                if (acknowledgment.State is "Rejected" or "Unavailable" or "Released") return false;
            }
            await Task.Delay(_timeouts.PollInterval, cancellationToken);
        }
        return false;
    }

    private async Task<DateTimeOffset> ReadContainerStartedAtAsync(CancellationToken cancellationToken)
    {
        var value = (await DockerAsync(["inspect", "--format", "{{.State.StartedAt}}", "nuvio-downloader"], cancellationToken)).Trim();
        return DateTimeOffset.TryParse(value, out var startedAt) && startedAt.Offset == TimeSpan.Zero
            ? startedAt
            : throw new UpdaterOperationException("DockerOperationFailed");
    }

    private async Task<string> ReadImageDigestAsync(string imageId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(imageId) || imageId.Length > 128 || imageId.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is ':' or '_' or '-' or '.')))
            throw new UpdaterOperationException("ImageReferenceInvalid");
        var output = await DockerAsync(["image", "inspect", imageId, "--format", "{{range .RepoDigests}}{{println .}}{{end}}"], cancellationToken);
        var prefix = Image + "@sha256:";
        foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith(prefix, StringComparison.Ordinal) && line.Length == prefix.Length + 64
                && line.AsSpan(prefix.Length).IndexOfAnyExcept("0123456789abcdef") < 0)
                return "sha256:" + line[prefix.Length..];
        }
        throw new UpdaterOperationException("RollbackReferenceUnavailable");
    }

    private async Task<string> ReadAvailableDigestAsync(CancellationToken cancellationToken)
    {
        var status = await ReadBoundedJsonAsync<AvailableStatus>(StatusPath, cancellationToken);
        if (status?.SchemaVersion != 1 || status.Status != "UpdateAvailable" || !IsDigest(status.AvailableDigest)
            || status.UpdatedAt is not { } updatedAt
            || clock.GetUtcNow() - updatedAt > TimeSpan.FromMinutes(20)
            || updatedAt > clock.GetUtcNow().AddMinutes(2))
            throw new UpdaterOperationException("TargetDigestNotAvailable");
        return status.AvailableDigest!;
    }

    private async Task<string> ReadLatestPlatformDigestAsync(string runningImageId, CancellationToken cancellationToken)
    {
        var tokenPath = Path.Combine(ControlDirectory, "ghcr-read-token");
        EnsureRegularFile(tokenPath, 4096);
        if (enforceLinuxLayout
            && !LinuxFileMetadata.HasIdentity(tokenPath, 0, 0, UnixFileMode.UserRead | UnixFileMode.UserWrite))
            throw new UpdaterOperationException("RegistryCredentialInvalid");
        var token = await File.ReadAllTextAsync(tokenPath, cancellationToken);
        if (string.IsNullOrWhiteSpace(token) || token.Any(character => character is '\r' or '\n' or '\0'))
            throw new UpdaterOperationException("RegistryCredentialInvalid");
        var login = await runner.RunAsync("docker", ["login", "ghcr.io", "--username", "dani-rodr", "--password-stdin"],
            token, TimeSpan.FromSeconds(30), cancellationToken);
        if (login.ExitCode != 0) throw new UpdaterOperationException("RegistryAuthenticationFailed");
        var platform = (await DockerAsync(["image", "inspect", runningImageId, "--format", "{{.Os}}/{{.Architecture}}"], cancellationToken)).Trim();
        var parts = platform.Split('/', StringSplitOptions.TrimEntries);
        if (parts.Length != 2) throw new UpdaterOperationException("ImageDigestUnavailable");
        var manifest = await DockerAsync(["manifest", "inspect", "--verbose", Image + ":latest"], cancellationToken,
            TimeSpan.FromSeconds(25));
        return RegistryProbe.ParseManifestDigest(manifest, parts[0], parts[1]);
    }

    private async Task PullTargetImageAsync(string digest, CancellationToken cancellationToken)
    {
        var pull = await runner.RunAsync("docker", ["pull", Image + "@" + digest], null,
            TimeSpan.FromSeconds(180), cancellationToken);
        if (pull.ExitCode != 0) throw new UpdaterOperationException("DockerOperationFailed");
        _ = await DockerAsync(["image", "inspect", Image + "@" + digest, "--format", "{{.Id}}"], cancellationToken);
    }

    private void ValidateStorageMarkers()
    {
        var moviesRoot = Path.Combine(mediaRoot, "movies");
        var stagingRoot = Path.Combine(mediaRoot, ".nuvio-staging");
        if (!Directory.Exists(moviesRoot) || !Directory.Exists(stagingRoot) || !IsMount(mediaRoot))
            throw new UpdaterOperationException("MediaStorageUnavailable");
        var values = ReadEnvironment();
        if (!values.TryGetValue("MEDIA_STORAGE_ID", out var expected) || string.IsNullOrWhiteSpace(expected))
            throw new UpdaterOperationException("ConfigurationUnavailable");
        foreach (var marker in new[] { Path.Combine(moviesRoot, ".nuvio-storage-id"), Path.Combine(stagingRoot, ".nuvio-storage-id") })
        {
            var info = new FileInfo(marker);
            if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0
                || !string.Equals(File.ReadAllText(marker).Trim(), expected, StringComparison.Ordinal))
                throw new UpdaterOperationException("MediaStorageMarkerMismatch");
        }
    }

    private bool IsMount(string path)
    {
        try
        {
            return File.ReadLines(mountInfoPath).Any(line =>
            {
                var parts = line.Split(' ');
                return parts.Length > 4 && string.Equals(parts[4].Replace("\\040", " ", StringComparison.Ordinal), path, StringComparison.Ordinal);
            });
        }
        catch (IOException) { return false; }
    }

    private Dictionary<string, string> ReadEnvironment()
    {
        EnsureRegularFile(EnvironmentPath, 64 * 1024);
        if (enforceLinuxLayout && !LinuxFileMetadata.HasIdentity(EnvironmentPath, 0, 1000, UnixFileMode.UserRead | UnixFileMode.UserWrite))
            throw new UpdaterOperationException("ConfigurationPermissionsInvalid");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(EnvironmentPath))
        {
            var separator = line.IndexOf('=');
            if (separator <= 0) continue;
            var name = line[..separator];
            var value = line[(separator + 1)..];
            if (value.Length >= 2 && value[0] == value[^1] && value[0] is '\'' or '"') value = value[1..^1];
            else if (value.Contains(" #", StringComparison.Ordinal)) value = value.Split(" #", 2, StringSplitOptions.None)[0];
            values[name] = value;
        }
        return values;
    }

    private async Task ReplaceImageTagAsync(string tag, CancellationToken cancellationToken)
    {
        ValidateImageTag(tag);
        EnsureRegularFile(EnvironmentPath, 64 * 1024);
        if (enforceLinuxLayout && !LinuxFileMetadata.HasIdentity(EnvironmentPath, 0, 1000, UnixFileMode.UserRead | UnixFileMode.UserWrite))
            throw new UpdaterOperationException("ConfigurationPermissionsInvalid");
        var lines = await File.ReadAllLinesAsync(EnvironmentPath, cancellationToken);
        var result = new List<string>(lines.Length + 1);
        var replaced = false;
        foreach (var line in lines)
        {
            if (line.StartsWith("IMAGE_TAG=", StringComparison.Ordinal))
            {
                if (!replaced) result.Add("IMAGE_TAG=" + tag);
                replaced = true;
            }
            else result.Add(line);
        }
        if (!replaced) result.Add("IMAGE_TAG=" + tag);
        await AtomicWriteAsync(EnvironmentPath, System.Text.Encoding.UTF8.GetBytes(string.Join('\n', result) + "\n"),
            UnixFileMode.UserRead | UnixFileMode.UserWrite, cancellationToken, owner: 0, group: 1000);
    }

    private async Task DockerAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var result = await runner.RunAsync("docker", arguments, null, timeout, cancellationToken);
        if (result.ExitCode != 0) throw new UpdaterOperationException("DockerOperationFailed");
    }

    private async Task<string> DockerAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        var result = await runner.RunAsync("docker", arguments, null, timeout ?? TimeSpan.FromSeconds(60), cancellationToken);
        if (result.ExitCode != 0) throw new UpdaterOperationException("DockerOperationFailed");
        return result.StandardOutput;
    }

    private async Task ComposeAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!File.Exists(ComposePath) || new FileInfo(ComposePath).LinkTarget is not null)
            throw new UpdaterOperationException("ComposeUnavailable");
        if (enforceLinuxLayout && !LinuxFileMetadata.HasIdentity(ComposePath, 0, 0,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead))
            throw new UpdaterOperationException("ComposeUnavailable");
        var prefix = new[] { "compose", "--project-directory", root, "-f", ComposePath, "--env-file", EnvironmentPath };
        var result = await runner.RunAsync("docker", prefix.Concat(arguments).ToArray(), null, timeout, cancellationToken);
        if (result.ExitCode != 0) throw new UpdaterOperationException("ComposeOperationFailed");
    }

    private async Task WriteMaintenanceRequestAsync(string requestId, DateTimeOffset expiresAt, CancellationToken cancellationToken, string operation = "Update")
    {
        await AtomicJsonAsync(MaintenancePath, new { schemaVersion = 1, requestId, operation, expiresAt, cancelQueuedWork = operation is "Update" or "Restart" },
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, cancellationToken, group: 1000);
    }

    private async Task WriteTransactionAsync(UpdateTransaction transaction, CancellationToken cancellationToken) =>
        await AtomicJsonAsync(TransactionPath, transaction, UnixFileMode.UserRead | UnixFileMode.UserWrite, cancellationToken);

    private async Task WriteStatusAsync(string requestId, string status, string message, string? digest, CancellationToken cancellationToken)
    {
        var previous = await ReadBoundedJsonAsync<StatusMetadata>(StatusPath, cancellationToken);
        var payload = new
        {
            schemaVersion = 1,
            helperAvailable = status is not ("RollbackFailed" or "UpdateRecoveryRequired" or "CredentialRecoveryRequired"),
            restartAvailable = true,
            credentialEditorAvailable = OperatingSystem.IsLinux() && File.Exists("/usr/local/libexec/nuvio-downloader-updater"),
            status,
            message,
            requestId,
            availableDigest = IsDigest(digest) ? digest : null,
            runningVersion = status == "Updated" ? previous?.LatestVersion : previous?.RunningVersion,
            latestVersion = previous?.LatestVersion,
            lastCheckAt = previous?.LastCheckAt,
            updatedAt = clock.GetUtcNow()
        };
        await AtomicJsonAsync(StatusPath, payload, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead,
            cancellationToken, group: 1000);
    }

    private sealed record StatusMetadata(string? RunningVersion, string? LatestVersion, DateTimeOffset? LastCheckAt);

    private async Task<UpdateTransaction?> ReadTransactionAsync(CancellationToken cancellationToken)
    {
        var transaction = await ReadBoundedJsonAsync<UpdateTransaction>(TransactionPath, cancellationToken);
        if (transaction is null) return null;
        if (transaction.SchemaVersion != 1 || !Guid.TryParseExact(transaction.RequestId, "N", out _)
            || !IsImageTag(transaction.PreviousTag) || !IsImageTag(transaction.NewTag)
            || transaction.RecoveryExpiresAtUtc.Offset != TimeSpan.Zero)
            throw new UpdaterOperationException("RecoveryRequired");
        return transaction;
    }

    private async Task<UpdaterResult> ResolveCredentialRequestAsync(string requestId, string status, string message, CancellationToken cancellationToken)
    {
        await WriteCredentialAcknowledgmentAsync(requestId, status, resolved: true, cancellationToken);
        await WriteStatusAsync(requestId, status, message, null, cancellationToken);
        return new UpdaterResult(1, requestId, status, message);
    }

    private async Task WriteCredentialAcknowledgmentAsync(string requestId, string status, bool resolved, CancellationToken cancellationToken)
    {
        await AtomicJsonAsync(CredentialAcknowledgmentPath,
            new { schemaVersion = 1, requestId, status, resolved, updatedAt = clock.GetUtcNow() },
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, cancellationToken, group: 1000);
    }

    private async Task ReplaceIntegrationValuesAsync(CredentialChangeRequest request, CancellationToken cancellationToken)
    {
        var changes = request.Changes!;
        var clear = request.Clear!.ToHashSet(StringComparer.Ordinal);
        var output = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in await File.ReadAllLinesAsync(EnvironmentPath, cancellationToken))
        {
            var separator = line.IndexOf('=');
            var key = separator > 0 ? line[..separator] : string.Empty;
            if (!changes.ContainsKey(key) && !clear.Contains(key)) { output.Add(line); continue; }
            if (!seen.Add(key)) continue;
            if (changes.TryGetValue(key, out var value)) output.Add(key + "=" + QuoteEnvironmentValue(value));
        }
        foreach (var (key, value) in changes)
            if (seen.Add(key)) output.Add(key + "=" + QuoteEnvironmentValue(value));
        await AtomicWriteAsync(EnvironmentPath, System.Text.Encoding.UTF8.GetBytes(string.Join('\n', output) + "\n"),
            UnixFileMode.UserRead | UnixFileMode.UserWrite, cancellationToken, owner: 0, group: 1000);
    }

    private async Task<bool> RestoreIntegrationValuesAsync(byte[] previousEnvironment, string requestId)
    {
        try
        {
            await AtomicWriteAsync(EnvironmentPath, previousEnvironment, UnixFileMode.UserRead | UnixFileMode.UserWrite,
                CancellationToken.None, owner: 0, group: 1000);
            await ComposeAsync(["config", "--quiet"], TimeSpan.FromSeconds(60), CancellationToken.None);
            DeleteRegularFile(AcknowledgmentPath);
            await ComposeAsync(["up", "-d", "--force-recreate", "--pull", "never"], TimeSpan.FromSeconds(120), CancellationToken.None);
            if (!await WaitForHealthyAsync(_timeouts.Readiness, CancellationToken.None)) return false;
            var startedAt = await ReadContainerStartedAtAsync(CancellationToken.None);
            return await WaitForIdleAsync(requestId, startedAt, _timeouts.RestartAck, CancellationToken.None);
        }
        catch { return false; }
    }

    private async Task<CredentialTransaction?> ReadCredentialTransactionAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(TransactionPath)) return null;
        var transaction = await ReadBoundedJsonAsync<CredentialTransaction>(TransactionPath, cancellationToken);
        if (transaction?.Operation != "Credentials") return null;
        if (transaction.SchemaVersion != 1 || !Guid.TryParseExact(transaction.RequestId, "N", out _)
            || transaction.RecoveryExpiresAtUtc.Offset != TimeSpan.Zero || transaction.ChangedKeys.Length == 0
            || transaction.ChangedKeys.Any(key => !CredentialRequestReader.IsAllowedKey(key)))
            throw new UpdaterOperationException("RecoveryRequired");
        return transaction;
    }

    private async Task<UpdaterResult> RecoverCredentialTransactionAsync(CredentialTransaction transaction, CancellationToken cancellationToken)
    {
        if (transaction.RecoveryExpiresAtUtc <= clock.GetUtcNow())
        {
            await WriteCredentialAcknowledgmentAsync(transaction.RequestId, "CredentialRecoveryRequired", false, cancellationToken);
            await WriteStatusAsync(transaction.RequestId, "CredentialRecoveryRequired", "Credential recovery is required; maintenance remains closed.", null, cancellationToken);
            throw new UpdaterOperationException("RecoveryRequired");
        }
        await WriteMaintenanceRequestAsync(transaction.RequestId, transaction.RecoveryExpiresAtUtc, cancellationToken, "CredentialChange");
        var ack = await ReadBoundedJsonAsync<CredentialAcknowledgment>(CredentialAcknowledgmentPath, cancellationToken);
        if (ack is { Resolved: true } && ack.RequestId == transaction.RequestId)
        {
            DeleteRegularFile(TransactionPath);
            DeleteRegularFile(MaintenancePath);
            return new UpdaterResult(1, transaction.RequestId, ack.Status, "Credential operation recovery completed.");
        }
        await WriteCredentialAcknowledgmentAsync(transaction.RequestId, "CredentialRecoveryRequired", false, cancellationToken);
        await WriteStatusAsync(transaction.RequestId, "CredentialRecoveryRequired", "Credential recovery is required; maintenance remains closed.", null, cancellationToken);
        return new UpdaterResult(1, transaction.RequestId, "CredentialRecoveryRequired", "Credential recovery is required; maintenance remains closed.");
    }

    private static string QuoteEnvironmentValue(string value) => "'" + value.Replace("'", "\\'", StringComparison.Ordinal) + "'";

    private async Task<T?> ReadBoundedJsonAsync<T>(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) return default;
        EnsureRegularFile(path, MaximumControlFileBytes);
        if (enforceLinuxLayout)
        {
            var statusFile = string.Equals(path, StatusPath, StringComparison.Ordinal);
            var credentialAck = string.Equals(path, CredentialAcknowledgmentPath, StringComparison.Ordinal);
            var acknowledgment = string.Equals(path, AcknowledgmentPath, StringComparison.Ordinal);
            var expectedOwner = acknowledgment ? 1000U : 0U;
            var expectedGroup = statusFile || acknowledgment || credentialAck ? 1000U : 0U;
            var expectedMode = statusFile || credentialAck
                ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead
                : acknowledgment
                    ? UnixFileMode.UserRead | UnixFileMode.UserWrite
                    : UnixFileMode.UserRead | UnixFileMode.UserWrite;
            if (!LinuxFileMetadata.HasIdentity(path, expectedOwner, expectedGroup, expectedMode))
                throw new UpdaterOperationException("ControlStorageUnavailable");
        }
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
            return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken);
        }
        catch (JsonException) { throw new UpdaterOperationException("ControlStorageUnavailable"); }
        catch (IOException) { throw new UpdaterOperationException("ControlStorageUnavailable"); }
    }

    private static void EnsureRegularFile(string path, int maxBytes)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0
            || info.Length is <= 0 || info.Length > maxBytes)
            throw new UpdaterOperationException("ControlStorageUnavailable");
    }

    private async Task AtomicJsonAsync(string path, object payload, UnixFileMode mode, CancellationToken cancellationToken,
        uint owner = 0, uint group = 0)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        if (bytes.Length > MaximumControlFileBytes) throw new UpdaterOperationException("ControlStorageUnavailable");
        await AtomicWriteAsync(path, bytes, mode, cancellationToken, owner, group);
    }

    private async Task AtomicWriteAsync(string path, byte[] bytes, UnixFileMode mode, CancellationToken cancellationToken,
        uint owner = 0, uint group = 0)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, "." + Path.GetFileName(path) + "-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (OperatingSystem.IsLinux()) options.UnixCreateMode = mode;
            await using (var stream = new FileStream(temporary, options))
            {
                await stream.WriteAsync(bytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            if (OperatingSystem.IsLinux()) File.SetUnixFileMode(temporary, mode);
            if (OperatingSystem.IsLinux() && enforceLinuxLayout && !LinuxFileMetadata.SetOwnerGroup(temporary, owner, group))
                throw new UpdaterOperationException("ControlStorageUnavailable");
            File.Move(temporary, path, overwrite: true);
            if (OperatingSystem.IsLinux()) NativeFileLock.SyncDirectory(directory);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void DeleteRegularFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return;
        if (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new UpdaterOperationException("ControlStorageUnavailable");
        File.Delete(path);
    }

    private void EnsureDeploymentLayout()
    {
        if (!Directory.Exists(root) || !Directory.Exists(Path.Combine(root, "control", "maintenance"))
            || !Directory.Exists(Path.Combine(root, "control", "ack")) || new DirectoryInfo(root).LinkTarget is not null)
            throw new UpdaterOperationException("ControlStorageUnavailable");
        if (enforceLinuxLayout && !OperatingSystem.IsLinux()) throw new UpdaterOperationException("ControlStorageUnavailable");
        if (!enforceLinuxLayout) return;
        RequireDirectory(ControlDirectory, 0, 0,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        RequireDirectory(Path.Combine(ControlDirectory, "inbox"), 0, 1000,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.StickyBit);
        RequireDirectory(Path.Combine(ControlDirectory, "status"), 0, 1000,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        RequireDirectory(Path.Combine(ControlDirectory, "maintenance"), 0, 1000,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        RequireDirectory(Path.Combine(ControlDirectory, "ack"), 0, 1000,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.StickyBit);
        RequireDirectory(Path.Combine(ControlDirectory, "docker-config"), 0, 0,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void RequireDirectory(string path, uint owner, uint group, UnixFileMode mode)
    {
        var info = new DirectoryInfo(path);
        if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0
            || !LinuxFileMetadata.HasIdentity(path, owner, group, mode))
            throw new UpdaterOperationException("ControlStorageUnavailable");
    }

    private static bool IsDigest(string? digest) => digest is { Length: 71 }
        && digest.StartsWith("sha256:", StringComparison.Ordinal)
        && digest.AsSpan(7).IndexOfAnyExcept("0123456789abcdef") < 0;

    private static bool IsImageTag(string? value) => value is { Length: 78 }
        && value.StartsWith("latest@sha256:", StringComparison.Ordinal)
        && value.AsSpan(14).IndexOfAnyExcept("0123456789abcdef") < 0;

    private static void ValidateImageTag(string value)
    {
        if (!IsImageTag(value)) throw new UpdaterOperationException("ImageReferenceInvalid");
    }

    private sealed record AvailableStatus(int SchemaVersion, string Status, string? AvailableDigest, DateTimeOffset? UpdatedAt);
    private sealed record MaintenanceAcknowledgment(int SchemaVersion, string RequestId, string State, int ActiveOperations, DateTimeOffset? UpdatedAt);
    private sealed record UpdateTransaction(int SchemaVersion, string RequestId, string PreviousTag, string NewTag, DateTimeOffset RecoveryExpiresAtUtc);
    private sealed record CredentialTransaction(int SchemaVersion, string Operation, string RequestId, string[] ChangedKeys, DateTimeOffset RecoveryExpiresAtUtc, bool RecoveryRequired);
    private sealed record CredentialAcknowledgment(int SchemaVersion, string RequestId, string Status, bool Resolved, DateTimeOffset UpdatedAt);
}

internal sealed record UpdaterTimeouts(TimeSpan Drain, TimeSpan RecoveryLifetime, TimeSpan Readiness,
    TimeSpan RestartAck, TimeSpan PollInterval)
{
    public static UpdaterTimeouts Production { get; } = new(
        TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(3),
        TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(3));
}
