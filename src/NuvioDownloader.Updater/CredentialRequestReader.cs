using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace NuvioDownloader.Updater;

internal sealed record CredentialChangeRequest(
    int SchemaVersion,
    string RequestId,
    string Operation,
    IReadOnlyDictionary<string, string>? Changes,
    IReadOnlyCollection<string>? Clear,
    bool Invalid = false);

internal static class CredentialRequestReader
{
    private const int MaximumRequestBytes = 32 * 1024;
    private static readonly Regex FileNamePattern = new(@"^credentials-(?<id>[0-9a-f]{32})\.json$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal)
    {
        "NUVIO_EMAIL", "NUVIO_PASSWORD", "NUVIO_API_KEY",
        "AIOSTREAMS_MANIFEST_URL", "AIOSTREAMS_USER_UUID", "AIOSTREAMS_USER_PASSWORD",
        "JELLYFIN_BASE_URL", "JELLYFIN_API_KEY"
    };
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static async Task<CredentialChangeRequest?> ReadNextAsync(string inboxPath, bool enforceLinuxLayout,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(inboxPath)) throw new UpdaterOperationException("ControlStorageUnavailable");
        var directory = new DirectoryInfo(inboxPath);
        if (directory.LinkTarget is not null || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new UpdaterOperationException("ControlStorageUnavailable");

        foreach (var path in Directory.EnumerateFiles(inboxPath, "credentials-*.json").Order(StringComparer.Ordinal))
        {
            var match = FileNamePattern.Match(Path.GetFileName(path));
            if (!match.Success) continue;
            var requestId = match.Groups["id"].Value;
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0
                || info.Length is <= 0 or > MaximumRequestBytes
                || enforceLinuxLayout && !LinuxFileMetadata.HasIdentity(path, 1000, 1000,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite))
                throw new UpdaterOperationException("ControlStorageUnavailable");

            CredentialChangeRequest request;
            try
            {
                await using var stream = new FileStream(path, new FileStreamOptions
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.Read,
                    Share = FileShare.Read,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan
                });
                if (stream.Length is <= 0 or > MaximumRequestBytes)
                    throw new JsonException();
                request = await JsonSerializer.DeserializeAsync<CredentialChangeRequest>(stream, JsonOptions, cancellationToken)
                    ?? throw new JsonException();
                ValidateRequest(request, requestId);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException or FormatException)
            {
                request = new CredentialChangeRequest(1, requestId, "CredentialChange", null, null, Invalid: true);
            }

            DeleteConsumed(path);
            return request;
        }
        return null;
    }

    public static void ValidateRequest(CredentialChangeRequest request, string expectedRequestId)
    {
        if (request.SchemaVersion != 1 || request.RequestId != expectedRequestId
            || request.Operation != "CredentialChange" || request.Changes is null || request.Clear is null
            || request.Changes.Count + request.Clear.Count == 0
            || request.Changes.Keys.Any(key => !AllowedKeys.Contains(key))
            || request.Clear.Any(key => !AllowedKeys.Contains(key))
            || request.Clear.Distinct(StringComparer.Ordinal).Count() != request.Clear.Count
            || request.Changes.Keys.Intersect(request.Clear, StringComparer.Ordinal).Any())
            throw new JsonException();

        foreach (var (key, value) in request.Changes)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 4096 || value.Any(char.IsControl))
                throw new JsonException();
            if (key == "AIOSTREAMS_MANIFEST_URL" && !ValidHttpsUrl(value))
                throw new JsonException();
            if (key == "JELLYFIN_BASE_URL" && !ValidJellyfinUrl(value))
                throw new JsonException();
        }
    }

    public static bool IsAllowedKey(string key) => AllowedKeys.Contains(key);

    private static bool ValidHttpsUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == "https"
        && !string.IsNullOrEmpty(uri.Host)
        && string.IsNullOrEmpty(uri.UserInfo)
        && string.IsNullOrEmpty(uri.Fragment);

    private static bool ValidJellyfinUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
        && !string.IsNullOrEmpty(uri.Host)
        && string.IsNullOrEmpty(uri.UserInfo)
        && string.IsNullOrEmpty(uri.Query)
        && string.IsNullOrEmpty(uri.Fragment)
        && uri.AbsolutePath == "/";

    private static void DeleteConsumed(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return;
        if (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new UpdaterOperationException("ControlStorageUnavailable");
        File.Delete(path);
    }
}
