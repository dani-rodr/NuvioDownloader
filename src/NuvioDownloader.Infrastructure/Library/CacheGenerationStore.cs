using System.Text.Json;
using System.IO;
using Microsoft.Data.Sqlite;

namespace NuvioDownloader.Infrastructure.Library;

public sealed class CacheGenerationStore
{
    private static readonly JsonSerializerOptions AcknowledgmentJsonOptions = new(JsonSerializerDefaults.Web);
    private const int SchemaVersion = 3;
    private static readonly HashSet<string> ResolvedCredentialStatuses = new(StringComparer.Ordinal)
    {
        "CredentialsApplied", "CredentialsRolledBack", "CredentialRequestInvalid", "DeferredBusy",
        "ConfigurationUnavailable", "ConfigurationPermissionsInvalid", "ConfigurationValueRejected",
        "MediaStorageUnavailable", "MediaStorageMarkerMismatch"
    };
    private readonly object _sync = new();
    private readonly string _legacyPath;
    private readonly string _databasePath;
    private CacheGenerations _current;

    public CacheGenerationStore(string stateRoot, string initialProfileGeneration, string initialSourceGeneration, string initialJellyfinGeneration = "default")
    {
        var directory = Path.GetFullPath(stateRoot);
        _legacyPath = Path.Combine(directory, "cache-generations.json");
        _databasePath = Path.Combine(directory, "nuvio.db");
        _current = ReadOrInitialize(initialProfileGeneration, initialSourceGeneration, initialJellyfinGeneration);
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
    public bool IsJellyfinTrusted => Current.PendingRequestId is null || !Current.PendingJellyfin;

    public void Rotate(bool library, bool sources, bool jellyfin = false)
    {
        if (!library && !sources && !jellyfin) return;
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
                JellyfinGeneration = jellyfin ? Guid.NewGuid().ToString("N") : _current.JellyfinGeneration,
                ConfiguredJellyfinGeneration = jellyfin ? Guid.NewGuid().ToString("N") : _current.ConfiguredJellyfinGeneration
            };
            WriteAtomically(next);
            _current = next;
        }
    }

    public void BeginCredentialChange(string requestId, bool library, bool sources, bool jellyfin = false)
    {
        if (!library && !sources && !jellyfin) return;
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
                PendingSources = sources,
                PendingJellyfin = jellyfin,
                JellyfinGeneration = jellyfin ? Guid.NewGuid().ToString("N") : _current.JellyfinGeneration,
                ConfiguredJellyfinGeneration = jellyfin ? Guid.NewGuid().ToString("N") : _current.ConfiguredJellyfinGeneration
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

                var next = _current with { PendingRequestId = null, PendingLibrary = false, PendingSources = false, PendingJellyfin = false };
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

    private CacheGenerations ReadOrInitialize(string profileGeneration, string sourceGeneration, string jellyfinGeneration)
    {
        var stateDirectory = Path.GetDirectoryName(_legacyPath)!;
        RejectPathLinks(stateDirectory);
        Directory.CreateDirectory(stateDirectory);
        RejectPathLinks(stateDirectory);
        var stored = ReadDatabaseState();
        if (stored is null && (File.Exists(_legacyPath + ".tmp") || Directory.Exists(_legacyPath + ".tmp")))
        {
            throw new InvalidOperationException("A cache-generation update was interrupted. Operator recovery is required before cached account data can be used.");
        }

        CacheGenerations value;
        if (stored is not null)
        {
            value = stored;
        }
        else if (File.Exists(_legacyPath))
        {
            RejectLink(_legacyPath);
            var info = new FileInfo(_legacyPath);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length is <= 0 or > 1024)
                throw new InvalidOperationException("The local cache-generation state is unsafe or invalid.");
            value = JsonSerializer.Deserialize<CacheGenerations>(File.ReadAllBytes(_legacyPath))
                ?? throw new InvalidOperationException("The local cache-generation state is corrupt or unsupported. Refusing to reuse cached account data.");
        }
        else
        {
            value = new CacheGenerations(SchemaVersion, Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"),
                profileGeneration, sourceGeneration, JellyfinGeneration: Guid.NewGuid().ToString("N"), ConfiguredJellyfinGeneration: jellyfinGeneration);
        }

        if (value.SchemaVersion is < 1 or > SchemaVersion
            || !Valid(value.ProfileGeneration) || !Valid(value.SourceGeneration)
            || !Valid(value.ConfiguredProfileGeneration) || !Valid(value.ConfiguredSourceGeneration)
            || !Valid(value.JellyfinGeneration) || !Valid(value.ConfiguredJellyfinGeneration)
            || (value.PendingRequestId is not null && (!System.Text.RegularExpressions.Regex.IsMatch(value.PendingRequestId, "^[0-9a-f]{32}$")
                || !value.PendingLibrary && !value.PendingSources && !value.PendingJellyfin))
            || (value.PendingRequestId is null && (value.PendingLibrary || value.PendingSources || value.PendingJellyfin)))
        {
            throw new InvalidOperationException("The local cache-generation state is corrupt or unsupported. Refusing to reuse cached account data.");
        }

        if (!string.Equals(value.ConfiguredProfileGeneration, profileGeneration, StringComparison.Ordinal)
            || !string.Equals(value.ConfiguredSourceGeneration, sourceGeneration, StringComparison.Ordinal)
            || !string.Equals(value.ConfiguredJellyfinGeneration, jellyfinGeneration, StringComparison.Ordinal))
        {
            value = value with
            {
                ProfileGeneration = value.ConfiguredProfileGeneration == profileGeneration ? value.ProfileGeneration : Guid.NewGuid().ToString("N"),
                SourceGeneration = value.ConfiguredSourceGeneration == sourceGeneration ? value.SourceGeneration : Guid.NewGuid().ToString("N"),
                JellyfinGeneration = value.ConfiguredJellyfinGeneration == jellyfinGeneration ? value.JellyfinGeneration : Guid.NewGuid().ToString("N"),
                ConfiguredProfileGeneration = profileGeneration,
                ConfiguredSourceGeneration = sourceGeneration,
                ConfiguredJellyfinGeneration = jellyfinGeneration,
                SchemaVersion = SchemaVersion
            };
            WriteAtomically(value);
        }
        else if (value.SchemaVersion != SchemaVersion)
        {
            value = value with { SchemaVersion = SchemaVersion };
            WriteAtomically(value);
        }
        else if (stored is null)
        {
            WriteAtomically(value);
        }
        DeleteLegacyFile();
        return value;
    }

    private void WriteAtomically(CacheGenerations generations)
    {
        using var connection = OpenDatabase();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO CacheGenerationState(Id, StateJson) VALUES (1, $state) ON CONFLICT(Id) DO UPDATE SET StateJson = excluded.StateJson;";
        command.Parameters.AddWithValue("$state", JsonSerializer.Serialize(generations));
        command.ExecuteNonQuery();
        transaction.Commit();
        SecureDatabaseFiles();
    }

    private CacheGenerations? ReadDatabaseState()
    {
        using var connection = OpenDatabase();
        using (var create = connection.CreateCommand())
        {
            create.CommandText = "CREATE TABLE IF NOT EXISTS CacheGenerationState (Id INTEGER NOT NULL PRIMARY KEY CHECK (Id = 1), StateJson TEXT NOT NULL CHECK (length(StateJson) <= 4096));";
            create.ExecuteNonQuery();
        }
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT StateJson FROM CacheGenerationState WHERE Id = 1;";
        var json = command.ExecuteScalar() as string;
        SecureDatabaseFiles();
        if (json is null) return null;
        if (json.Length is <= 0 or > 4096)
            throw new InvalidOperationException("The local cache-generation state is corrupt or unsupported. Refusing to reuse cached account data.");
        try
        {
            return JsonSerializer.Deserialize<CacheGenerations>(json)
                ?? throw new InvalidOperationException("The local cache-generation state is corrupt or unsupported. Refusing to reuse cached account data.");
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("The local cache-generation state is corrupt or unsupported. Refusing to reuse cached account data.");
        }
    }

    private SqliteConnection OpenDatabase()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA busy_timeout=5000; PRAGMA synchronous=FULL; CREATE TABLE IF NOT EXISTS CacheGenerationState (Id INTEGER NOT NULL PRIMARY KEY CHECK (Id = 1), StateJson TEXT NOT NULL CHECK (length(StateJson) <= 4096));";
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private void SecureDatabaseFiles()
    {
        if (!OperatingSystem.IsLinux()) return;
        foreach (var path in new[] { _databasePath, _databasePath + "-wal", _databasePath + "-shm" })
        {
            if (File.Exists(path))
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private void DeleteLegacyFile()
    {
        try
        {
            RejectPathLinks(Path.GetDirectoryName(_legacyPath)!);
            RejectLink(_legacyPath);
            if (File.Exists(_legacyPath)) File.Delete(_legacyPath);
            if (File.Exists(_legacyPath + ".tmp")) File.Delete(_legacyPath + ".tmp");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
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

}

public sealed record CacheGenerations(
    int SchemaVersion,
    string ProfileGeneration,
    string SourceGeneration,
    string ConfiguredProfileGeneration,
    string ConfiguredSourceGeneration,
    string? PendingRequestId = null,
    bool PendingLibrary = false,
    bool PendingSources = false,
    string JellyfinGeneration = "default",
    string ConfiguredJellyfinGeneration = "default",
    bool PendingJellyfin = false);

public sealed record CredentialCacheAcknowledgment(int SchemaVersion, string RequestId, string Status, bool Resolved, string UpdatedAt);
