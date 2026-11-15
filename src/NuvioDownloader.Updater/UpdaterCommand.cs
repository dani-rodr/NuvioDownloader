using System.Text.Json;
using System.Text.Json.Serialization;

namespace NuvioDownloader.Updater;

internal static class UpdaterCommand
{
    private const int ProtocolVersion = 1;
    private const string RequestPath = "/opt/nuvio-downloader/control/inbox/update-operation.json";
    private const string RootPath = "/opt/nuvio-downloader";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (args.Length == 1 && args[0] == "--version")
        {
            await output.WriteLineAsync($"nuvio-downloader-updater protocol={ProtocolVersion}");
            return 0;
        }

        if (args.Length == 1 && args[0] == "--create-recovery-backup")
        {
            try
            {
                await output.WriteLineAsync(await RecoveryDatabase.CreateAsync(cancellationToken));
                return 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return 130; }
            catch (Exception exception)
            {
                await error.WriteLineAsync($"Recovery backup failed safely ({ExceptionTypes(exception)}); do not proceed with cutover.");
                return 5;
            }
        }

        if (args.Length == 3 && args[0] == "--verify-recovery-db")
        {
            try
            {
                await RecoveryDatabase.VerifyAsync(args[1], args[2], cancellationToken);
                await output.WriteLineAsync("RecoveryBackupVerified");
                return 0;
            }
            catch (Exception exception)
            {
                await error.WriteLineAsync($"Recovery backup verification failed safely ({ExceptionTypes(exception)}).");
                return 5;
            }
        }

        if (args.Length != 1 || args[0] != "--run")
        {
            await error.WriteLineAsync("Usage: nuvio-downloader-updater --run | --create-recovery-backup | --verify-recovery-db <path> <sha256>");
            return 2;
        }

        try
        {
            using var updateLock = UpdateProcessLock.Acquire("/opt/nuvio-downloader", enforceLinuxLayout: true);
            var applier = new UpdateApplier(RootPath, new ProcessRunner(), TimeProvider.System);
            var recovered = await applier.RecoverAsync(cancellationToken, acquireProcessLock: false);
            if (recovered is not null)
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(recovered, JsonOptions));
                return 0;
            }

            var credentialRequest = await CredentialRequestReader.ReadNextAsync(
                Path.Combine(RootPath, "control", "inbox"), enforceLinuxLayout: true, cancellationToken);
            if (credentialRequest is not null)
            {
                var credentialResult = await applier.ApplyCredentialChangeAsync(credentialRequest, cancellationToken, acquireProcessLock: false);
                await output.WriteLineAsync(JsonSerializer.Serialize(credentialResult, JsonOptions));
                return 0;
            }

            var request = await UpdaterRequestReader.ReadAsync(RequestPath, cancellationToken, enforceLinuxLayout: true);
            var scheduled = request is null;
            UpdaterSettings? settings = null;
            if (scheduled)
            {
                settings = await UpdaterSchedule.ReadSettingsAsync(
                    Path.Combine(RootPath, "state", "nuvio.db"), enforceLinuxLayout: true, cancellationToken);
                var lastCheckAt = await UpdaterSchedule.ReadLastCheckAtAsync(
                    Path.Combine(RootPath, "control", "status", "update-status.json"), cancellationToken);
                if (!UpdaterSchedule.IsDue(lastCheckAt, settings.FrequencyMinutes, TimeProvider.System.GetUtcNow()))
                {
                    var probe = new RegistryProbe(RootPath, new ProcessRunner(), TimeProvider.System);
                    await probe.RecordWaitingAsync(lastCheckAt, cancellationToken);
                    await output.WriteLineAsync("{\"schemaVersion\":1,\"status\":\"Waiting\"}");
                    return 0;
                }

                request = new UpdaterRequest(ProtocolVersion, Guid.NewGuid().ToString("N"), "CheckOnly",
                    TimeProvider.System.GetUtcNow(), null);
            }

            if (request is null)
            {
                await output.WriteLineAsync("{\"schemaVersion\":1,\"status\":\"NoRequest\"}");
                return 0;
            }

            try
            {
                if (request.Action is "CheckOnly" or "UpdateNow")
                {
                    var probe = new RegistryProbe(RootPath, new ProcessRunner(), TimeProvider.System);
                    var checkRequest = request with { Action = "CheckOnly" };
                    var result = await probe.CheckOnlyAsync(checkRequest, cancellationToken, acquireProcessLock: false);
                    if (request.Action == "UpdateNow" && result.Status == "UpdateAvailable" && result.AvailableDigest is { } manualDigest)
                    {
                        var applyRequest = new UpdaterRequest(ProtocolVersion, Guid.NewGuid().ToString("N"),
                            "Apply", TimeProvider.System.GetUtcNow(), manualDigest);
                        result = await applier.ApplyAsync(applyRequest, cancellationToken, acquireProcessLock: false);
                    }
                    else if (scheduled && settings is { IsValid: true, AutomaticUpdatesEnabled: true }
                        && result.Status == "UpdateAvailable" && result.AvailableDigest is { } targetDigest)
                    {
                        var applyRequest = new UpdaterRequest(ProtocolVersion, Guid.NewGuid().ToString("N"),
                            "Apply", TimeProvider.System.GetUtcNow(), targetDigest);
                        result = await applier.ApplyAsync(applyRequest, cancellationToken, acquireProcessLock: false);
                    }
                    await output.WriteLineAsync(JsonSerializer.Serialize(result, JsonOptions));
                    return 0;
                }

                if (request.Action == "Apply")
                {
                    var result = await applier.ApplyAsync(request, cancellationToken, acquireProcessLock: false);
                    await output.WriteLineAsync(JsonSerializer.Serialize(result, JsonOptions));
                    return 0;
                }

                await output.WriteLineAsync(JsonSerializer.Serialize(new UpdaterResult(
                    ProtocolVersion,
                    request.RequestId,
                    "Rejected",
                    "Updater action is not supported."), JsonOptions));
                return 3;
            }
            finally
            {
                if (!scheduled)
                    UpdaterRequestReader.DeleteConsumed(RequestPath);
            }
        }
        catch (UpdaterProtocolException)
        {
            await error.WriteLineAsync("Updater request is invalid or unavailable.");
            return 4;
        }
        catch (UpdaterOperationException exception)
        {
            await error.WriteLineAsync($"Updater operation failed safely ({exception.Code}).");
            return 5;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            await error.WriteLineAsync("Updater request is invalid or unavailable.");
            return 4;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 130;
        }
        catch (Exception)
        {
            await error.WriteLineAsync("Updater operation failed safely.");
            return 5;
        }
    }

    private static string ExceptionTypes(Exception exception)
    {
        var types = new List<string>();
        for (var current = exception; current is not null && types.Count < 4; current = current.InnerException)
            types.Add(current.GetType().Name);
        return string.Join("/", types);
    }

}

internal static class UpdaterRequestReader
{
    private const int ProtocolVersion = 1;
    private const int MaximumRequestBytes = 4096;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static async Task<UpdaterRequest?> ReadAsync(string path, CancellationToken cancellationToken, bool enforceLinuxLayout = false)
    {
        if (!Path.IsPathFullyQualified(path)) throw new UpdaterProtocolException();
        var info = new FileInfo(path);
        if (!info.Exists) return null;
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length is <= 0 or > MaximumRequestBytes)
            throw new UpdaterProtocolException();
        if (enforceLinuxLayout && (!OperatingSystem.IsLinux()
            || !LinuxFileMetadata.HasIdentity(path, 1000, 1000, UnixFileMode.UserRead | UnixFileMode.UserWrite)))
            throw new UpdaterProtocolException();

        await using var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        });
        if (stream.Length is <= 0 or > MaximumRequestBytes) throw new UpdaterProtocolException();
        UpdaterRequest? request;
        try
        {
            request = await JsonSerializer.DeserializeAsync<UpdaterRequest>(stream, JsonOptions, cancellationToken);
        }
        catch (JsonException)
        {
            throw new UpdaterProtocolException();
        }
        if (request is null
            || request.SchemaVersion != ProtocolVersion
            || !Guid.TryParseExact(request.RequestId, "N", out var requestGuid)
            || !string.Equals(requestGuid.ToString("N"), request.RequestId, StringComparison.Ordinal)
            || request.Action is not ("CheckOnly" or "UpdateNow" or "Apply")
            || request.CreatedAtUtc.Offset != TimeSpan.Zero
            || request.CreatedAtUtc > DateTimeOffset.UtcNow.AddMinutes(2)
            || request.CreatedAtUtc < DateTimeOffset.UtcNow.AddMinutes(-10)
            || request.TargetDigest is not null && !IsDigest(request.TargetDigest))
            throw new UpdaterProtocolException();
        if ((request.Action is "CheckOnly" or "UpdateNow") && request.TargetDigest is not null
            || request.Action == "Apply" && request.TargetDigest is null)
            throw new UpdaterProtocolException();
        return request;
    }

    public static void DeleteConsumed(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Exists && info.LinkTarget is null && (info.Attributes & FileAttributes.ReparsePoint) == 0)
                File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool IsDigest(string value) =>
        value.Length == 71 && value.StartsWith("sha256:", StringComparison.Ordinal)
        && value.AsSpan(7).IndexOfAnyExcept("0123456789abcdef") < 0;
}

internal sealed record UpdaterRequest(
    int SchemaVersion,
    string RequestId,
    string Action,
    DateTimeOffset CreatedAtUtc,
    string? TargetDigest);

internal sealed record UpdaterResult(int SchemaVersion, string RequestId, string Status, string Message, string? AvailableDigest = null);

internal sealed class UpdaterProtocolException : Exception;
