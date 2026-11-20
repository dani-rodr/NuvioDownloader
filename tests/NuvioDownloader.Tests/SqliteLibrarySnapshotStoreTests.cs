using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Logging;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Infrastructure.Library;
using NuvioDownloader.Infrastructure.Maintenance;
using NuvioDownloader.Infrastructure.Configuration;

namespace NuvioDownloader.Tests;

public sealed class SqliteLibrarySnapshotStoreTests
{
    [Fact]
    public async Task RunCheckAsync_PreservesMetahubPostersBuildsMissingPosterFallbackAndRejectsUntrustedHosts()
    {
        await using var database = await TestDatabase.CreateAsync();
        var metahub = Movie("tt-poster", "Metahub", "https://images.metahub.space/poster/small/tt1234567/img");
        var untrusted = Movie("tt-untrusted", "Untrusted", "https://evil.example/poster/small/tt1234567/img");
        var missing = Movie("tt7339826", "Maquia: When the Promised Flower Blooms");
        var store = database.CreateStore(new FakeNuvio(Movies(metahub, untrusted, missing)));

        await store.RunCheckAsync("startup");

        var movies = await store.GetSnapshotAsync();
        Assert.Equal(metahub.PosterUrl, Assert.Single(movies.Movies, movie => movie.ContentId == metahub.ContentId).PosterUrl);
        Assert.Null(Assert.Single(movies.Movies, movie => movie.ContentId == untrusted.ContentId).PosterUrl);
        Assert.Equal("https://images.metahub.space/poster/small/tt7339826/img",
            Assert.Single(movies.Movies, movie => movie.ContentId == missing.ContentId).PosterUrl);
    }

    [Fact]
    public async Task RunCheckAsync_UsesBaselineAndAtomicallyAppliesMembership()
    {
        await using var database = await TestDatabase.CreateAsync();
        var first = Movie("tt-one", "One");
        var second = Movie("tt-two", "Two");
        var nuvio = new FakeNuvio(Movies(first), Movies(first, second), Movies(second));
        var store = database.CreateStore(nuvio);

        var baseline = await store.RunCheckAsync("startup");
        Assert.True(baseline.HasSuccessfulSnapshot);
        await store.RunCheckAsync("scheduled");
        await store.RunCheckAsync("scheduled");

        var snapshot = await store.GetSnapshotAsync();
        Assert.Equal([second], snapshot.Movies.Select(movie => movie with { FirstSeenAt = null }));
    }

    [Fact]
    public async Task RunCheckAsync_UsesStoredDetailsOnlyForFetchedMoviesWithMissingMetadata()
    {
        await using var database = await TestDatabase.CreateAsync();
        var retained = new SavedMovie("id-retained", "tt-retained", "Stored title", "2020",
            new DateTimeOffset(2020, 1, 2, 0, 0, 0, TimeSpan.Zero),
            "https://image.tmdb.org/t/p/w500/poster.jpg", "Stored description");
        var removed = Movie("tt-removed", "Removed title");
        var nuvio = new FakeNuvio(Movies(retained, removed), Movies(
            new SavedMovie("tt-retained", "tt-retained", "tt-retained", string.Empty, DateTimeOffset.UnixEpoch, null, null),
            Movie("tt-added", "Added title")));
        var store = database.CreateStore(nuvio);

        await store.RunCheckAsync("startup");
        await store.RunCheckAsync("manual");

        var movies = (await store.GetSnapshotAsync()).Movies;
        var restored = Assert.Single(movies, movie => movie.ContentId == retained.ContentId);
        Assert.Equal(retained.Title, restored.Title);
        Assert.Equal(retained.ReleaseInfo, restored.ReleaseInfo);
        Assert.Equal(retained.AddedAt, restored.AddedAt);
        Assert.Equal(retained.PosterUrl, restored.PosterUrl);
        Assert.Equal(retained.Description, restored.Description);
        Assert.Contains(movies, movie => movie.ContentId == "tt-added");
        Assert.DoesNotContain(movies, movie => movie.ContentId == removed.ContentId);
    }

    [Fact]
    public async Task RunCheckAsync_DeduplicatesRepeatedMovieRecordsAndRecoversOnNextManualCheck()
    {
        await using var database = await TestDatabase.CreateAsync();
        var nuvio = new FakeNuvio(new InvalidOperationException("first attempt failed"), Movies(
            new SavedMovie("tt-duplicate", "tt-duplicate", "tt-duplicate", string.Empty, DateTimeOffset.UnixEpoch, null, null),
            Movie("tt-duplicate", "Recovered title")));
        var store = database.CreateStore(nuvio);

        var failed = await store.RunCheckAsync("startup");
        var recovered = await store.RunCheckAsync("manual");

        Assert.Equal("library-check-failed", failed.SafeError);
        Assert.Null(recovered.SafeError);
        Assert.Equal(1, recovered.MovieCount);
        Assert.Equal("Recovered title", Assert.Single((await store.GetSnapshotAsync()).Movies).Title);
        Assert.False((await store.GetStatusAsync()).IsChecking);
    }

    [Fact]
    public async Task NuvioProfileSelection_IsSavedInSqliteAndRotatesTheLibraryScopeWithoutRestart()
    {
        await using var database = await TestDatabase.CreateAsync();
        var selection = database.CreateProfileSelectionStore();
        var initialGeneration = database.Generations.Current.ProfileGeneration;

        await selection.SetSelectedProfileIndexAsync(1);

        Assert.Equal(1, await selection.GetSelectedProfileIndexAsync());
        Assert.NotEqual(initialGeneration, database.Generations.Current.ProfileGeneration);
        var generationAfterChange = database.Generations.Current.ProfileGeneration;
        await selection.SetSelectedProfileIndexAsync(1);
        Assert.Equal(generationAfterChange, database.Generations.Current.ProfileGeneration);
    }

    [Fact]
    public async Task AdmitSavedMovieAsync_RequiresMembershipInCurrentCompleteSnapshot()
    {
        await using var database = await TestDatabase.CreateAsync();
        var movie = Movie("tt-admit", "Admit Movie");
        var store = database.CreateStore(new FakeNuvio(Movies(movie), Movies()));
        await store.RunCheckAsync("startup");
        var admitted = false;
        await store.AdmitSavedMovieAsync(movie.ContentId, _ =>
        {
            admitted = true;
            return Task.CompletedTask;
        });
        Assert.True(admitted);

        await store.RunCheckAsync("scheduled");
        admitted = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdmitSavedMovieAsync(movie.ContentId, _ =>
        {
            admitted = true;
            return Task.CompletedTask;
        }));
        Assert.False(admitted);
    }

    [Fact]
    public async Task RunCheckAsync_FailedFetchPreservesLastSuccessfulSnapshot()
    {
        await using var database = await TestDatabase.CreateAsync();
        var movie = Movie("tt-safe", "Safe");
        var nuvio = new FakeNuvio(Movies(movie), new HttpRequestException("synthetic failure"));
        var events = new RecordingEventLog();
        var store = database.CreateStore(nuvio, events);

        await store.RunCheckAsync("startup");
        var result = await store.RunCheckAsync("scheduled");

        var snapshot = await store.GetSnapshotAsync();
        Assert.Contains(snapshot.Movies, item => item.ContentId == movie.ContentId);
        Assert.True(result.HasSuccessfulSnapshot);
        Assert.Equal("remote-request-failed", result.SafeError);
        var failureEvent = Assert.Single(events.Events, item => item.Code == "library.check_failed");
        Assert.Contains("fetch", failureEvent.Message, StringComparison.Ordinal);
        Assert.Contains("HttpRequestException", failureEvent.Message, StringComparison.Ordinal);
        Assert.Matches("^[0-9a-f]{32}$", failureEvent.CorrelationId!);
    }

    [Fact]
    public async Task RunCheckAsync_ManualRetryImmediatelyStartsANewAttemptAfterFailure()
    {
        await using var database = await TestDatabase.CreateAsync();
        var movie = Movie("tt-retry", "Retry Movie");
        var nuvio = new FakeNuvio(Movies(movie), new HttpRequestException("synthetic failure"), Movies(movie));
        var store = database.CreateStore(nuvio);

        await store.RunCheckAsync("startup");
        var failed = await store.RunCheckAsync("scheduled");
        var recovered = await store.RunCheckAsync("manual");

        Assert.Equal("remote-request-failed", failed.SafeError);
        Assert.True(recovered.HasSuccessfulSnapshot);
        Assert.Null(recovered.SafeError);
        Assert.Equal(3, nuvio.CallCount);
        Assert.Contains((await store.GetSnapshotAsync()).Movies, item => item.ContentId == movie.ContentId);
    }

    [Fact]
    public async Task RunCheckAsync_TimeoutCompletesAttemptAndAllowsRecoveryRetry()
    {
        await using var database = await TestDatabase.CreateAsync();
        var movie = Movie("tt-timeout-retry", "Timeout Retry Movie");
        var neverCompletes = new TaskCompletionSource<IReadOnlyList<SavedMovie>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nuvio = new FakeNuvio(neverCompletes.Task, Movies(movie));
        var store = database.CreateStore(nuvio, checkTimeout: TimeSpan.FromSeconds(2));

        var timedOut = await store.RunCheckAsync("startup");
        var recovered = await store.RunCheckAsync("manual");

        Assert.Equal("library-check-timeout", timedOut.SafeError);
        Assert.False((await store.GetStatusAsync()).IsChecking);
        Assert.True(recovered.HasSuccessfulSnapshot);
        Assert.Null(recovered.SafeError);
        Assert.Equal(2, nuvio.CallCount);
    }

    [Fact]
    public async Task SourceSizeEstimates_PersistOnlySafeSummaryAndExpire()
    {
        await using var database = await TestDatabase.CreateAsync();
        var store = new SqliteSourceSizeEstimateStore(database.Factory, database.Generations, Options.Create(new MediaOptions()), TimeProvider.System);
        var now = DateTimeOffset.UtcNow;
        var estimate = new SourceSizeEstimate("tt-size", 1_234, true, now, now.AddMinutes(5));

        var context = store.CaptureContext();
        await store.SaveAsync(estimate, context);

        Assert.Equal(estimate, await store.GetFreshAsync("tt-size", context));
        Assert.Contains("tt-size", await store.GetFreshBatchAsync(["tt-size", "tt-missing"]));
        await store.SaveAsync(estimate with { CheckedAt = now.AddMinutes(-10), ExpiresAt = now.AddMinutes(-5) }, context);
        Assert.Null(await store.GetFreshAsync("tt-size", context));
    }

    [Fact]
    public async Task SourceSizeEstimates_AreIsolatedByOpaqueGenerations()
    {
        await using var database = await TestDatabase.CreateAsync();
        var defaultStore = new SqliteSourceSizeEstimateStore(database.Factory, database.Generations, Options.Create(new MediaOptions()), TimeProvider.System);
        var now = DateTimeOffset.UtcNow;
        var context = defaultStore.CaptureContext();
        await defaultStore.SaveAsync(new SourceSizeEstimate("tt-scoped", 500, true, now, now.AddMinutes(5)), context);

        Assert.NotNull(await defaultStore.GetFreshAsync("tt-scoped", context));
        database.Generations.Rotate(library: true, sources: true);
        var rotatedContext = defaultStore.CaptureContext();
        Assert.Null(await defaultStore.GetFreshAsync("tt-scoped", context));
        Assert.Null(await defaultStore.GetFreshAsync("tt-scoped", rotatedContext));
    }

    [Fact]
    public async Task SourceSizeEstimates_ExpireAtFiveMinutesAndRejectUnsupportedSizes()
    {
        await using var database = await TestDatabase.CreateAsync();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero));
        var store = new SqliteSourceSizeEstimateStore(database.Factory, database.Generations, Options.Create(new MediaOptions()), clock);
        var context = store.CaptureContext();
        var checkedAt = clock.GetUtcNow();
        await store.SaveAsync(new SourceSizeEstimate("tt-expiry", 1_000, true, checkedAt, checkedAt.AddMinutes(5)), context);

        clock.Advance(TimeSpan.FromMinutes(4).Add(TimeSpan.FromSeconds(59)));
        Assert.NotNull(await store.GetFreshAsync("tt-expiry", context));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(await store.GetFreshAsync("tt-expiry", context));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(
            new SourceSizeEstimate("tt-too-large", 100L * 1024 * 1024 * 1024 + 1, true, checkedAt, checkedAt.AddMinutes(5)), context));
    }

    [Fact]
    public async Task InitialSourceChecks_PersistTerminalStatesBeyondEstimateExpiryAndAreContextScoped()
    {
        await using var database = await TestDatabase.CreateAsync();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero));
        var store = new SqliteSourceSizeEstimateStore(database.Factory, database.Generations, Options.Create(new MediaOptions()), clock);
        var context = store.CaptureContext();
        var check = new InitialSourceCheck("tt-initial", InitialSourceCheckStatus.Available, 2048, clock.GetUtcNow());

        await store.SaveInitialCheckAsync(check, context);
        clock.Advance(TimeSpan.FromDays(10));

        var restored = await store.GetInitialChecksAsync(["tt-initial"], context);
        Assert.Equal(check, restored["tt-initial"]);
        database.Generations.Rotate(library: false, sources: true);
        Assert.Empty(await store.GetInitialChecksAsync(["tt-initial"], store.CaptureContext()));
    }

    [Fact]
    public async Task InitialSourceChecks_PersistRetryCountAndBackoffDeadline()
    {
        await using var database = await TestDatabase.CreateAsync();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero));
        var store = new SqliteSourceSizeEstimateStore(database.Factory, database.Generations, Options.Create(new MediaOptions()), clock);
        var context = store.CaptureContext();
        await store.SaveInitialCheckAsync(new InitialSourceCheck("tt-retry", InitialSourceCheckStatus.NoSources, null, clock.GetUtcNow()), context);

        var restored = (await store.GetInitialChecksAsync(["tt-retry"], context))["tt-retry"];

        Assert.Equal(1, restored.RetryCount);
        Assert.Equal(clock.GetUtcNow().AddMinutes(5), restored.NextRetryAt);
    }

    [Fact]
    public async Task Initializer_RejectsNewerDatabaseSchemaWithoutRecreatingIt()
    {
        var directory = Path.Combine(Path.GetTempPath(), "nuvio-sqlite-version-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "nuvio.db"),
                Pooling = false
            }.ToString();
            await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA user_version = 4;";
                await command.ExecuteNonQueryAsync();
            }
            var options = new DbContextOptionsBuilder<LibraryDbContext>().UseSqlite(connectionString).Options;
            var generations = new CacheGenerationStore(directory, "profile-test", "sources-test");
            var factory = new TestContextFactory(options, generations);
            var initializer = new LibraryDatabaseInitializer(factory, Options.Create(new LibraryCheckOptions()), NullLogger<LibraryDatabaseInitializer>.Instance);

            await Assert.ThrowsAsync<InvalidOperationException>(() => initializer.StartAsync(CancellationToken.None));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Initializer_RejectsUnknownUnversionedSchemaWithoutModifyingIt()
    {
        var directory = Path.Combine(Path.GetTempPath(), "nuvio-sqlite-unknown-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "nuvio.db"), Pooling = false
            }.ToString();
            await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE UnrecognizedData(Value TEXT NOT NULL); INSERT INTO UnrecognizedData(Value) VALUES ('preserve-me');";
                await command.ExecuteNonQueryAsync();
            }
            var generations = new CacheGenerationStore(directory, "profile-test", "sources-test");
            var options = new DbContextOptionsBuilder<LibraryDbContext>().UseSqlite(connectionString).Options;
            var initializer = new LibraryDatabaseInitializer(new TestContextFactory(options, generations),
                Options.Create(new LibraryCheckOptions()), NullLogger<LibraryDatabaseInitializer>.Instance);

            await Assert.ThrowsAsync<InvalidOperationException>(() => initializer.StartAsync(CancellationToken.None));
            await using var verify = new Microsoft.Data.Sqlite.SqliteConnection(connectionString);
            await verify.OpenAsync();
            await using var verifyCommand = verify.CreateCommand();
            verifyCommand.CommandText = "SELECT Value FROM UnrecognizedData;";
            Assert.Equal("preserve-me", await verifyCommand.ExecuteScalarAsync());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Initializer_AdoptsSupportedVersionOneScaffoldAndPreservesSuccessfulBaseline()
    {
        var directory = Path.Combine(Path.GetTempPath(), "nuvio-sqlite-adoption-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "nuvio.db"), Pooling = false
            }.ToString();
            var generations = new CacheGenerationStore(directory, "profile-test", "sources-test");
            var options = new DbContextOptionsBuilder<LibraryDbContext>().UseSqlite(connectionString).Options;
            var factory = new TestContextFactory(options, generations);
            await using (var db = await factory.CreateDbContextAsync())
            {
                await db.Database.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>()
                    .MigrateAsync("20261115000100_InitialCacheSchema");
                await using var command = db.Database.GetDbConnection().CreateCommand();
                command.CommandText = """
                    INSERT INTO LibraryChecks(Trigger, ProfileGeneration, Outcome, StartedAt, CompletedAt, MovieCount, SafeError, IsBaseline)
                    VALUES ('startup', $profile, 'success', $time, $time, 0, NULL, 1);
                    DROP TABLE __EFMigrationsHistory;
                    """;
                command.Parameters.Add(new Microsoft.Data.Sqlite.SqliteParameter("$time", DateTimeOffset.UtcNow.UtcTicks));
                command.Parameters.Add(new Microsoft.Data.Sqlite.SqliteParameter("$profile", generations.Current.ProfileGeneration));
                await db.Database.OpenConnectionAsync();
                await command.ExecuteNonQueryAsync();
                await db.Database.CloseConnectionAsync();
            }

            var initializer = new LibraryDatabaseInitializer(factory, Options.Create(new LibraryCheckOptions()), NullLogger<LibraryDatabaseInitializer>.Instance);
            await initializer.StartAsync(CancellationToken.None);
            var store = new SqliteLibrarySnapshotStore(factory, new FakeNuvio(Movies()), new MaintenanceGate(), generations,
                new TestApplicationLifetime(), NullLogger<SqliteLibrarySnapshotStore>.Instance);
            var status = await store.GetStatusAsync();
            Assert.True(status.HasSuccessfulSnapshot);
            Assert.Equal(0, status.MovieCount);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Initializer_MigratesExistingVersionTwoDatabaseToAdditiveStateTablesWithoutChangingCompatibilityVersion()
    {
        var directory = Path.Combine(Path.GetTempPath(), "nuvio-sqlite-v2-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "nuvio.db"), Pooling = false
            }.ToString();
            var generations = new CacheGenerationStore(directory, "profile-v2", "sources-v2");
            var options = new DbContextOptionsBuilder<LibraryDbContext>().UseSqlite(connectionString).Options;
            var factory = new TestContextFactory(options, generations);
            await using (var db = await factory.CreateDbContextAsync())
            {
                await db.Database.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>()
                    .MigrateAsync("20261115000200_DurableLibraryProfileState");
            }

            var initializer = new LibraryDatabaseInitializer(factory, Options.Create(new LibraryCheckOptions()), NullLogger<LibraryDatabaseInitializer>.Instance);
            await initializer.StartAsync(CancellationToken.None);
            await using var verify = new Microsoft.Data.Sqlite.SqliteConnection(connectionString);
            await verify.OpenAsync();
            await using var command = verify.CreateCommand();
            command.CommandText = "PRAGMA user_version;";
            Assert.Equal(3L, (long)(await command.ExecuteScalarAsync())!);
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'InitialSourceChecks';";
            Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('ApplicationSettings', 'ManagedMovieRegistry', 'DownloadRecovery', 'ApplicationEvents', 'UpdateOperations', 'LegacyStateImports');";
            Assert.Equal(6L, (long)(await command.ExecuteScalarAsync())!);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task OnlineBackup_RestoresValidDatabaseIntoAnIsolatedDirectory()
    {
        await using var database = await TestDatabase.CreateAsync();
        var store = new SqliteLibrarySnapshotStore(database.Factory, new FakeNuvio(Movies(Movie("tt-backup", "Backup Movie"))),
            new MaintenanceGate(), database.Generations, new TestApplicationLifetime(), NullLogger<SqliteLibrarySnapshotStore>.Instance);
        await store.RunCheckAsync("startup");
        var estimateStore = new SqliteSourceSizeEstimateStore(database.Factory, database.Generations,
            Options.Create(new MediaOptions()), TimeProvider.System);
        var estimateContext = estimateStore.CaptureContext();
        var checkedAt = DateTimeOffset.UtcNow;
        await estimateStore.SaveAsync(new SourceSizeEstimate("tt-backup", 1234, true, checkedAt, checkedAt.AddMinutes(5)), estimateContext);
        var backupDirectory = Path.Combine(Path.GetTempPath(), "nuvio-sqlite-backup-" + Guid.NewGuid().ToString("N"));
        var restoreDirectory = Path.Combine(Path.GetTempPath(), "nuvio-sqlite-restore-" + Guid.NewGuid().ToString("N"));
        var backupPath = Path.Combine(backupDirectory, "nuvio.db");
        try
        {
            await SqliteOnlineBackup.CreateAsync(database.DatabasePath, backupDirectory, "nuvio.db");
            await SqliteOnlineBackup.RestoreAndValidateAsync(backupPath, Path.Combine(restoreDirectory, "nuvio.db"));
            var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(restoreDirectory, "nuvio.db"), Pooling = false
            }.ToString();
            await using (var restored = new Microsoft.Data.Sqlite.SqliteConnection(connectionString))
            {
                await restored.OpenAsync();
                await using var command = restored.CreateCommand();
                command.CommandText = "SELECT (SELECT COUNT(*) FROM LibraryMovies WHERE ContentId = 'tt-backup') + (SELECT COUNT(*) FROM SourceSizeEstimates WHERE ContentId = 'tt-backup');";
                Assert.Equal(2L, (long)(await command.ExecuteScalarAsync())!);
            }
        }
        finally
        {
            if (Directory.Exists(backupDirectory)) Directory.Delete(backupDirectory, recursive: true);
            if (Directory.Exists(restoreDirectory)) Directory.Delete(restoreDirectory, recursive: true);
        }
    }

    private static SavedMovie Movie(string contentId, string title, string? posterUrl = null) =>
        new(contentId, contentId, title, "2026", DateTimeOffset.UtcNow, posterUrl, null);

    private static IReadOnlyList<SavedMovie> Movies(params SavedMovie[] movies) => movies;

    private sealed class FakeNuvio(params object[] responses) : INuvioLibraryClient
    {
        private int _index;
        public int CallCount => Volatile.Read(ref _index);

        public async Task<IReadOnlyList<SavedMovie>> GetSavedMoviesAsync(CancellationToken cancellationToken = default)
        {
            var response = responses[Math.Min(Interlocked.Increment(ref _index) - 1, responses.Length - 1)];
            return response switch
            {
                Exception exception => throw exception,
                Task<IReadOnlyList<SavedMovie>> task => await task.WaitAsync(cancellationToken),
                IReadOnlyList<SavedMovie> movies => movies,
                _ => throw new InvalidOperationException("Unsupported fake Nuvio response.")
            };
        }
    }

    private sealed class TestDatabase(string directory, CacheGenerationStore generations, IDbContextFactory<LibraryDbContext> factory) : IAsyncDisposable
    {
        public IDbContextFactory<LibraryDbContext> Factory => factory;
        public CacheGenerationStore Generations => generations;
        public string DatabasePath => Path.Combine(directory, "nuvio.db");

        public static async Task<TestDatabase> CreateAsync()
        {
            var directory = Path.Combine(Path.GetTempPath(), "nuvio-sqlite-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "nuvio.db"),
                DefaultTimeout = 5,
                Pooling = false
            }.ToString();
            var options = new DbContextOptionsBuilder<LibraryDbContext>()
                .UseSqlite(connectionString)
                .Options;
            var generations = new CacheGenerationStore(directory, "profile-test", "sources-test");
            var factory = new TestContextFactory(options, generations);
            var initializer = new LibraryDatabaseInitializer(factory, Options.Create(new LibraryCheckOptions()), NullLogger<LibraryDatabaseInitializer>.Instance);
            await initializer.StartAsync(CancellationToken.None);
            return new TestDatabase(directory, generations, factory);
        }

        private readonly LibraryProfileSelectionGate _profileGate = new();

        public SqliteNuvioProfileSelectionStore CreateProfileSelectionStore() => new(
            factory,
            Options.Create(new NuvioDownloader.Infrastructure.Configuration.NuvioOptions()),
            generations,
            _profileGate);

        public SqliteLibrarySnapshotStore CreateStore(INuvioLibraryClient nuvio, IApplicationEventLog? eventLog = null,
            TimeSpan? checkTimeout = null) => new(
            factory,
            nuvio,
            new MaintenanceGate(),
            generations,
            new TestApplicationLifetime(),
            NullLogger<SqliteLibrarySnapshotStore>.Instance,
            eventLog,
            checkTimeout,
            _profileGate);

        public ValueTask DisposeAsync()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingEventLog : IApplicationEventLog
    {
        public List<ApplicationEvent> Events { get; } = [];
        public Task WriteAsync(string severity, string code, string message, string? contentId = null,
            string? movieTitle = null, string? correlationId = null, CancellationToken cancellationToken = default)
        {
            Events.Add(new ApplicationEvent(DateTimeOffset.UtcNow, severity, code, message, contentId, movieTitle, correlationId));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ApplicationEvent>> ReadRecentAsync(int count = 200, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ApplicationEvent>>(Events.Take(count).ToArray());
    }

    private sealed class TestContextFactory(DbContextOptions<LibraryDbContext> options, CacheGenerationStore generations) : IDbContextFactory<LibraryDbContext>
    {
        public LibraryDbContext CreateDbContext() => new(options, generations);
        public Task<LibraryDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private sealed class TestApplicationLifetime : Microsoft.Extensions.Hosting.IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now = _now.Add(duration);
    }
}
