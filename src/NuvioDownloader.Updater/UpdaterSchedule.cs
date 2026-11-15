using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace NuvioDownloader.Updater;

internal sealed record UpdaterSettings(bool AutomaticUpdatesEnabled, int FrequencyMinutes, bool IsValid);

internal static class UpdaterSchedule
{
    private const int DatabaseSchemaVersion = 2;
    private static readonly IReadOnlyDictionary<string, int> Frequencies = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["FifteenMinutes"] = 15,
        ["Hourly"] = 60,
        ["EverySixHours"] = 360,
        ["Daily"] = 1440
    };

    public static async Task<UpdaterSettings> ReadSettingsAsync(string databasePath, bool enforceLinuxLayout,
        CancellationToken cancellationToken)
    {
        try
        {
            var directoryPath = Path.GetDirectoryName(Path.GetFullPath(databasePath))!;
            var directory = new DirectoryInfo(directoryPath);
            var info = new FileInfo(databasePath);
            if (!directory.Exists || directory.LinkTarget is not null
                || (directory.Attributes & FileAttributes.ReparsePoint) != 0
                || !info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0
                || info.Length <= 0
                || new[] { databasePath + "-wal", databasePath + "-shm" }.Any(IsLinkOrReparsePoint))
                return new UpdaterSettings(false, 15, false);
            if (enforceLinuxLayout && (!OperatingSystem.IsLinux()
                || !LinuxFileMetadata.HasIdentity(directoryPath, 1000, 1000,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute)
                || !LinuxFileMetadata.HasIdentity(databasePath, 1000, 1000, UnixFileMode.UserRead | UnixFileMode.UserWrite)))
                return new UpdaterSettings(false, 15, false);

            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 5
            }.ToString();
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using (var version = connection.CreateCommand())
            {
                version.CommandText = "PRAGMA user_version;";
                if (Convert.ToInt32(await version.ExecuteScalarAsync(cancellationToken)) != DatabaseSchemaVersion)
                    return new UpdaterSettings(false, 15, false);
            }
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT SchemaVersion, AutomaticUpdatesEnabled, UpdateFrequency FROM ApplicationSettings WHERE Id = 1;";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return new UpdaterSettings(true, 15, true);
            var schemaVersion = reader.GetInt32(0);
            var autoUpdates = reader.GetInt32(1);
            var updateFrequency = reader.GetString(2);
            if (schemaVersion != 1 || autoUpdates is not (0 or 1)
                || !Frequencies.TryGetValue(updateFrequency, out var frequency)
                || await reader.ReadAsync(cancellationToken))
                return new UpdaterSettings(false, 15, false);
            return new UpdaterSettings(autoUpdates == 1, frequency, true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return new UpdaterSettings(false, 15, false);
        }
    }

    public static async Task<DateTimeOffset?> ReadLastCheckAtAsync(string statusPath, CancellationToken cancellationToken)
    {
        var info = new FileInfo(statusPath);
        if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0
            || info.Length is <= 0 or > 8192) return null;
        try
        {
            await using var stream = new FileStream(statusPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("schemaVersion", out var version) || version.GetInt32() != 1
                || !document.RootElement.TryGetProperty("lastCheckAt", out var lastCheck)
                || lastCheck.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(lastCheck.GetString(), out var parsed)
                || parsed.Offset != TimeSpan.Zero || parsed > DateTimeOffset.UtcNow.AddMinutes(2)) return null;
            return parsed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public static bool IsDue(DateTimeOffset? lastCheckAt, int frequencyMinutes, DateTimeOffset now) =>
        lastCheckAt is null || now - lastCheckAt.Value >= TimeSpan.FromMinutes(frequencyMinutes);

    private static bool IsLinkOrReparsePoint(string path)
    {
        var info = new FileInfo(path);
        return info.LinkTarget is not null || (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0);
    }
}
