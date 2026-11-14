using System.Text.Json;
using System.Runtime.InteropServices;
using System.IO;

namespace NuvioDownloader.Infrastructure.Library;

public sealed class CacheGenerationStore
{
    private static readonly JsonSerializerOptions AcknowledgmentJsonOptions = new(JsonSerializerDefaults.Web);
    private const int SchemaVersion = 2;
    private static readonly HashSet<string> ResolvedCredentialStatuses = new(StringComparer.Ordinal)
    {
        "CredentialsApplied", "CredentialsRolledBack", "CredentialRequestInvalid", "DeferredBusy",
        "ConfigurationUnavailable", "ConfigurationPermissionsInvalid", "ConfigurationValueRejected",
        "MediaStorageUnavailable", "MediaStorageMarkerMismatch"
    };
    private readonly object _sync = new();
    private readonly string _path;
    private CacheGenerations _current;

    public CacheGenerationStore(string stateRoot, string initialProfileGeneration, string initialSourceGeneration)
    {
        _path = Path.Combine(Path.GetFullPath(stateRoot), "cache-generations.json");
        _current = ReadOrInitialize(initialProfileGeneration, initialSourceGeneration);
    }

    public CacheGenerations Current
    {
        get
        {
            lock (_sync) return _current;
        }
    }

    public bool IsLibraryTrusted => Current.PendingRequestId is null || !Current.PendingLibrary;
    public bool AreSourcesTrusted => Current.PendingRequestId is null || !Current.PendingSources && !Current.PendingLibrary;

    public void Rotate(bool library, bool sources)
    {
        if (!library && !sources) return;
        lock (_sync)
        {
            if (_current.PendingRequestId is not null)
            {
                throw new InvalidOperationException("A credential change is still awaiting its helper acknowledgment.");
            }
            var next = _current with
            {
                ProfileGeneration = library ? Guid.NewGuid().ToString("N") : _current.ProfileGeneration,
                SourceGeneration = sources ? Guid.NewGuid().ToString("N") : _current.SourceGeneration
            };
            WriteAtomically(next);
            _current = next;
        }
    }

    public void BeginCredentialChange(string requestId, bool library, bool sources)
    {
        if (!library && !sources) return;
        if (!System.Text.RegularExpressions.Regex.IsMatch(requestId, "^[0-9a-f]{32}$"))
        {
            throw new InvalidOperationException("The credential request identifier is invalid.");
        }
        lock (_sync)
        {
            if (_current.PendingRequestId is not null)
            {
                throw new InvalidOperationException("A credential change is still awaiting its helper acknowledgment.");
            }
            var next = _current with
            {
                ProfileGeneration = library ? Guid.NewGuid().ToString("N") : _current.ProfileGeneration,
                SourceGeneration = sources ? Guid.NewGuid().ToString("N") : _current.SourceGeneration,
                PendingRequestId = requestId,
                PendingLibrary = library,
                PendingSources = sources
            };
            WriteAtomically(next);
            _current = next;
        }
    }

    public bool TryResolvePendingFromAcknowledgment(string acknowledgmentPath)
    {
        lock (_sync)
        {
            var pendingId = _current.PendingRequestId;
            if (pendingId is null) return true;
            try
            {
                RejectLink(acknowledgmentPath);
                var info = new FileInfo(acknowledgmentPath);
                if (!info.Exists || info.Length is <= 0 or > 2048) return false;
                var acknowledgment = JsonSerializer.Deserialize<CredentialCacheAcknowledgment>(File.ReadAllBytes(acknowledgmentPath), AcknowledgmentJsonOptions);
                if (acknowledgment is null || acknowledgment.SchemaVersion != 1
                    || acknowledgment.RequestId != pendingId || !acknowledgment.Resolved
                    || !ResolvedCredentialStatuses.Contains(acknowledgment.Status)
                    || !DateTimeOffset.TryParse(acknowledgment.UpdatedAt, out var updatedAt)
                    || updatedAt > DateTimeOffset.UtcNow.AddMinutes(2)) return false;

                var next = _current with { PendingRequestId = null, PendingLibrary = false, PendingSources = false };
                WriteAtomically(next);
                _current = next;
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException)
            {
                return false;
            }
        }
    }

    private CacheGenerations ReadOrInitialize(string profileGeneration, string sourceGeneration)
    {
        var stateDirectory = Path.GetDirectoryName(_path)!;
        RejectPathLinks(stateDirectory);
        Directory.CreateDirectory(stateDirectory);
        RejectPathLinks(stateDirectory);
        RejectLink(_path + ".tmp");
        if (File.Exists(_path + ".tmp") || Directory.Exists(_path + ".tmp"))
        {
            throw new InvalidOperationException("A cache-generation update was interrupted. Operator recovery is required before cached account data can be used.");
        }

        RejectLink(_path);
        if (!File.Exists(_path))
        {
            var initial = new CacheGenerations(
                SchemaVersion,
                Guid.NewGuid().ToString("N"),
                Guid.NewGuid().ToString("N"),
                profileGeneration,
                sourceGeneration);
            WriteAtomically(initial);
            return initial;
        }

        var info = new FileInfo(_path);
        if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > 1024)
        {
            throw new InvalidOperationException("The local cache-generation state is unsafe or invalid.");
        }
        var value = JsonSerializer.Deserialize<CacheGenerations>(File.ReadAllBytes(_path));
        if (value is null || value.SchemaVersion is not (1 or SchemaVersion)
            || !Valid(value.ProfileGeneration) || !Valid(value.SourceGeneration)
            || !Valid(value.ConfiguredProfileGeneration) || !Valid(value.ConfiguredSourceGeneration)
            || (value.PendingRequestId is not null && (!System.Text.RegularExpressions.Regex.IsMatch(value.PendingRequestId, "^[0-9a-f]{32}$")
                || !value.PendingLibrary && !value.PendingSources))
            || (value.PendingRequestId is null && (value.PendingLibrary || value.PendingSources)))
        {
            throw new InvalidOperationException("The local cache-generation state is corrupt or unsupported. Refusing to reuse cached account data.");
        }

        if (!string.Equals(value.ConfiguredProfileGeneration, profileGeneration, StringComparison.Ordinal)
            || !string.Equals(value.ConfiguredSourceGeneration, sourceGeneration, StringComparison.Ordinal))
        {
            value = value with
            {
                ProfileGeneration = value.ConfiguredProfileGeneration == profileGeneration ? value.ProfileGeneration : Guid.NewGuid().ToString("N"),
                SourceGeneration = value.ConfiguredSourceGeneration == sourceGeneration ? value.SourceGeneration : Guid.NewGuid().ToString("N"),
                ConfiguredProfileGeneration = profileGeneration,
                ConfiguredSourceGeneration = sourceGeneration,
                SchemaVersion = SchemaVersion
            };
            WriteAtomically(value);
        }
        else if (value.SchemaVersion != SchemaVersion)
        {
            value = value with { SchemaVersion = SchemaVersion };
            WriteAtomically(value);
        }
        return value;
    }

    private void WriteAtomically(CacheGenerations generations)
    {
        var temporary = _path + ".tmp";
        if (File.Exists(temporary) || Directory.Exists(temporary))
        {
            throw new InvalidOperationException("A cache-generation update is already pending. Operator recovery is required.");
        }
        var payload = JsonSerializer.SerializeToUtf8Bytes(generations);
        try
        {
            var streamOptions = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 1024,
                Options = FileOptions.WriteThrough
            };
            if (OperatingSystem.IsLinux())
            {
                streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }
            using (var stream = new FileStream(temporary, streamOptions))
            {
                stream.Write(payload);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
            FlushParentDirectory(_path);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static bool Valid(string? value) => value is { Length: > 0 and <= 128 }
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static void RejectLink(string path)
    {
        var file = new FileInfo(path);
        var directory = new DirectoryInfo(path);
        if (file.LinkTarget is not null || directory.LinkTarget is not null)
        {
            throw new InvalidOperationException("The cache-generation state contains a symbolic link. Refusing to use cached account data.");
        }
    }

    private static void RejectPathLinks(string path)
    {
        for (DirectoryInfo? directory = new(Path.GetFullPath(path)); directory is not null; directory = directory.Parent)
        {
            if (directory.LinkTarget is not null
                || (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0))
            {
                throw new InvalidOperationException("The cache-generation state path contains a symbolic link. Refusing to use cached account data.");
            }
        }
    }

    private static void FlushParentDirectory(string path)
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Path.GetDirectoryName(path)!;
        var descriptor = open(directory, 0x10000);
        if (descriptor < 0)
        {
            throw new IOException("The cache-generation directory could not be synchronized.");
        }
        try
        {
            if (fsync(descriptor) != 0)
            {
                throw new IOException("The cache-generation update could not be synchronized.");
            }
        }
        finally
        {
            close(descriptor);
        }
    }

    [DllImport("libc", SetLastError = true, EntryPoint = "open")]
    private static extern int open(string path, int flags);

    [DllImport("libc", SetLastError = true, EntryPoint = "fsync")]
    private static extern int fsync(int descriptor);

    [DllImport("libc", SetLastError = true, EntryPoint = "close")]
    private static extern int close(int descriptor);
}

public sealed record CacheGenerations(
    int SchemaVersion,
    string ProfileGeneration,
    string SourceGeneration,
    string ConfiguredProfileGeneration,
    string ConfiguredSourceGeneration,
    string? PendingRequestId = null,
    bool PendingLibrary = false,
    bool PendingSources = false);

public sealed record CredentialCacheAcknowledgment(int SchemaVersion, string RequestId, string Status, bool Resolved, string UpdatedAt);
