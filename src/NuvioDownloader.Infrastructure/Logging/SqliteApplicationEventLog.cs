using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using NuvioDownloader.Core.Logging;

namespace NuvioDownloader.Infrastructure.Logging;

public sealed class SqliteApplicationEventLog : IApplicationEventLog
{
    private const int MaximumReadCount = 500;
    private const int MaximumRetainedEvents = 10_000;
    private const long MaximumLegacyBytes = 50 * 1024 * 1024;
    private static readonly Regex SensitiveUrl = new(@"(?<url>https?://[^\s<>]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SensitiveAssignment = new(@"(?<key>api[_-]?key|password|token|authorization)(?<separator>=|:)(?<value>[^\s,;]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex BearerToken = new(@"(?<scheme>Bearer|Basic) (?<value>[A-Za-z0-9._~+/-]+=*)", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private readonly string _stateRoot;
    private readonly string _databasePath;
    private readonly ILogger<SqliteApplicationEventLog> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SqliteApplicationEventLog(string stateRoot, ILogger<SqliteApplicationEventLog> logger)
    {
        _stateRoot = Path.GetFullPath(stateRoot);
        _databasePath = Path.Combine(_stateRoot, "nuvio.db");
        _logger = logger;
    }

    public async Task WriteAsync(string severity, string code, string message, string? contentId = null,
        string? movieTitle = null, string? correlationId = null, CancellationToken cancellationToken = default)
    {
        var entry = new ApplicationEvent(DateTimeOffset.UtcNow, Normalize(severity, 16), Normalize(code, 128),
            Normalize(message, 2048), NormalizeOptional(contentId, 512), NormalizeOptional(movieTitle, 2048),
            NormalizeOptional(correlationId, 128));
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await ImportLegacyAsync(connection, cancellationToken);
            using var transaction = connection.BeginTransaction();
            await using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO ApplicationEvents(Timestamp, Severity, Code, Message, ContentId, MovieTitle, CorrelationId) VALUES ($timestamp, $severity, $code, $message, $contentId, $movieTitle, $correlationId);";
                AddEventParameters(insert, entry);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
            await using (var trim = connection.CreateCommand())
            {
                trim.Transaction = transaction;
                trim.CommandText = "DELETE FROM ApplicationEvents WHERE Id NOT IN (SELECT Id FROM ApplicationEvents ORDER BY Timestamp DESC, Id DESC LIMIT $limit);";
                trim.Parameters.AddWithValue("$limit", MaximumRetainedEvents);
                await trim.ExecuteNonQueryAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException or InvalidDataException)
        {
            _logger.LogWarning("Application event log write failed; persistent logging is unavailable.");
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<ApplicationEvent>> ReadRecentAsync(int count = 200, CancellationToken cancellationToken = default)
    {
        count = Math.Clamp(count, 1, MaximumReadCount);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await ImportLegacyAsync(connection, cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT Id, Timestamp, Severity, Code, Message, ContentId, MovieTitle, CorrelationId FROM ApplicationEvents ORDER BY Timestamp DESC, Id DESC LIMIT $count;";
            command.Parameters.AddWithValue("$count", count);
            var events = new List<ApplicationEvent>(count);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                events.Add(new ApplicationEvent(new DateTimeOffset(reader.GetInt64(1), TimeSpan.Zero), reader.GetString(2),
                    reader.GetString(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetInt64(0)));
            }
            events.Reverse();
            return events;
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<ApplicationEvent>> ReadAfterAsync(long afterId, int count = 200, CancellationToken cancellationToken = default)
    {
        count = Math.Clamp(count, 1, MaximumReadCount);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await ImportLegacyAsync(connection, cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT Id, Timestamp, Severity, Code, Message, ContentId, MovieTitle, CorrelationId FROM ApplicationEvents WHERE Id > $afterId ORDER BY Id LIMIT $count;";
            command.Parameters.AddWithValue("$afterId", Math.Max(0, afterId));
            command.Parameters.AddWithValue("$count", count);
            var events = new List<ApplicationEvent>(count);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                events.Add(new ApplicationEvent(new DateTimeOffset(reader.GetInt64(1), TimeSpan.Zero), reader.GetString(2),
                    reader.GetString(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetInt64(0)));
            return events;
        }
        finally { _gate.Release(); }
    }

    public async Task<int> ClearAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await ImportLegacyAsync(connection, cancellationToken);
            await using var transaction = connection.BeginTransaction();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM ApplicationEvents;";
            var deleted = await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return deleted;
        }
        finally { _gate.Release(); }
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_stateRoot);
        var directory = new DirectoryInfo(_stateRoot);
        if (directory.LinkTarget is not null || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Application state directory is unsafe.");
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false, DefaultTimeout = 5
        }.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA busy_timeout=5000; PRAGMA synchronous=FULL; CREATE TABLE IF NOT EXISTS ApplicationEvents (Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, Timestamp INTEGER NOT NULL, Severity TEXT NOT NULL, Code TEXT NOT NULL, Message TEXT NOT NULL, ContentId TEXT NULL, MovieTitle TEXT NULL, CorrelationId TEXT NULL); CREATE INDEX IF NOT EXISTS IX_ApplicationEvents_Timestamp ON ApplicationEvents(Timestamp DESC); CREATE TABLE IF NOT EXISTS LegacyStateImports (Component TEXT NOT NULL PRIMARY KEY, SourceSha256 TEXT NOT NULL, ImportedRecords INTEGER NOT NULL, ImportedAt INTEGER NOT NULL);";
            await command.ExecuteNonQueryAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task ImportLegacyAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using (var exists = connection.CreateCommand())
        {
            exists.CommandText = "SELECT 1 FROM LegacyStateImports WHERE Component = 'application-events';";
            if (await exists.ExecuteScalarAsync(cancellationToken) is not null)
            {
                DeleteLegacyFiles();
                return;
            }
        }

        var legacyDirectory = Path.Combine(_stateRoot, "logs");
        var imported = new List<ApplicationEvent>();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long totalBytes = 0;
        if (Directory.Exists(legacyDirectory))
        {
            var info = new DirectoryInfo(legacyDirectory);
            if (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Legacy application logs are unsafe.");
            foreach (var path in Directory.EnumerateFiles(legacyDirectory, "events*.jsonl").OrderByDescending(File.GetLastWriteTimeUtc))
            {
                var file = new FileInfo(path);
                if (file.LinkTarget is not null || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Legacy application logs are unsafe.");
                totalBytes = checked(totalBytes + file.Length);
                if (totalBytes > MaximumLegacyBytes) throw new InvalidDataException("Legacy application logs exceed their import limit.");
                var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
                hash.AppendData(bytes);
                foreach (var line in Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (imported.Count >= MaximumRetainedEvents) break;
                    try
                    {
                        var value = JsonSerializer.Deserialize<ApplicationEvent>(line, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                        if (value is not null && value.Timestamp.Offset == TimeSpan.Zero)
                            imported.Add(value with { Severity = Normalize(value.Severity, 16), Code = Normalize(value.Code, 128), Message = Normalize(value.Message, 2048), ContentId = NormalizeOptional(value.ContentId, 512), MovieTitle = NormalizeOptional(value.MovieTitle, 2048), CorrelationId = NormalizeOptional(value.CorrelationId, 128) });
                    }
                    catch (JsonException) { }
                }
            }
        }

        using var transaction = connection.BeginTransaction();
        foreach (var entry in imported)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO ApplicationEvents(Timestamp, Severity, Code, Message, ContentId, MovieTitle, CorrelationId) VALUES ($timestamp, $severity, $code, $message, $contentId, $movieTitle, $correlationId);";
            AddEventParameters(insert, entry);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var marker = connection.CreateCommand())
        {
            marker.Transaction = transaction;
            marker.CommandText = "INSERT INTO LegacyStateImports(Component, SourceSha256, ImportedRecords, ImportedAt) VALUES ('application-events', $hash, $count, $now);";
            marker.Parameters.AddWithValue("$hash", Convert.ToHexStringLower(hash.GetHashAndReset()));
            marker.Parameters.AddWithValue("$count", imported.Count);
            marker.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.UtcTicks);
            await marker.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        DeleteLegacyFiles();
    }

    private void DeleteLegacyFiles()
    {
        var legacyDirectory = Path.Combine(_stateRoot, "logs");
        var directory = new DirectoryInfo(legacyDirectory);
        if (!directory.Exists) return;
        if (directory.LinkTarget is not null || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Legacy application logs are unsafe.");
        foreach (var path in Directory.EnumerateFiles(legacyDirectory, "events*.jsonl"))
        {
            var file = new FileInfo(path);
            if (file.LinkTarget is not null || (file.Exists && (file.Attributes & FileAttributes.ReparsePoint) != 0))
                throw new InvalidDataException("Legacy application logs are unsafe.");
            try { file.Delete(); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void AddEventParameters(SqliteCommand command, ApplicationEvent entry)
    {
        command.Parameters.AddWithValue("$timestamp", entry.Timestamp.UtcTicks);
        command.Parameters.AddWithValue("$severity", entry.Severity);
        command.Parameters.AddWithValue("$code", entry.Code);
        command.Parameters.AddWithValue("$message", entry.Message);
        command.Parameters.AddWithValue("$contentId", (object?)entry.ContentId ?? DBNull.Value);
        command.Parameters.AddWithValue("$movieTitle", (object?)entry.MovieTitle ?? DBNull.Value);
        command.Parameters.AddWithValue("$correlationId", (object?)entry.CorrelationId ?? DBNull.Value);
    }

    private static string Normalize(string value, int maximumLength)
    {
        var safe = new string((value ?? string.Empty).Where(character => !char.IsControl(character)).ToArray());
        safe = SensitiveUrl.Replace(safe, "[redacted-url]");
        safe = SensitiveAssignment.Replace(safe, match => $"{match.Groups["key"].Value}{match.Groups["separator"].Value}[redacted]");
        safe = BearerToken.Replace(safe, match => $"{match.Groups["scheme"].Value} [redacted]");
        return safe.Length <= maximumLength ? safe : safe[..maximumLength];
    }

    private static string? NormalizeOptional(string? value, int maximumLength) =>
        string.IsNullOrWhiteSpace(value) ? null : Normalize(value, maximumLength);
}
