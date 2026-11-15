using Microsoft.Data.Sqlite;
using NuvioDownloader.Updater;

namespace NuvioDownloader.Tests;

public sealed class UpdaterScheduleTests
{
    [Fact]
    public async Task MissingSettingsRowUsesDocumentedDefault()
    {
        var database = await CreateDatabaseAsync();
        try
        {
            var settings = await UpdaterSchedule.ReadSettingsAsync(database, enforceLinuxLayout: false, CancellationToken.None);
            Assert.True(settings.IsValid);
            Assert.True(settings.AutomaticUpdatesEnabled);
            Assert.Equal(15, settings.FrequencyMinutes);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(Path.GetDirectoryName(database)!, recursive: true); }
    }

    [Fact]
    public async Task ExplicitOptOutIsPreservedAndUnknownSettingsFailClosed()
    {
        var database = await CreateDatabaseAsync();
        try
        {
            await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "INSERT INTO ApplicationSettings(Id, SchemaVersion, AutomaticUpdatesEnabled, UpdateFrequency) VALUES (1, 1, 0, 'Daily');";
                await command.ExecuteNonQueryAsync();
            }
            var optOut = await UpdaterSchedule.ReadSettingsAsync(database, enforceLinuxLayout: false, CancellationToken.None);
            Assert.True(optOut.IsValid);
            Assert.False(optOut.AutomaticUpdatesEnabled);
            Assert.Equal(1440, optOut.FrequencyMinutes);

            await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "UPDATE ApplicationSettings SET UpdateFrequency = 'Never' WHERE Id = 1;";
                await command.ExecuteNonQueryAsync();
            }
            var corrupt = await UpdaterSchedule.ReadSettingsAsync(database, enforceLinuxLayout: false, CancellationToken.None);
            Assert.False(corrupt.IsValid);
            Assert.False(corrupt.AutomaticUpdatesEnabled);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(Path.GetDirectoryName(database)!, recursive: true); }
    }

    [Theory]
    [InlineData(null, 15, true)]
    [InlineData("2026-11-15T11:45:00+00:00", 15, true)]
    [InlineData("2026-11-15T11:46:00+00:00", 15, false)]
    public void DueCheckHonorsConfiguredFrequency(string? lastCheck, int minutes, bool expected)
    {
        DateTimeOffset? parsed = lastCheck is null ? null : DateTimeOffset.Parse(lastCheck);
        Assert.Equal(expected, UpdaterSchedule.IsDue(parsed, minutes,
            new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero)));
    }

    private static async Task<string> CreateDatabaseAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "nuvio-updater-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var database = Path.Combine(directory, "nuvio.db");
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version=2; CREATE TABLE ApplicationSettings (Id INTEGER PRIMARY KEY, SchemaVersion INTEGER NOT NULL, AutomaticUpdatesEnabled INTEGER NOT NULL, UpdateFrequency TEXT NOT NULL);";
        await command.ExecuteNonQueryAsync();
        return database;
    }
}
