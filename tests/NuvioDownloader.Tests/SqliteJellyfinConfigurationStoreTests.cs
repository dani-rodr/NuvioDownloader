using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Jellyfin;
using NuvioDownloader.Infrastructure.Configuration;
using NuvioDownloader.Infrastructure.Library;

namespace NuvioDownloader.Tests;

public sealed class SqliteJellyfinConfigurationStoreTests
{
    [Fact]
    public async Task ImportEncryptsConfigurationAndClearDoesNotRestoreLegacyValues()
    {
        var root = Path.Combine(Path.GetTempPath(), "nuvio-jellyfin-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root, "nuvio.db"), Pooling = false
            }.ToString();
            var options = new DbContextOptionsBuilder<LibraryDbContext>().UseSqlite(connectionString).Options;
            var generations = new CacheGenerationStore(root, "profile", "sources");
            var contexts = new TestContextFactory(options, generations);
            await new LibraryDatabaseInitializer(contexts, Options.Create(new LibraryCheckOptions()),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryDatabaseInitializer>.Instance)
                .StartAsync(CancellationToken.None);
            var legacy = Options.Create(new JellyfinOptions { BaseUrl = "http://jellyfin.local", ApiKey = "do-not-store-plaintext" });
            var provider = DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(root, "keys")));
            var store = new SqliteJellyfinConfigurationStore(contexts, provider, legacy, generations, TimeProvider.System);

            Assert.Equal("do-not-store-plaintext", (await store.GetActiveAsync()).Configuration?.ApiKey);
            await store.ImportLegacyAsync();
            Assert.True((await store.GetStatusAsync()).DatabaseConfigured);
            Assert.True((await store.GetActiveAsync()).LegacyImportCompleted);

            await using (var db = await contexts.CreateDbContextAsync())
            {
                await db.Database.OpenConnectionAsync();
                await using var command = db.Database.GetDbConnection().CreateCommand();
                command.CommandText = "SELECT EncryptedPayload FROM JellyfinConfiguration WHERE Id = 1";
                var bytes = (byte[]) (await command.ExecuteScalarAsync())!;
                Assert.DoesNotContain(System.Text.Encoding.UTF8.GetString(bytes), "do-not-store-plaintext", StringComparison.Ordinal);
            }

            await store.ClearAsync();
            var cleared = await store.GetActiveAsync();
            Assert.Null(cleared.Configuration);
            Assert.True(cleared.LegacyImportCompleted);
            Assert.False((await store.GetStatusAsync()).LegacyConfigurationAvailable);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ValidateRejectsUrlCredentialsAndNonRootPaths()
    {
        Assert.Throws<ArgumentException>(() => SqliteJellyfinConfigurationStore.Validate(
            new JellyfinServerConfiguration("http://user:pass@jellyfin.local", "key")));
        Assert.Throws<ArgumentException>(() => SqliteJellyfinConfigurationStore.Validate(
            new JellyfinServerConfiguration("http://jellyfin.local/proxy", "key")));
    }

    private sealed class TestContextFactory(DbContextOptions<LibraryDbContext> options, CacheGenerationStore generations)
        : IDbContextFactory<LibraryDbContext>
    {
        public LibraryDbContext CreateDbContext() => new(options, generations);
        public Task<LibraryDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }
}
