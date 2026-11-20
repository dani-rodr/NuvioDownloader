using System.Text.Json;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Settings;
using NuvioDownloader.Infrastructure.Library;

namespace NuvioDownloader.Infrastructure.Configuration;

public sealed class FileIntegrationCredentialClient(
    IOptions<MaintenanceControlOptions> options,
    CacheGenerationStore generations) : IIntegrationCredentialClient
{
    private const int MaximumRequestBytes = 32 * 1024;
    private static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal)
    {
        "NUVIO_EMAIL", "NUVIO_PASSWORD", "NUVIO_API_KEY", "NUVIO_PROFILE_ID",
        "AIOSTREAMS_MANIFEST_URL", "AIOSTREAMS_USER_UUID", "AIOSTREAMS_USER_PASSWORD"
    };
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _lastRequestAt = DateTimeOffset.MinValue;
    private string InboxPath => options.Value.InboxPath;

    public async Task<string> SubmitAsync(
        IReadOnlyDictionary<string, string> changes,
        IReadOnlyCollection<string> clear,
        CancellationToken cancellationToken = default)
    {
        Validate(changes, clear);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (DateTimeOffset.UtcNow - _lastRequestAt < TimeSpan.FromMinutes(1))
            {
                throw new InvalidOperationException("A credential update was submitted recently. Wait a minute before trying again.");
            }

            var inbox = new DirectoryInfo(InboxPath);
            if (!inbox.Exists || (inbox.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException("The secure configuration helper is not ready.");
            }

            if (generations.Current.PendingRequestId is not null)
            {
                throw new InvalidOperationException("A previous credential change is still awaiting helper reconciliation.");
            }

            var requestId = Guid.NewGuid().ToString("N");
            var destination = Path.Combine(InboxPath, $"credentials-{requestId}.json");
            var temporary = Path.Combine(InboxPath, $".credentials-{requestId}.tmp");
            var request = new CredentialRequest(1, requestId, "CredentialChange", changes, clear.ToArray());
            var payload = JsonSerializer.SerializeToUtf8Bytes(request, JsonOptions);
            if (payload.Length > MaximumRequestBytes)
            {
                throw new InvalidOperationException("The credential update exceeds the supported size.");
            }

            try
            {
                await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
                {
                    if (OperatingSystem.IsLinux())
                    {
                        File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    }
                    await stream.WriteAsync(payload, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                }

                var changedKeys = changes.Keys.Concat(clear).ToHashSet(StringComparer.Ordinal);
                var libraryChanged = changedKeys.Overlaps(["NUVIO_EMAIL", "NUVIO_PASSWORD", "NUVIO_API_KEY", "NUVIO_PROFILE_ID"]);
            var sourcesChanged = changedKeys.Overlaps(["AIOSTREAMS_MANIFEST_URL", "AIOSTREAMS_USER_UUID", "AIOSTREAMS_USER_PASSWORD"]);
            generations.BeginCredentialChange(requestId, libraryChanged, sourcesChanged);
                File.Move(temporary, destination);
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }

            _lastRequestAt = DateTimeOffset.UtcNow;
            return requestId;
        }
        catch (IOException)
        {
            throw new InvalidOperationException("The secure configuration helper is not ready.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void Validate(IReadOnlyDictionary<string, string> changes, IReadOnlyCollection<string> clear)
    {
        if (changes.Count + clear.Count == 0
            || changes.Keys.Any(key => !AllowedKeys.Contains(key))
            || clear.Any(key => !AllowedKeys.Contains(key))
            || clear.Distinct(StringComparer.Ordinal).Count() != clear.Count
            || clear.Any(changes.ContainsKey))
        {
            throw new InvalidOperationException("The credential update contains unsupported fields.");
        }

        foreach (var (key, value) in changes)
        {
            if (string.IsNullOrWhiteSpace(value)
                || value.Length > 4096
                || value.Any(char.IsControl))
            {
                throw new InvalidOperationException($"The {key} value is blank, too long, or contains unsupported characters.");
            }
            if (key == "NUVIO_PROFILE_ID"
                && (!int.TryParse(value, out var profileIndex) || profileIndex <= 0))
            {
                throw new InvalidOperationException("The selected Nuvio profile is invalid.");
            }
        }
    }

    private sealed record CredentialRequest(
        int SchemaVersion,
        string RequestId,
        string Operation,
        IReadOnlyDictionary<string, string> Changes,
        IReadOnlyCollection<string> Clear);
}
