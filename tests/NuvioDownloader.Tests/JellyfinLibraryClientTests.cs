using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Jellyfin;
using NuvioDownloader.Core.Logging;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Infrastructure.Configuration;
using NuvioDownloader.Infrastructure.Library;

namespace NuvioDownloader.Tests;

public sealed class JellyfinLibraryClientTests
{
    [Fact]
    public async Task SyncAsync_ReplacesRepeatedSnapshotsAndRetainsLastCompleteSnapshotOnInvalidPages()
    {
        var root = Path.Combine(Path.GetTempPath(), "nuvio-jellyfin-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root, "nuvio.db"), Pooling = false
            }.ToString();
            var dbOptions = new DbContextOptionsBuilder<LibraryDbContext>().UseSqlite(connectionString).Options;
            var generations = new CacheGenerationStore(root, "profile", "sources");
            var contexts = new ContextFactory(dbOptions, generations);
            await new LibraryDatabaseInitializer(contexts, Options.Create(new LibraryCheckOptions()),
                NullLogger<LibraryDatabaseInitializer>.Instance).StartAsync(CancellationToken.None);

            var handler = new JellyfinHandler();
            var client = new JellyfinLibraryClient(new TestHttpClientFactory(handler), contexts,
                Options.Create(new JellyfinOptions { BaseUrl = "http://jellyfin.local", ApiKey = "test-only", MediaRoot = Path.Combine(root, "media") }),
                new TestJellyfinConfigurationStore(new("http://jellyfin.local", "test-only"), generations.Current.JellyfinGeneration),
                new TestEventLog(), TimeProvider.System);

            handler.Page = MoviePage("First snapshot");
            Assert.True((await client.SyncAsync()).Succeeded);
            Assert.Equal("MediaBrowser Token=\"test-only\"", handler.AuthorizationHeader);
            Assert.False(handler.UsedLegacyTokenHeader);
            handler.Page = MoviePage("Updated snapshot");
            Assert.True((await client.SyncAsync()).Succeeded);
            Assert.Equal("Updated snapshot", Assert.Single(await client.GetMoviesAsync()).Title);
            Assert.Equal("movie.mkv", Assert.Single(await client.GetMoviesAsync()).RelativePath);
            var image = await client.GetPrimaryImageAsync("41f7a69d-8ac3-4f3d-85f8-85082dc00a01");
            Assert.NotNull(image);
            Assert.Equal("image/jpeg", image.ContentType);
            Assert.Equal(new byte[] { 1, 2, 3 }, image.Content);
            await using (var db = await contexts.CreateDbContextAsync())
            {
                await db.Database.OpenConnectionAsync();
                await using var command = db.Database.GetDbConnection().CreateCommand();
                command.CommandText = "PRAGMA table_info(JellyfinMovies);";
                await using var reader = await command.ExecuteReaderAsync();
                var names = new List<string>();
                while (await reader.ReadAsync()) names.Add(reader.GetString(1));
                Assert.DoesNotContain("ItemPath", names);
                Assert.Contains("RelativePath", names);
            }

            handler.Page = "{\"Items\":[{\"Id\":\"bad\"}],\"TotalRecordCount\":1}";
            var failure = await client.SyncAsync();
            Assert.False(failure.Succeeded);
            Assert.Equal("invalid-library-response", failure.SafeError);
            Assert.Equal("Updated snapshot", Assert.Single(await client.GetMoviesAsync()).Title);

            handler.SystemInfoStatus = HttpStatusCode.Unauthorized;
            var authFailure = await client.TestConnectionAsync();
            Assert.False(authFailure.Succeeded);
            Assert.Equal("api-key-rejected", authFailure.SafeError);
            handler.SystemInfoStatus = HttpStatusCode.OK;

            handler.Page = MoviePage("Updated snapshot");
            var requestsBeforeNotifications = handler.MoviePageRequestCount;
            handler.TargetedNotificationStatus = HttpStatusCode.NotFound;
            await client.NotifyMovieCreatedAsync(Path.Combine(root, "media", "movie.mkv"));
            await client.NotifyMovieCreatedAsync(Path.Combine(root, "media", "movie2.mkv"));
            Assert.Equal(2, handler.TargetedNotificationCount);
            Assert.Equal(1, handler.FullScanCount);
            Assert.Equal(requestsBeforeNotifications + 1, handler.MoviePageRequestCount);
            handler.Page = MoviePage("Updated snapshot");
            Assert.True((await client.ScanAndSyncAsync()).Succeeded);
            Assert.Equal(2, handler.FullScanCount);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LocalDeletionSuppression_SurvivesReloadWhileItemRemainsAndClearsAfterCompleteAbsence()
    {
        var root = Path.Combine(Path.GetTempPath(), "nuvio-jellyfin-suppression-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root, "nuvio.db"), Pooling = false
            }.ToString();
            var dbOptions = new DbContextOptionsBuilder<LibraryDbContext>().UseSqlite(connectionString).Options;
            var generations = new CacheGenerationStore(root, "profile", "sources");
            var contexts = new ContextFactory(dbOptions, generations);
            await new LibraryDatabaseInitializer(contexts, Options.Create(new LibraryCheckOptions()),
                NullLogger<LibraryDatabaseInitializer>.Instance).StartAsync(CancellationToken.None);
            var handler = new JellyfinHandler { Page = MoviePage("Movie") };
            IJellyfinConfigurationStore configuration = new TestJellyfinConfigurationStore(
                new("http://jellyfin.local", "test-only"), generations.Current.JellyfinGeneration);
            JellyfinLibraryClient CreateClient() => new(new TestHttpClientFactory(handler), contexts,
                Options.Create(new JellyfinOptions { BaseUrl = "http://jellyfin.local", ApiKey = "test-only", MediaRoot = Path.Combine(root, "media") }),
                configuration, new TestEventLog(), TimeProvider.System);

            var client = CreateClient();
            Assert.True((await client.SyncAsync()).Succeeded);
            Assert.Single(await client.GetMoviesAsync());
            await client.MarkLocallyDeletedAsync("41f7a69d-8ac3-4f3d-85f8-85082dc00a01");
            await using (var db = await contexts.CreateDbContextAsync())
            {
                await db.Database.OpenConnectionAsync();
                await using var command = db.Database.GetDbConnection().CreateCommand();
                command.CommandText = "SELECT (SELECT COUNT(*) FROM JellyfinMovies WHERE Generation = $generation), (SELECT COUNT(*) FROM JellyfinLocalDeletions WHERE Generation = $generation);";
                command.Parameters.Add(new Microsoft.Data.Sqlite.SqliteParameter("$generation", generations.Current.JellyfinGeneration));
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(1L, reader.GetInt64(0));
                Assert.Equal(1L, reader.GetInt64(1));
            }
            Assert.True(Assert.Single(await CreateClient().GetMoviesAsync()).IsLocallyDeleted);

            Assert.True((await CreateClient().SyncAsync()).Succeeded);
            Assert.True(Assert.Single(await CreateClient().GetMoviesAsync()).IsLocallyDeleted);
            await using (var db = await contexts.CreateDbContextAsync())
            {
                await db.Database.OpenConnectionAsync();
                await using var command = db.Database.GetDbConnection().CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM JellyfinLocalDeletions;";
                Assert.Equal(1L, await command.ExecuteScalarAsync());
            }

            handler.Page = "{\"Items\":[],\"TotalRecordCount\":0}";
            Assert.True((await CreateClient().SyncAsync()).Succeeded);
            Assert.Empty(await CreateClient().GetMoviesAsync());
            await using (var db = await contexts.CreateDbContextAsync())
            {
                await db.Database.OpenConnectionAsync();
                await using var command = db.Database.GetDbConnection().CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM JellyfinLocalDeletions;";
                Assert.Equal(0L, await command.ExecuteScalarAsync());
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class TestJellyfinConfigurationStore(JellyfinServerConfiguration? configuration, string generation) : IJellyfinConfigurationStore
    {
        public Task<JellyfinConfigurationSnapshot> GetActiveAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new JellyfinConfigurationSnapshot(configuration, generation, true, false));
        public Task<JellyfinConfigurationStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new JellyfinConfigurationStatus(configuration is not null, true, false, true, false));
        public Task SaveAsync(JellyfinServerConfiguration value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ImportLegacyAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ClearAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class TestEventLog : IApplicationEventLog
    {
        public Task WriteAsync(string severity, string code, string message, string? contentId = null, string? movieTitle = null,
            string? correlationId = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<NuvioDownloader.Core.Logging.ApplicationEvent>> ReadRecentAsync(int count = 200,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<NuvioDownloader.Core.Logging.ApplicationEvent>>([]);
    }

    private static string MoviePage(string title, string path = "/media/movies/movie.mkv") => $$"""
        {"Items":[{"Id":"41f7a69d-8ac3-4f3d-85f8-85082dc00a01","Name":"{{title}}","LocationType":"FileSystem","IsVirtualItem":false,"ProviderIds":{"Imdb":"tt1234567"},"ProductionYear":2020,"DateCreated":"2026-11-15T12:00:00Z","Path":{{System.Text.Json.JsonSerializer.Serialize(path)}}}],"TotalRecordCount":1}
        """;

    private sealed class JellyfinHandler : HttpMessageHandler
    {
        public string Page { get; set; } = MoviePage("initial");
        public HttpStatusCode TargetedNotificationStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode SystemInfoStatus { get; set; } = HttpStatusCode.OK;
        public int TargetedNotificationCount { get; private set; }
        public int FullScanCount { get; private set; }
        public int MoviePageRequestCount { get; private set; }
        public string? AuthorizationHeader { get; private set; }
        public bool UsedLegacyTokenHeader { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            AuthorizationHeader = request.Headers.Authorization?.ToString();
            UsedLegacyTokenHeader |= request.Headers.Contains("X-Emby-Token");
            var path = request.RequestUri?.AbsolutePath;
            if (path == "/Library/Media/Updated") TargetedNotificationCount++;
            if (path == "/Library/Refresh") FullScanCount++;
            if (path == "/Items" && request.RequestUri?.Query.Contains("includeItemTypes=Movie", StringComparison.Ordinal) == true) MoviePageRequestCount++;
            if (path == "/Items/41f7a69d-8ac3-4f3d-85f8-85082dc00a01/Images/Primary")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg") } }
                });
            var body = path == "/System/Info" || path == "/Library/Media/Updated" || path == "/Library/Refresh" ? "{}" : Page;
            var status = path == "/Library/Media/Updated" ? TargetedNotificationStatus
                : path == "/System/Info" ? SystemInfoStatus : HttpStatusCode.OK;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class TestHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class ContextFactory(DbContextOptions<LibraryDbContext> options, CacheGenerationStore generations)
        : IDbContextFactory<LibraryDbContext>
    {
        public LibraryDbContext CreateDbContext() => new(options, generations);
        public Task<LibraryDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }
}
