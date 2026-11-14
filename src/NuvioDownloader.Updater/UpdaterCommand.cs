using System.Text.Json;
using System.Text.Json.Serialization;

namespace NuvioDownloader.Updater;

internal static class UpdaterCommand
{
    private const int ProtocolVersion = 1;
    private const string RequestPath = "/opt/nuvio-downloader/control/inbox/update-operation.json";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (args.Length != 1 || args[0] != "--run")
        {
            await error.WriteLineAsync("Usage: nuvio-downloader-updater --run");
            return 2;
        }

        try
        {
            var request = await UpdaterRequestReader.ReadAsync(RequestPath, cancellationToken);
            if (request is null)
            {
                await output.WriteLineAsync("{\"schemaVersion\":1,\"status\":\"NoRequest\"}");
                return 0;
            }

            if (request.Action == "CheckOnly")
            {
                var probe = new RegistryProbe("/opt/nuvio-downloader", new ProcessRunner(), TimeProvider.System);
                var result = await probe.CheckOnlyAsync(request, cancellationToken);
                await output.WriteLineAsync(JsonSerializer.Serialize(result, JsonOptions));
                return 0;
            }

            await output.WriteLineAsync(JsonSerializer.Serialize(new UpdaterResult(
                ProtocolVersion,
                request.RequestId,
                "Rejected",
                "Updater operation is not enabled in this build."), JsonOptions));
            return 3;
        }
        catch (UpdaterProtocolException)
        {
            await error.WriteLineAsync("Updater request is invalid or unavailable.");
            return 4;
        }
        catch (UpdaterOperationException)
        {
            await error.WriteLineAsync("Updater operation failed safely.");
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

    public static async Task<UpdaterRequest?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        if (!Path.IsPathFullyQualified(path)) throw new UpdaterProtocolException();
        var info = new FileInfo(path);
        if (!info.Exists) return null;
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length is <= 0 or > MaximumRequestBytes)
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
            || !Guid.TryParseExact(request.RequestId, "N", out _)
            || request.Action is not ("CheckOnly" or "Apply")
            || request.CreatedAtUtc > DateTimeOffset.UtcNow.AddMinutes(2)
            || request.CreatedAtUtc < DateTimeOffset.UtcNow.AddMinutes(-10)
            || request.TargetDigest is not null && !IsDigest(request.TargetDigest))
            throw new UpdaterProtocolException();
        if (request.Action == "CheckOnly" && request.TargetDigest is not null
            || request.Action == "Apply" && request.TargetDigest is null)
            throw new UpdaterProtocolException();
        return request;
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

internal sealed record UpdaterResult(int SchemaVersion, string RequestId, string Status, string Message);

internal sealed class UpdaterProtocolException : Exception;
