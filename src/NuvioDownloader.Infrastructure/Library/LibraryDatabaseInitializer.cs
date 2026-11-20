using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace NuvioDownloader.Infrastructure.Library;

public sealed class LibraryDatabaseInitializer(
    IDbContextFactory<LibraryDbContext> contexts,
    IOptions<LibraryCheckOptions> checkOptions,
    ILogger<LibraryDatabaseInitializer> logger) : IHostedService
{
    private const int SchemaVersion = 3;
    private const string InitialMigration = "20261115000100_InitialCacheSchema";

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var connection = db.Database.GetDbConnection();
        var databasePath = Path.GetFullPath(connection.DataSource);
        RejectPathLinks(Path.GetDirectoryName(databasePath)!);
        RejectReparsePoint(databasePath);
        RejectReparsePoint(databasePath + "-wal");
        RejectReparsePoint(databasePath + "-shm");
        EnsurePrivateDatabaseFile(databasePath);
        await db.Database.OpenConnectionAsync(cancellationToken);
        var versionBeforeConfiguration = await ReadSchemaVersionAsync(connection, cancellationToken);
        if (versionBeforeConfiguration > SchemaVersion)
        {
            throw new InvalidOperationException("The application database was created by a newer version. Refusing to modify it.");
        }
        if (versionBeforeConfiguration == 0)
        {
            await EnsureFreshDatabaseAsync(connection, cancellationToken);
        }

        await using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
            await pragma.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var wal = connection.CreateCommand())
        {
            wal.CommandText = "PRAGMA journal_mode=WAL;";
            var mode = Convert.ToString(await wal.ExecuteScalarAsync(cancellationToken));
            if (!string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The application database could not enter its required write-ahead-log mode.");
            }
        }
        await db.Database.CloseConnectionAsync();

        if (versionBeforeConfiguration == 1)
        {
            await db.Database.OpenConnectionAsync(cancellationToken);
            await AdoptVersionOneSchemaAsync(db, cancellationToken);
            await db.Database.CloseConnectionAsync();
        }

        await db.Database.MigrateAsync(cancellationToken);
        await db.Database.OpenConnectionAsync(cancellationToken);
        await using (var preferences = db.Database.GetDbConnection().CreateCommand())
        {
            preferences.CommandText = "PRAGMA user_version;";
            if (Convert.ToInt32(await preferences.ExecuteScalarAsync(cancellationToken)) != SchemaVersion)
            {
                throw new InvalidOperationException("The application database migration did not reach the expected schema version.");
            }
        }

        await using (var preferences = db.Database.GetDbConnection().CreateCommand())
        {
            preferences.CommandText = "INSERT OR IGNORE INTO CachePreferences(Id, SchemaVersion, CheckIntervalMinutes, HistoryRetentionDays) VALUES (1, 1, $interval, 90);";
            preferences.Parameters.Add(new Microsoft.Data.Sqlite.SqliteParameter("$interval", checkOptions.Value.IntervalMinutes));
            await preferences.ExecuteNonQueryAsync(cancellationToken);
        }
        await db.Database.CloseConnectionAsync();
        if (OperatingSystem.IsLinux())
        {
            SetPrivateFileMode(databasePath);
            SetPrivateFileMode(databasePath + "-wal");
            SetPrivateFileMode(databasePath + "-shm");
        }
        logger.LogInformation("Application cache database schema {SchemaVersion} is ready.", SchemaVersion);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static void RejectReparsePoint(string path)
    {
        var file = new FileInfo(path);
        var directory = new DirectoryInfo(path);
        if (file.LinkTarget is not null || directory.LinkTarget is not null
            || (file.Exists && (file.Attributes & FileAttributes.ReparsePoint) != 0)
            || (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0))
        {
            throw new InvalidOperationException("The application database or a SQLite sidecar is a symbolic link. Refusing to open it.");
        }
    }

    private static void RejectPathLinks(string path)
    {
        for (DirectoryInfo? directory = new(Path.GetFullPath(path)); directory is not null; directory = directory.Parent)
        {
            if (directory.LinkTarget is not null
                || (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0))
            {
                throw new InvalidOperationException("The application database path contains a symbolic link. Refusing to open it.");
            }
        }
    }

    private static void EnsurePrivateDatabaseFile(string path)
    {
        if (!File.Exists(path))
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None
            };
            if (OperatingSystem.IsLinux())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }
            using var stream = new FileStream(path, options);
        }
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static async Task AdoptVersionOneSchemaAsync(LibraryDbContext db, CancellationToken cancellationToken)
    {
        var connection = db.Database.GetDbConnection();
        var expected = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["LibraryMovies"] = ["ContentId", "ProfileGeneration", "Id", "Title", "ReleaseInfo", "AddedAt", "PosterUrl", "Description", "FirstSeenAt", "LastSeenAt", "RemovedAt", "IsSaved"],
            ["LibraryChecks"] = ["Id", "Trigger", "ProfileGeneration", "Outcome", "StartedAt", "CompletedAt", "MovieCount", "SafeError", "IsBaseline"],
            ["LibraryChanges"] = ["Id", "ContentId", "ProfileGeneration", "ChangeType", "DetectedAt", "Title", "RunId"],
            ["SourceSizeEstimates"] = ["ContentId", "ProfileGeneration", "SourceGeneration", "PolicyVersion", "Status", "SizeBytes", "CheckedAt", "ExpiresAt"],
            ["CachePreferences"] = ["Id", "SchemaVersion", "CheckIntervalMinutes", "HistoryRetentionDays"]
        };

        foreach (var (table, columns) in expected)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA table_info(\"{table}\");";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (await reader.ReadAsync(cancellationToken)) found.Add(reader.GetString(1));
            if (!columns.All(found.Contains))
            {
                throw new InvalidOperationException("The existing application database does not match the supported version-one schema. Refusing to modify it.");
            }
        }

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "CREATE TABLE IF NOT EXISTS __EFMigrationsHistory (MigrationId TEXT NOT NULL PRIMARY KEY, ProductVersion TEXT NOT NULL);";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'LibraryProfiles';";
            if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) != 0)
            {
                throw new InvalidOperationException("The version-one database contains an unexpected future profile table. Refusing to adopt it.");
            }
        }
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM __EFMigrationsHistory;";
            if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) != 0)
            {
                throw new InvalidOperationException("The existing database has conflicting migration history. Refusing to adopt it.");
            }
        }
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO __EFMigrationsHistory(MigrationId, ProductVersion) VALUES ($id, $version);";
            command.Parameters.Add(new Microsoft.Data.Sqlite.SqliteParameter("$id", InitialMigration));
            command.Parameters.Add(new Microsoft.Data.Sqlite.SqliteParameter("$version", "11.0.0"));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task EnsureFreshDatabaseAsync(System.Data.Common.DbConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name <> 'CacheGenerationState';";
        if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) != 0)
        {
            throw new InvalidOperationException("The application database has an unknown schema without a version marker. Refusing to modify it.");
        }
    }

    private static void SetPrivateFileMode(string path)
    {
        if (OperatingSystem.IsLinux() && File.Exists(path))
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static async Task<int> ReadSchemaVersionAsync(System.Data.Common.DbConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }
}
