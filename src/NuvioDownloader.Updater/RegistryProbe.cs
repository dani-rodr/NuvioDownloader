using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace NuvioDownloader.Updater;

internal interface IProcessRunner
{
    Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string? standardInput, TimeSpan timeout, CancellationToken cancellationToken);
}

internal sealed record ProcessResult(int ExitCode, string StandardOutput);

internal sealed class ProcessRunner : IProcessRunner
{
    private const int MaximumOutputBytes = 64 * 1024;

    public async Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string? standardInput,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = standardInput is not null,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        if (OperatingSystem.IsLinux())
            process.StartInfo.Environment["DOCKER_CONFIG"] = "/opt/nuvio-downloader/control/docker-config";

        try
        {
            if (!process.Start()) throw new UpdaterOperationException("DockerUnavailable");
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new UpdaterOperationException("DockerUnavailable");
        }

        if (standardInput is not null)
        {
            await process.StandardInput.WriteAsync(standardInput.AsMemory(), cancellationToken);
            process.StandardInput.Close();
        }

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            var outputTask = ReadBoundedOutputAsync(process.StandardOutput, timeoutSource.Token);
            var errorTask = ReadBoundedOutputAsync(process.StandardError, timeoutSource.Token);
            await process.WaitForExitAsync(timeoutSource.Token);
            var output = await outputTask;
            _ = await errorTask;
            return new ProcessResult(process.ExitCode, output);
        }
        catch (UpdaterOperationException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (cancellationToken.IsCancellationRequested) throw;
            throw new UpdaterOperationException("DockerOperationFailed");
        }
    }

    private static async Task<string> ReadBoundedOutputAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        var output = new System.Text.StringBuilder();
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0) return output.ToString();
            output.Append(buffer, 0, read);
            if (output.Length > MaximumOutputBytes)
                throw new UpdaterOperationException("DockerOperationFailed");
        }
    }
}

internal sealed class RegistryProbe(string root, IProcessRunner runner, TimeProvider clock, bool enforceLinuxLayout = true)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private const string Image = "ghcr.io/dani-rodr/nuviodownloader";
    private string TokenPath => Path.Combine(root, "control", "ghcr-read-token");
    private string StatusPath => Path.Combine(root, "control", "status", "update-status.json");
    private bool CredentialEditorAvailable => OperatingSystem.IsLinux()
        && File.Exists("/usr/local/libexec/nuvio-downloader-updater");

    public async Task RecordWaitingAsync(DateTimeOffset? lastCheckAt, CancellationToken cancellationToken)
    {
        EnsureSecureLayout();
        await WriteStatusAsync("", "Waiting", "Waiting for the next scheduled check.", "", cancellationToken, lastCheckAt);
    }

    public Task RecordFailureAsync(string requestId, string status, CancellationToken cancellationToken)
    {
        var safeStatuses = new HashSet<string>(StringComparer.Ordinal)
        {
            "RegistryCredentialMissing", "RegistryCredentialInvalid", "RegistryAuthenticationFailed", "DockerUnavailable",
            "DockerOperationFailed", "ComposeUnavailable", "ComposeOperationFailed", "ImageDigestUnavailable",
            "RollbackReferenceUnavailable", "MediaStorageUnavailable", "MediaStorageMarkerMismatch", "RegistryCheckTimedOut"
        };
        if (!safeStatuses.Contains(status)) status = "UnexpectedFailure";
        return WriteStatusAsync(requestId, status, "The updater could not complete this step. Use the displayed status for guidance.",
            "", cancellationToken, clock.GetUtcNow());
    }

    public async Task<UpdaterResult> CheckOnlyAsync(UpdaterRequest request, CancellationToken cancellationToken, bool acquireProcessLock = true)
    {
        if (request.Action is not ("CheckOnly" or "UpdateNow")) throw new UpdaterOperationException("UnsupportedAction");
        EnsureSecureLayout();
        using var updateLock = acquireProcessLock ? UpdateProcessLock.Acquire(root, enforceLinuxLayout) : null;
        var requestCancellation = cancellationToken;
        using var checkTimeout = CancellationTokenSource.CreateLinkedTokenSource(requestCancellation);
        checkTimeout.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            return await CheckOnlyCoreAsync(request, checkTimeout.Token);
        }
        catch (OperationCanceledException) when (!requestCancellation.IsCancellationRequested && checkTimeout.IsCancellationRequested)
        {
            throw new UpdaterOperationException("RegistryCheckTimedOut");
        }
    }

    private async Task<UpdaterResult> CheckOnlyCoreAsync(UpdaterRequest request, CancellationToken cancellationToken)
    {
        var token = await ReadRegistryTokenAsync(cancellationToken);
        var login = await runner.RunAsync("docker", ["login", "ghcr.io", "--username", "dani-rodr", "--password-stdin"],
            token, TimeSpan.FromSeconds(30), cancellationToken);
        if (login.ExitCode != 0) throw new UpdaterOperationException("RegistryAuthenticationFailed");

        var runningId = (await RunCaptureAsync(["inspect", "--format", "{{.Image}}", "nuvio-downloader"], cancellationToken)).Trim();
        var runningDigest = await ReadRunningDigestAsync(runningId, cancellationToken);
        await WriteStatusAsync(request.RequestId, "CheckingRegistry", "Checking the latest image metadata.", "", cancellationToken);
        var platform = (await RunCaptureAsync(["image", "inspect", runningId, "--format", "{{.Os}}/{{.Architecture}}"], cancellationToken)).Trim();
        var platformParts = platform.Split('/', StringSplitOptions.TrimEntries);
        if (platformParts.Length != 2) throw new UpdaterOperationException("ImageDigestUnavailable");
        var manifestOutput = await RunCaptureAsync(["manifest", "inspect", "--verbose", Image + ":latest"], cancellationToken);
        var digest = ParseManifestDigest(manifestOutput, platformParts[0], platformParts[1]);
        var status = string.Equals(runningDigest, digest, StringComparison.Ordinal)
            ? "UpToDate"
            : "UpdateAvailable";
        var runningVersion = await ReadVersionLabelAsync(runningId, cancellationToken);
        var latestVersion = status == "UpToDate" ? runningVersion : null;
        if (status == "UpdateAvailable")
        {
            await EnsureRollbackReferenceAsync(runningId, runningDigest, cancellationToken);
        }
        var message = status == "UpToDate" ? "The installed image is current." : "A newer image is available.";
        await WriteStatusAsync(request.RequestId, status, message, digest, cancellationToken, clock.GetUtcNow(), runningVersion, latestVersion, preserveVersions: false);
        return new UpdaterResult(1, request.RequestId, status, message, digest);
    }

    private async Task<string> RunCaptureAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        var result = await runner.RunAsync("docker", arguments, null, timeout ?? TimeSpan.FromSeconds(60), cancellationToken);
        if (result.ExitCode != 0) throw new UpdaterOperationException("DockerOperationFailed");
        return result.StandardOutput;
    }

    private async Task<string?> ReadVersionLabelAsync(string imageId, CancellationToken cancellationToken)
    {
        try
        {
            var output = await RunCaptureAsync(["image", "inspect", imageId, "--format", "{{json .Config.Labels}}"], cancellationToken);
            using var labels = JsonDocument.Parse(output);
            var revision = labels.RootElement.TryGetProperty("org.opencontainers.image.revision", out var revisionElement)
                ? revisionElement.GetString() : null;
            var version = labels.RootElement.TryGetProperty("org.opencontainers.image.version", out var versionElement)
                ? versionElement.GetString() : null;
            if (revision is null || revision.Length < 7 || revision.Any(character => !Uri.IsHexDigit(character))) return null;
            var shortSha = revision[..7].ToLowerInvariant();
            return version is not null && System.Text.RegularExpressions.Regex.IsMatch(version, "^v[0-9][0-9A-Za-z.+-]*$")
                ? $"{version} · {shortSha}" : shortSha;
        }
        catch (Exception exception) when (exception is UpdaterOperationException or JsonException)
        {
            return null;
        }
    }

    private async Task<string> ReadRunningDigestAsync(string runningId, CancellationToken cancellationToken)
    {
        var digests = await RunCaptureAsync(["image", "inspect", runningId, "--format", "{{range .RepoDigests}}{{println .}}{{end}}"], cancellationToken);
        try { return ParseDigest(digests); }
        catch (UpdaterOperationException exception) when (exception.Code == "ImageDigestUnavailable")
        {
            var configuredReference = (await RunCaptureAsync(["inspect", "--format", "{{.Config.Image}}", "nuvio-downloader"], cancellationToken)).Trim();
            var prefix = Image + ":latest@sha256:";
            if (!configuredReference.StartsWith(prefix, StringComparison.Ordinal)
                || configuredReference.Length != prefix.Length + 64
                || configuredReference.AsSpan(prefix.Length).IndexOfAnyExcept("0123456789abcdef") >= 0)
                throw new UpdaterOperationException("RollbackReferenceUnavailable");
            string configuredId;
            configuredId = (await RunCaptureAsync(["image", "inspect", configuredReference, "--format", "{{.Id}}"], cancellationToken)).Trim();
            if (!string.Equals(configuredId, runningId, StringComparison.Ordinal))
                throw new UpdaterOperationException("RollbackReferenceUnavailable");
            return "sha256:" + configuredReference[prefix.Length..];
        }
    }

    private async Task EnsureRollbackReferenceAsync(string runningId, string runningDigest, CancellationToken cancellationToken)
    {
        var configuredReference = (await RunCaptureAsync(["inspect", "--format", "{{.Config.Image}}", "nuvio-downloader"], cancellationToken)).Trim();
        var expected = Image + ":latest@" + runningDigest;
        var configuredId = (await RunCaptureAsync(["image", "inspect", configuredReference, "--format", "{{.Id}}"], cancellationToken)).Trim();
        if (!string.Equals(configuredReference, expected, StringComparison.Ordinal)
            || !string.Equals(configuredId, runningId, StringComparison.Ordinal))
            throw new UpdaterOperationException("RollbackReferenceUnavailable");
    }

    internal static string ParseManifestDigest(string output, string operatingSystem, string architecture)
    {
        try
        {
            using var document = JsonDocument.Parse(output);
            var manifests = document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray().ToArray()
                : [document.RootElement];
            foreach (var manifest in manifests)
            {
                if (!manifest.TryGetProperty("Descriptor", out var descriptor)
                    || !descriptor.TryGetProperty("platform", out var platform)
                    || !string.Equals(platform.GetProperty("os").GetString(), operatingSystem, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(platform.GetProperty("architecture").GetString(), architecture, StringComparison.OrdinalIgnoreCase)) continue;
                var digest = descriptor.GetProperty("digest").GetString();
                if (digest is { Length: 71 } && digest.StartsWith("sha256:", StringComparison.Ordinal)
                    && digest.AsSpan(7).IndexOfAnyExcept("0123456789abcdef") < 0) return digest;
            }
        }
        catch (JsonException) { }
        catch (InvalidOperationException) { }
        catch (KeyNotFoundException) { }
        throw new UpdaterOperationException("ImageDigestUnavailable");
    }

    private async Task<string> ReadRegistryTokenAsync(CancellationToken cancellationToken)
    {
        var info = new FileInfo(TokenPath);
        if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0
            || info.Length is <= 0 or > 4096)
            throw new UpdaterOperationException("RegistryCredentialMissing");
        if (enforceLinuxLayout
            && !LinuxFileMetadata.HasIdentity(TokenPath, 0, 0, UnixFileMode.UserRead | UnixFileMode.UserWrite))
            throw new UpdaterOperationException("RegistryCredentialInvalid");
        var token = await File.ReadAllTextAsync(TokenPath, cancellationToken);
        if (string.IsNullOrWhiteSpace(token) || token.Any(character => character is '\r' or '\n' or '\0'))
            throw new UpdaterOperationException("RegistryCredentialInvalid");
        return token;
    }

    private void EnsureSecureLayout()
    {
        if (!Directory.Exists(Path.Combine(root, "control", "docker-config"))
            || new DirectoryInfo(root).LinkTarget is not null)
            throw new UpdaterOperationException("ControlStorageUnavailable");
        if (!enforceLinuxLayout) return;
        if (!OperatingSystem.IsLinux()) throw new UpdaterOperationException("ControlStorageUnavailable");

        RequireDirectory(Path.Combine(root, "control"), 0, 0, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        RequireDirectory(Path.Combine(root, "control", "inbox"), 0, 1000, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.StickyBit);
        RequireDirectory(Path.Combine(root, "control", "status"), 0, 1000, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        RequireDirectory(Path.Combine(root, "control", "docker-config"), 0, 0, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void RequireDirectory(string path, uint expectedOwner, uint expectedGroup, UnixFileMode expectedMode)
    {
        if (!OperatingSystem.IsLinux()) throw new UpdaterOperationException("ControlStorageUnavailable");
        var info = new DirectoryInfo(path);
        if (!info.Exists || info.LinkTarget is not null
            || (info.Attributes & FileAttributes.ReparsePoint) != 0
            || !LinuxFileMetadata.HasIdentity(path, expectedOwner, expectedGroup, expectedMode))
            throw new UpdaterOperationException("ControlStorageUnavailable");
    }

    private static string ParseDigest(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var prefix = Image + "@sha256:";
            if (line.StartsWith(prefix, StringComparison.Ordinal)
                && line.Length == prefix.Length + 64
                && line.AsSpan(prefix.Length).IndexOfAnyExcept("0123456789abcdef") < 0)
                return "sha256:" + line[prefix.Length..];
        }
        throw new UpdaterOperationException("ImageDigestUnavailable");
    }

    private async Task WriteStatusAsync(string requestId, string status, string message, string digest,
        CancellationToken cancellationToken, DateTimeOffset? lastCheckAt = null, string? runningVersion = null, string? latestVersion = null,
        bool preserveVersions = true)
    {
        var directory = Path.GetDirectoryName(StatusPath)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".update-status-{Guid.NewGuid():N}.tmp");
        ExistingStatus? previous = null;
        try
        {
            if (File.Exists(StatusPath))
                await using (var existing = File.OpenRead(StatusPath))
                    previous = await JsonSerializer.DeserializeAsync<ExistingStatus>(existing, JsonOptions, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or JsonException) { }
        var payload = new
        {
            schemaVersion = 1,
            helperAvailable = true,
            restartAvailable = true,
            credentialEditorAvailable = CredentialEditorAvailable,
            status,
            message,
            requestId,
            availableDigest = digest,
            runningVersion = preserveVersions ? runningVersion ?? previous?.RunningVersion : runningVersion,
            latestVersion = preserveVersions ? latestVersion ?? previous?.LatestVersion : latestVersion,
            lastCheckAt = lastCheckAt ?? previous?.LastCheckAt,
            updatedAt = clock.GetUtcNow()
        };
        try
        {
            var fileOptions = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (OperatingSystem.IsLinux())
                fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
            await using (var stream = new FileStream(temporary, fileOptions))
            {
                await JsonSerializer.SerializeAsync(stream, payload, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            if (OperatingSystem.IsLinux()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
            if (OperatingSystem.IsLinux() && enforceLinuxLayout && !LinuxFileMetadata.SetOwnerGroup(temporary, 0, 1000))
                throw new UpdaterOperationException("ControlStorageUnavailable");
            File.Move(temporary, StatusPath, overwrite: true);
            if (OperatingSystem.IsLinux()) NativeFileLock.SyncDirectory(directory);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private sealed record ExistingStatus(string? RunningVersion, string? LatestVersion, DateTimeOffset? LastCheckAt);
}

internal static partial class NativeFileLock
{
    internal const int LockExclusive = 2;
    internal const int LockNonBlocking = 4;
    private const int ReadWrite = 2;
    private const int Create = 0x40;
    private const int CloseOnExec = 0x80000;
    private const int NoFollow = 0x20000;
    private const int Directory = 0x10000;
    private const int ReadOnly = 0;
    private const uint PrivateMode = 0x180;

    internal static SafeFileHandle OpenLockFile(string path)
    {
        var descriptor = open(path, ReadWrite | Create | CloseOnExec | NoFollow, PrivateMode);
        if (descriptor < 0) throw new IOException("The updater lock could not be opened safely.");
        return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
    }

    internal static void SyncDirectory(string path)
    {
        var descriptor = open(path, ReadOnly | CloseOnExec | NoFollow | Directory, 0);
        if (descriptor < 0) throw new IOException("Updater control storage could not be synchronized.");
        using var handle = new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
        if (fsync(descriptor) != 0) throw new IOException("Updater control storage could not be synchronized.");
    }

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int open(string path, int flags, uint mode);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int fsync(int fileDescriptor);

    [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
    internal static partial int flock(int fileDescriptor, int operation);
}

internal static class UpdateProcessLock
{
    public static FileStream? Acquire(string root, bool enforceLinuxLayout)
    {
        if (!enforceLinuxLayout) return null;
        if (!OperatingSystem.IsLinux()) throw new UpdaterOperationException("ControlStorageUnavailable");
        var controlDirectory = Path.Combine(root, "control");
        var controlInfo = new DirectoryInfo(controlDirectory);
        if (!controlInfo.Exists || controlInfo.LinkTarget is not null
            || !LinuxFileMetadata.HasIdentity(controlDirectory, 0, 0,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute))
            throw new UpdaterOperationException("ControlStorageUnavailable");
        var path = Path.Combine(root, "control", "update-helper.lock");
        try
        {
            var handle = NativeFileLock.OpenLockFile(path);
            var stream = new FileStream(handle, FileAccess.ReadWrite);
            if (!LinuxFileMetadata.HasIdentity(path, 0, 1000, UnixFileMode.UserRead | UnixFileMode.UserWrite))
            {
                stream.Dispose();
                throw new UpdaterOperationException("ControlStorageUnavailable");
            }
            var fd = checked((int)stream.SafeFileHandle.DangerousGetHandle());
            if (NativeFileLock.flock(fd, NativeFileLock.LockExclusive | NativeFileLock.LockNonBlocking) != 0)
            {
                stream.Dispose();
                throw new UpdaterOperationException("AlreadyRunning");
            }
            return stream;
        }
        catch (UpdaterOperationException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DllNotFoundException)
        {
            throw new UpdaterOperationException("ControlStorageUnavailable");
        }
    }
}

internal sealed class UpdaterOperationException(string code) : Exception(code)
{
    public string Code { get; } = code;
}
