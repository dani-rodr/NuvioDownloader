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
        var latestDigest = await PullAndReadLatestDigestAsync(cancellationToken);
        if (!string.Equals(latestDigest, request.TargetDigest, StringComparison.Ordinal))
        {
            await WriteStatusAsync(request.RequestId, "UpdateAvailable", "A newer verified image is available; check again before applying.", latestDigest, cancellationToken);
            throw new UpdaterOperationException("TargetDigestNotAvailable");
        }

        var previousImageId = await DockerAsync(["inspect", "--format", "{{.Image}}", "nuvio-downloader"], cancellationToken);
        var previousDigest = await ReadImageDigestAsync(previousImageId.Trim(), cancellationToken);
        var previousTag = "latest@" + previousDigest;
        var newTag = "latest@" + request.TargetDigest;
        ValidateImageTag(previousTag);
        ValidateImageTag(newTag);
        ValidateStorageMarkers();
        await ComposeAsync(["config", "--quiet"], TimeSpan.FromSeconds(60), cancellationToken);

        var transactionWritten = false;
        DateTimeOffset expiry;
        try
        {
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
            await ReplaceImageTagAsync(newTag, cancellationToken);
            await ComposeAsync(["config", "--quiet"], TimeSpan.FromSeconds(60), cancellationToken);
            await ComposeAsync(["up", "-d", "--force-recreate", "--pull", "never"], TimeSpan.FromSeconds(120), cancellationToken);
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

    public async Task<UpdaterResult?> RecoverAsync(CancellationToken cancellationToken, bool acquireProcessLock = true)
    {
        EnsureDeploymentLayout();
        using var updateLock = acquireProcessLock ? UpdateProcessLock.Acquire(root, enforceLinuxLayout) : null;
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

    private async Task<string> PullAndReadLatestDigestAsync(CancellationToken cancellationToken)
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
        var pull = await runner.RunAsync("docker", ["pull", Image + ":latest"], null, TimeSpan.FromSeconds(180), cancellationToken);
        if (pull.ExitCode != 0) throw new UpdaterOperationException("DockerOperationFailed");
        var output = await DockerAsync(["image", "inspect", Image + ":latest", "--format", "{{range .RepoDigests}}{{println .}}{{end}}"], cancellationToken);
        var prefix = Image + "@sha256:";
        foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith(prefix, StringComparison.Ordinal) && line.Length == prefix.Length + 64
                && line.AsSpan(prefix.Length).IndexOfAnyExcept("0123456789abcdef") < 0)
                return "sha256:" + line[prefix.Length..];
        }
        throw new UpdaterOperationException("ImageDigestUnavailable");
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
        if (enforceLinuxLayout && !LinuxFileMetadata.HasIdentity(EnvironmentPath, 0, 0, UnixFileMode.UserRead | UnixFileMode.UserWrite))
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
        if (enforceLinuxLayout && !LinuxFileMetadata.HasIdentity(EnvironmentPath, 0, 0, UnixFileMode.UserRead | UnixFileMode.UserWrite))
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
        await AtomicWriteAsync(EnvironmentPath, System.Text.Encoding.UTF8.GetBytes(string.Join('\n', result) + "\n"), UnixFileMode.UserRead | UnixFileMode.UserWrite, cancellationToken);
    }

    private async Task DockerAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var result = await runner.RunAsync("docker", arguments, null, timeout, cancellationToken);
        if (result.ExitCode != 0) throw new UpdaterOperationException("DockerOperationFailed");
    }

    private async Task<string> DockerAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var result = await runner.RunAsync("docker", arguments, null, TimeSpan.FromSeconds(60), cancellationToken);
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

    private async Task WriteMaintenanceRequestAsync(string requestId, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        await AtomicJsonAsync(MaintenancePath, new { schemaVersion = 1, requestId, operation = "Update", expiresAt },
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, cancellationToken, group: 1000);
    }

    private async Task WriteTransactionAsync(UpdateTransaction transaction, CancellationToken cancellationToken) =>
        await AtomicJsonAsync(TransactionPath, transaction, UnixFileMode.UserRead | UnixFileMode.UserWrite, cancellationToken);

    private async Task WriteStatusAsync(string requestId, string status, string message, string? digest, CancellationToken cancellationToken)
    {
        var payload = new
        {
            schemaVersion = 1,
            helperAvailable = status is not ("RollbackFailed" or "UpdateRecoveryRequired"),
            credentialEditorAvailable = false,
            status,
            message,
            requestId,
            availableDigest = IsDigest(digest) ? digest : null,
            updatedAt = clock.GetUtcNow()
        };
        await AtomicJsonAsync(StatusPath, payload, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead,
            cancellationToken, group: 1000);
    }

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

    private async Task<T?> ReadBoundedJsonAsync<T>(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) return default;
        EnsureRegularFile(path, MaximumControlFileBytes);
        if (enforceLinuxLayout)
        {
            var statusFile = string.Equals(path, StatusPath, StringComparison.Ordinal);
            var acknowledgment = string.Equals(path, AcknowledgmentPath, StringComparison.Ordinal);
            var expectedOwner = acknowledgment ? 1000U : 0U;
            var expectedGroup = statusFile || acknowledgment ? 1000U : 0U;
            var expectedMode = statusFile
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
}

internal sealed record UpdaterTimeouts(TimeSpan Drain, TimeSpan RecoveryLifetime, TimeSpan Readiness,
    TimeSpan RestartAck, TimeSpan PollInterval)
{
    public static UpdaterTimeouts Production { get; } = new(
        TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(3),
        TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(3));
}
