using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Settings;
using NuvioDownloader.Infrastructure.Configuration;
using NuvioDownloader.Infrastructure.Library;

namespace NuvioDownloader.Tests;

public sealed class SqliteApplicationSettingsStoreTests
{
    [Fact]
    public async Task ReadAsync_ImportsLegacyExplicitOptOutAndCreatesRevisionedRollbackProjection()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Legacy.SaveAsync(new ApplicationSettings(1, false, UpdateCheckFrequency.Hourly));

        var result = await fixture.Store.ReadAsync();

        Assert.False(result.IsCorrupt);
        Assert.False(result.Settings.AutomaticUpdatesEnabled);
        Assert.Equal(UpdateCheckFrequency.Hourly, result.Settings.UpdateFrequency);
        Assert.Equal(1, result.Settings.ProjectionRevision);
        var projection = await fixture.Legacy.ReadAsync();
        Assert.Equal(result.Settings, projection.Settings);
    }

    [Fact]
    public async Task ReadAsync_ImportsRollbackBinarySettingsAndAdvancesProjectionRevision()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Store.ReadAsync();
        await fixture.Store.SaveAsync(new ApplicationSettings(1, false, UpdateCheckFrequency.Daily));

        // An older app binary writes the legacy schema and drops the extension revision.
        await fixture.Legacy.SaveAsync(new ApplicationSettings(1, true, UpdateCheckFrequency.EverySixHours));
        var result = await fixture.Store.ReadAsync();

        Assert.False(result.IsCorrupt);
        Assert.True(result.Settings.AutomaticUpdatesEnabled);
        Assert.Equal(UpdateCheckFrequency.EverySixHours, result.Settings.UpdateFrequency);
        Assert.Equal(3, result.Settings.ProjectionRevision);
        Assert.Equal(result.Settings, (await fixture.Legacy.ReadAsync()).Settings);
    }

    [Fact]
    public async Task ReadAsync_RepairsCorruptLegacyProjectionFromAuthoritativeDatabase()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Store.ReadAsync();
        await fixture.Store.SaveAsync(new ApplicationSettings(1, false, UpdateCheckFrequency.Hourly));
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "app-settings.json"), "{broken");

        var result = await fixture.Store.ReadAsync();

        Assert.False(result.IsCorrupt);
        Assert.False(result.Settings.AutomaticUpdatesEnabled);
        Assert.Equal(UpdateCheckFrequency.Hourly, result.Settings.UpdateFrequency);
        Assert.Equal(result.Settings, (await fixture.Legacy.ReadAsync()).Settings);
    }

    [Fact]
    public async Task ReadAsync_RepairsMissingLegacyProjectionWithoutImportingDefaults()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Store.ReadAsync();
        await fixture.Store.SaveAsync(new ApplicationSettings(1, false, UpdateCheckFrequency.Daily));
        File.Delete(Path.Combine(fixture.Root, "app-settings.json"));

        var result = await fixture.Store.ReadAsync();

        Assert.False(result.Settings.AutomaticUpdatesEnabled);
        Assert.Equal(UpdateCheckFrequency.Daily, result.Settings.UpdateFrequency);
        Assert.Equal(result.Settings, (await fixture.Legacy.ReadAsync()).Settings);
    }

    [Fact]
    public async Task SaveAsync_DoesNotCommitDatabaseWhenRollbackProjectionCannotBeWritten()
    {
        await using var fixture = await Fixture.CreateAsync();
        var initial = await fixture.Store.ReadAsync();
        File.Delete(Path.Combine(fixture.Root, "app-settings.json"));
        Directory.CreateDirectory(Path.Combine(fixture.Root, "app-settings.json"));

        await Assert.ThrowsAnyAsync<Exception>(() => fixture.Store.SaveAsync(
            new ApplicationSettings(1, false, UpdateCheckFrequency.Daily)));

        var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(fixture.Root, "nuvio.db"), Pooling = false
        }.ToString();
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT ProjectionRevision, AutomaticUpdatesEnabled, UpdateFrequency FROM ApplicationSettings WHERE Id = 1;";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(initial.Settings.ProjectionRevision, reader.GetInt64(0));
        Assert.Equal(1, reader.GetInt32(1));
        Assert.Equal(UpdateCheckFrequency.FifteenMinutes.ToString(), reader.GetString(2));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private Fixture(string root, TestContextFactory factory, JsonFileApplicationSettingsStore legacy,
            SqliteApplicationSettingsStore store)
        {
            Root = root;
            Factory = factory;
            Legacy = legacy;
            Store = store;
        }

        public string Root { get; }
        public TestContextFactory Factory { get; }
        public JsonFileApplicationSettingsStore Legacy { get; }
        public SqliteApplicationSettingsStore Store { get; }

        public static async Task<Fixture> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "nuvio-settings-sqlite-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var databasePath = Path.Combine(root, "nuvio.db");
            var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Pooling = false,
                ForeignKeys = true
            }.ToString();
            var generations = new CacheGenerationStore(root, "profile-test", "source-test");
            var options = new DbContextOptionsBuilder<LibraryDbContext>().UseSqlite(connectionString).Options;
            var factory = new TestContextFactory(options, generations);
            var initializer = new LibraryDatabaseInitializer(factory, Options.Create(new LibraryCheckOptions()),
                NullLogger<LibraryDatabaseInitializer>.Instance);
            await initializer.StartAsync(CancellationToken.None);
            var legacy = new JsonFileApplicationSettingsStore(Options.Create(new MediaOptions { StateRoot = root }),
                NullLogger<JsonFileApplicationSettingsStore>.Instance);
            var store = new SqliteApplicationSettingsStore(factory, legacy);
            return new Fixture(root, factory, legacy, store);
        }

        public ValueTask DisposeAsync()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(Root, recursive: true);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TestContextFactory(DbContextOptions<LibraryDbContext> options, CacheGenerationStore generations)
        : IDbContextFactory<LibraryDbContext>
    {
        public LibraryDbContext CreateDbContext() => new(options, generations);
        public Task<LibraryDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }
}
