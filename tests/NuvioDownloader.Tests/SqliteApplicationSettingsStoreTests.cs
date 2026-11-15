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
    public async Task ReadAsync_ImportsLegacyExplicitOptOutOnce()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.WriteLegacyAsync(new ApplicationSettings(1, false, UpdateCheckFrequency.Hourly));

        var result = await fixture.Store.ReadAsync();

        Assert.False(result.IsCorrupt);
        Assert.False(result.Settings.AutomaticUpdatesEnabled);
        Assert.Equal(UpdateCheckFrequency.Hourly, result.Settings.UpdateFrequency);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "app-settings.json")));
    }

    [Fact]
    public async Task ReadAsync_IgnoresLegacyChangesAfterInitialImport()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Store.ReadAsync();
        await fixture.Store.SaveAsync(new ApplicationSettings(1, false, UpdateCheckFrequency.Daily));

        // A stale legacy file is not an ongoing settings channel once SQLite is initialized.
        await fixture.WriteLegacyAsync(new ApplicationSettings(1, true, UpdateCheckFrequency.EverySixHours));
        var result = await fixture.Store.ReadAsync();

        Assert.False(result.IsCorrupt);
        Assert.False(result.Settings.AutomaticUpdatesEnabled);
        Assert.Equal(UpdateCheckFrequency.Daily, result.Settings.UpdateFrequency);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "app-settings.json")));
    }

    [Fact]
    public async Task ReadAsync_DoesNotReadLegacyProjectionAfterInitialImport()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Store.ReadAsync();
        await fixture.Store.SaveAsync(new ApplicationSettings(1, false, UpdateCheckFrequency.Hourly));
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "app-settings.json"), "{broken");

        var result = await fixture.Store.ReadAsync();

        Assert.False(result.IsCorrupt);
        Assert.False(result.Settings.AutomaticUpdatesEnabled);
        Assert.Equal(UpdateCheckFrequency.Hourly, result.Settings.UpdateFrequency);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "app-settings.json")));
    }

    [Fact]
    public async Task ReadAsync_DoesNotRecreateLegacyProjection()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Store.ReadAsync();
        await fixture.Store.SaveAsync(new ApplicationSettings(1, false, UpdateCheckFrequency.Daily));
        File.Delete(Path.Combine(fixture.Root, "app-settings.json"));

        var result = await fixture.Store.ReadAsync();

        Assert.False(result.Settings.AutomaticUpdatesEnabled);
        Assert.Equal(UpdateCheckFrequency.Daily, result.Settings.UpdateFrequency);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "app-settings.json")));
    }

    [Fact]
    public async Task SaveAsync_WritesSqliteWithoutNeedingLegacyProjection()
    {
        await using var fixture = await Fixture.CreateAsync();
        var initial = await fixture.Store.ReadAsync();
        File.Delete(Path.Combine(fixture.Root, "app-settings.json"));
        Directory.CreateDirectory(Path.Combine(fixture.Root, "app-settings.json"));

        await fixture.Store.SaveAsync(new ApplicationSettings(1, false, UpdateCheckFrequency.Daily));

        var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(fixture.Root, "nuvio.db"), Pooling = false
        }.ToString();
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT AutomaticUpdatesEnabled, UpdateFrequency FROM ApplicationSettings WHERE Id = 1;";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(0, reader.GetInt32(0));
        Assert.Equal(UpdateCheckFrequency.Daily.ToString(), reader.GetString(1));
    }

    [Fact]
    public async Task SaveAsync_PersistsAutoManagePreferenceIndependently()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Store.ReadAsync();

        await fixture.Store.SaveAsync(new ApplicationSettings(1, false, UpdateCheckFrequency.Hourly, AutoManageSavedMovies: true));
        var result = await fixture.Store.ReadAsync();

        Assert.True(result.Settings.AutoManageSavedMovies);
        Assert.False(result.Settings.AutomaticUpdatesEnabled);
        Assert.Equal(UpdateCheckFrequency.Hourly, result.Settings.UpdateFrequency);
    }

    [Fact]
    public async Task AutoManageSuppressions_ArePersistentAndProfileScoped()
    {
        await using var fixture = await Fixture.CreateAsync();
        var generations = new CacheGenerationStore(fixture.Root, "profile-test", "source-test");
        var suppressions = new SqliteAutoManageSuppressionStore(fixture.Factory, generations);
        const string contentId = "tt1234567";

        await suppressions.SuppressAsync(contentId, "Evicted");
        Assert.Contains(contentId, await suppressions.GetSuppressedAsync([contentId]));

        generations.Rotate(library: true, sources: false);
        Assert.DoesNotContain(contentId, await suppressions.GetSuppressedAsync([contentId]));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private Fixture(string root, TestContextFactory factory, SqliteApplicationSettingsStore store)
        {
            Root = root;
            Factory = factory;
            Store = store;
        }

        public string Root { get; }
        public TestContextFactory Factory { get; }
        public SqliteApplicationSettingsStore Store { get; }

        public Task WriteLegacyAsync(ApplicationSettings settings) => File.WriteAllTextAsync(
            Path.Combine(Root, "app-settings.json"), System.Text.Json.JsonSerializer.Serialize(settings,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));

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
            var legacy = new LegacyApplicationSettingsImporter(Options.Create(new MediaOptions { StateRoot = root }),
                NullLogger<LegacyApplicationSettingsImporter>.Instance);
            var store = new SqliteApplicationSettingsStore(factory, legacy);
            return new Fixture(root, factory, store);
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
