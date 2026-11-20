using System.Net;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Core.Logging;
using NuvioDownloader.Core.Storage;
using NuvioDownloader.Infrastructure.Configuration;
using NuvioDownloader.Infrastructure.Downloads;
using NuvioDownloader.Infrastructure.Maintenance;
using NuvioDownloader.Infrastructure.Library;

namespace NuvioDownloader.Tests;

public sealed class DownloadCoordinatorTests
{
    [Fact]
    public async Task SearchFailureAndNoSources_AreRecordedAsDifferentTerminalEvents()
    {
        var root = CreateTestRoot();
        try
        {
            var failedLog = new FakeEventLog();
            var failedCoordinator = CreateCoordinator(new FakeStorage(root),
                new StubHandler(_ => throw new InvalidOperationException("No transfer expected")), 4,
                sourceResult: new SourceSearchResult([], 2), eventLog: failedLog);
            await RunJobAsync(failedCoordinator);
            Assert.Contains(failedLog.Events, item => item.Code == "source.search_failed" && item.Severity == "Error");

            var noSourcesLog = new FakeEventLog();
            var noSourcesCoordinator = CreateCoordinator(new FakeStorage(root),
                new StubHandler(_ => throw new InvalidOperationException("No transfer expected")), 4,
                sourceResult: new SourceSearchResult([], 0), eventLog: noSourcesLog);
            await RunJobAsync(noSourcesCoordinator);
            Assert.Contains(noSourcesLog.Events, item => item.Code == "source.no_cached_candidates" && item.Severity == "Information");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SearchAuthenticationFailure_ExplainsConfigurationProblemWithoutLoggingCredentials()
    {
        var root = CreateTestRoot();
        try
        {
            var eventLog = new FakeEventLog();
            var coordinator = CreateCoordinator(new FakeStorage(root),
                new StubHandler(_ => throw new InvalidOperationException("No transfer expected")), 4,
                eventLog: eventLog,
                sourceException: new HttpRequestException("synthetic", null, HttpStatusCode.Unauthorized));

            await RunJobAsync(coordinator);

            var job = Assert.Single(coordinator.GetJobs());
            Assert.Contains("rejected the configured credentials", job.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(eventLog.Events, item => item.Code == "source.search_request_failed"
                && item.Message.Contains("HTTP", StringComparison.OrdinalIgnoreCase) == false
                && item.Message.Contains("credentials", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(eventLog.Events, item => item.Message.Contains("synthetic", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadCandidateAsync_RejectsHtmlBeforePublication()
    {
        var root = CreateTestRoot();
        try
        {
            var storage = new FakeStorage(root);
            var coordinator = CreateCoordinator(storage, new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html>not a movie</html>", System.Text.Encoding.UTF8, "text/html")
            }), sizeBytes: 24);

            await RunJobAsync(coordinator);

            var job = Assert.Single(coordinator.GetJobs());
            Assert.Equal(DownloadStatus.Failed, job.Status);
            Assert.False(storage.Published);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadCandidateAsync_PublishesWithoutLocalVideoValidation()
    {
        var root = CreateTestRoot();
        try
        {
            var storage = new FakeStorage(root);
            var coordinator = CreateCoordinator(storage, new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3, 4])
            }), sizeBytes: 4);

            await RunJobAsync(coordinator);

            Assert.Equal(DownloadStatus.Completed, Assert.Single(coordinator.GetJobs()).Status);
            Assert.True(storage.Published);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task QueueAsync_RejectsAdvertisedSizeAboveConfiguredMaximum()
    {
        var root = CreateTestRoot();
        try
        {
            var storage = new FakeStorage(root);
            var handler = new StubHandler(_ => throw new InvalidOperationException("HTTP request should not be sent"));
            var coordinator = CreateCoordinator(storage, handler, sizeBytes: 101, maximumBytes: 100);

            await RunJobAsync(coordinator);

            var job = Assert.Single(coordinator.GetJobs());
            Assert.Equal(DownloadStatus.Failed, job.Status);
            Assert.False(storage.Published);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task QueueAutomatically_EvictsOnlyOldestAutomaticMovieWhenSpaceIsNeeded()
    {
        var root = CreateTestRoot();
        try
        {
            var oldest = new ManagedMovieFile("tt0000001", "Oldest", "oldest.mkv", Path.Combine(root, "oldest.mkv"), 8,
                DateTimeOffset.UtcNow.AddDays(-1), DateTime.UtcNow, IsAutomaticallyManaged: true, NuvioAddedAt: DateTimeOffset.UtcNow.AddDays(-30));
            var manual = new ManagedMovieFile("tt0000002", "Manual", "manual.mkv", Path.Combine(root, "manual.mkv"), 100,
                DateTimeOffset.UtcNow.AddDays(-3), DateTime.UtcNow);
            var newer = new ManagedMovieFile("tt0000003", "Newer", "newer.mkv", Path.Combine(root, "newer.mkv"), 8,
                DateTimeOffset.UtcNow.AddDays(-1), DateTime.UtcNow, IsAutomaticallyManaged: true, NuvioAddedAt: DateTimeOffset.UtcNow.AddDays(-2));
            var storage = new FakeStorage(root) { Files = [newer, manual, oldest], AvailableBytes = 0 };
            var coordinator = CreateCoordinator(storage, new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3, 4])
            }), sizeBytes: 4);
            await coordinator.StartAsync(CancellationToken.None);
            await coordinator.WaitForRecoveryAsync();
            await coordinator.QueueAutomaticallyAsync(new SavedMovie("row", "tt1234567", "New download", "2026", DateTimeOffset.UtcNow, null, null));
            await WaitForTerminalJobAsync(coordinator);

            Assert.Equal(DownloadStatus.Completed, Assert.Single(coordinator.GetJobs()).Status);
            Assert.Equal([oldest.ContentId], storage.DeletedContentIds);
            Assert.Contains(manual, storage.Files);
            Assert.Contains(newer, storage.Files);
            await coordinator.StopAsync(CancellationToken.None);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task MaintenancePause_PersistsJobAndRestartsItAfterProcessRestart()
    {
        var root = CreateTestRoot();
        var movie = new SavedMovie("row", "tt1234567", "Test Movie", "2026", DateTimeOffset.UtcNow, "https://poster.example/p.jpg", "description");
        try
        {
            var storage = new FakeStorage(root);
            var gate = new MaintenanceGate();
            var firstHandler = new PauseThenSuccessHandler();
            var firstCoordinator = CreateCoordinator(storage, firstHandler, 4, gate: gate);
            await firstCoordinator.StartAsync(CancellationToken.None);
            await firstCoordinator.WaitForRecoveryAsync();
            await firstCoordinator.QueueAsync(movie);
            await firstHandler.FirstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            gate.BeginDrain();
            Assert.True(gate.DrainToken.IsCancellationRequested);
            using var drainTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await gate.WaitForIdleAsync(drainTimeout.Token);
            Assert.Equal(DownloadStatus.Paused, Assert.Single(firstCoordinator.GetJobs()).Status);
            Assert.Equal(1, PersistedJobCount(Path.Combine(root, "state", "download-queue.json")));
            Assert.Equal(movie.ContentId, PersistedJobContentId(Path.Combine(root, "state", "download-queue.json")));
            Assert.Null(PersistedJobStagingFileName(Path.Combine(root, "state", "download-queue.json")));

            await firstCoordinator.StopAsync(CancellationToken.None);

            var resumedGate = new MaintenanceGate(startClosed: true);
            var resumedHandler = new PauseThenSuccessHandler(firstRequestPauses: false);
            var resumedCoordinator = CreateCoordinator(storage, resumedHandler, 4, gate: resumedGate);
            await resumedCoordinator.StartAsync(CancellationToken.None);
            await resumedCoordinator.WaitForRecoveryAsync();
            Assert.True(Assert.Single(resumedCoordinator.GetJobs()).Status is DownloadStatus.Queued or DownloadStatus.Paused);
            resumedGate.EndDrain();
            await WaitForTerminalJobAsync(resumedCoordinator);

            Assert.Equal(DownloadStatus.Completed, Assert.Single(resumedCoordinator.GetJobs()).Status);
            Assert.Equal(2, firstHandler.RequestCount + resumedHandler.RequestCount);
            Assert.True(storage.Published);
            var cleanupDeadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (PersistedJobCount(Path.Combine(root, "state", "download-queue.json")) != 0)
            {
                if (DateTimeOffset.UtcNow >= cleanupDeadline)
                    throw new TimeoutException("The completed download was not removed from the recovery queue.");
                await Task.Delay(10);
            }
            Assert.False(File.Exists(Path.Combine(root, "state", "download-queue.json")));
            await resumedCoordinator.StopAsync(CancellationToken.None);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Startup_CorruptPersistedQueueFaultsRecoveryInsteadOfWaitingForever()
    {
        var root = CreateTestRoot();
        try
        {
            var stateRoot = Path.Combine(root, "state");
            Directory.CreateDirectory(stateRoot);
            await File.WriteAllTextAsync(Path.Combine(stateRoot, "download-queue.json"), "{broken");
            var coordinator = CreateCoordinator(
                new FakeStorage(root),
                new StubHandler(_ => throw new InvalidOperationException("HTTP request should not be sent")), 4);

            await coordinator.StartAsync(CancellationToken.None);

            await Assert.ThrowsAsync<InvalidDataException>(() => coordinator.WaitForRecoveryAsync());
            await Assert.ThrowsAsync<InvalidDataException>(() => coordinator.QueueAsync(
                new SavedMovie("row", "tt1234567", "Test Movie", "2026", DateTimeOffset.UtcNow, null, null)));
            await coordinator.StopAsync(CancellationToken.None);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Startup_RemovesPersistedCancelledJobWithoutRequeueingIt()
    {
        var root = CreateTestRoot();
        try
        {
            var stateRoot = Path.Combine(root, "state");
            Directory.CreateDirectory(stateRoot);
            await File.WriteAllTextAsync(Path.Combine(stateRoot, "download-queue.json"),
                "{\"schemaVersion\":1,\"jobs\":[{\"id\":\"row\",\"contentId\":\"tt1234567\",\"title\":\"Test Movie\",\"releaseInfo\":\"2026\",\"addedAt\":\"2026-11-14T00:00:00+00:00\",\"stagingFileName\":null,\"bytesReceived\":0,\"cancelled\":true}]}");
            var coordinator = CreateCoordinator(
                new FakeStorage(root),
                new StubHandler(_ => throw new InvalidOperationException("Cancelled work must not be requested")), 4);

            await coordinator.StartAsync(CancellationToken.None);
            await coordinator.WaitForRecoveryAsync();

            Assert.Empty(coordinator.GetJobs());
            Assert.False(File.Exists(Path.Combine(stateRoot, "download-queue.json")));
            await coordinator.StopAsync(CancellationToken.None);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task MaintenanceCancellation_RemovesQueuedDownloadInsteadOfResumingIt()
    {
        var root = CreateTestRoot();
        try
        {
            var stateRoot = Path.Combine(root, "state");
            Directory.CreateDirectory(stateRoot);
            await File.WriteAllTextAsync(Path.Combine(stateRoot, "download-queue.json"),
                "{\"schemaVersion\":1,\"jobs\":[{\"id\":\"row\",\"contentId\":\"tt1234567\",\"title\":\"Test Movie\",\"releaseInfo\":\"2026\",\"addedAt\":\"2026-11-14T00:00:00+00:00\",\"stagingFileName\":null,\"bytesReceived\":0,\"cancelled\":false}]}");
            var gate = new MaintenanceGate(startClosed: true);
            var coordinator = CreateCoordinator(new FakeStorage(root),
                new StubHandler(_ => throw new InvalidOperationException("A maintenance-cancelled download must not start")), 4, gate: gate);

            await coordinator.StartAsync(CancellationToken.None);
            await coordinator.WaitForRecoveryAsync();
            await coordinator.CancelForMaintenanceAsync(CancellationToken.None);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await gate.WaitForIdleAsync(timeout.Token);
            Assert.Equal(DownloadStatus.Cancelled, Assert.Single(coordinator.GetJobs()).Status);
            Assert.Equal(0, PersistedJobCount(Path.Combine(stateRoot, "download-queue.json")));
            await coordinator.StopAsync(CancellationToken.None);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Startup_ImportsQueueOnceAndRemovesLegacyProjection()
    {
        var root = CreateTestRoot();
        try
        {
            var stateRoot = Path.Combine(root, "state");
            Directory.CreateDirectory(stateRoot);
            var queuePath = Path.Combine(stateRoot, "download-queue.json");
            await File.WriteAllTextAsync(queuePath,
                "{\"schemaVersion\":1,\"jobs\":[{\"id\":\"row\",\"contentId\":\"tt1234567\",\"title\":\"Test Movie\",\"releaseInfo\":\"2026\",\"addedAt\":\"2026-11-14T00:00:00+00:00\",\"stagingFileName\":null,\"bytesReceived\":0,\"cancelled\":false}]}");
            var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(stateRoot, "nuvio.db"), Pooling = false
            }.ToString();
            var generations = new CacheGenerationStore(stateRoot, "profile-test", "source-test");
            var dbOptions = new DbContextOptionsBuilder<LibraryDbContext>().UseSqlite(connectionString).Options;
            var contexts = new TestContextFactory(dbOptions, generations);
            await new LibraryDatabaseInitializer(contexts, Options.Create(new LibraryCheckOptions()),
                NullLogger<LibraryDatabaseInitializer>.Instance).StartAsync(CancellationToken.None);

            var first = CreateCoordinator(new FakeStorage(root),
                new StubHandler(_ => throw new InvalidOperationException("Drained recovery must not issue requests")), 4,
                gate: new MaintenanceGate(startClosed: true), databaseContexts: contexts);
            await first.StartAsync(CancellationToken.None);
            await first.WaitForRecoveryAsync();
            await first.StopAsync(CancellationToken.None);
            Assert.False(File.Exists(queuePath));

            await File.WriteAllTextAsync(queuePath, "{broken");
            var second = CreateCoordinator(new FakeStorage(root),
                new StubHandler(_ => throw new InvalidOperationException("Drained recovery must not issue requests")), 4,
                gate: new MaintenanceGate(startClosed: true), databaseContexts: contexts);
            await second.StartAsync(CancellationToken.None);
            await second.WaitForRecoveryAsync();

            Assert.False(File.Exists(queuePath));
            await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM DownloadRecovery WHERE ContentId = 'tt1234567';";
            Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);
            await second.StopAsync(CancellationToken.None);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Restart_RestoresMultipleRequestedJobsExactlyOnce()
    {
        var root = CreateTestRoot();
        try
        {
            var storage = new FakeStorage(root);
            var firstGate = new MaintenanceGate();
            var firstHandler = new PauseThenSuccessHandler();
            var first = CreateCoordinator(storage, firstHandler, 4, gate: firstGate);
            await first.StartAsync(CancellationToken.None);
            await first.WaitForRecoveryAsync();
            await first.QueueAsync(new SavedMovie("row1", "tt1111111", "First Movie", "2025", DateTimeOffset.UtcNow, null, null));
            await firstHandler.FirstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await first.QueueAsync(new SavedMovie("row2", "tt2222222", "Second Movie", "2026", DateTimeOffset.UtcNow, null, null));

            firstGate.BeginDrain();
            using var drainTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await firstGate.WaitForIdleAsync(drainTimeout.Token);
            Assert.Equal(2, PersistedJobCount(Path.Combine(root, "state", "download-queue.json")));
            await first.StopAsync(CancellationToken.None);

            var resumedGate = new MaintenanceGate(startClosed: true);
            var resumedHandler = new PauseThenSuccessHandler(firstRequestPauses: false);
            var resumed = CreateCoordinator(storage, resumedHandler, 4, gate: resumedGate);
            await resumed.StartAsync(CancellationToken.None);
            await resumed.WaitForRecoveryAsync();
            Assert.Equal(2, resumed.GetJobs().Count);
            resumedGate.EndDrain();

            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (resumed.GetJobs().Count != 2
                   || resumed.GetJobs().Any(job => job.Status is DownloadStatus.Queued or DownloadStatus.Paused or DownloadStatus.Searching or DownloadStatus.Downloading or DownloadStatus.Copying or DownloadStatus.Finishing)
                   || PersistedJobCount(Path.Combine(root, "state", "download-queue.json")) != 0)
            {
                if (DateTimeOffset.UtcNow >= deadline)
                {
                    throw new TimeoutException("The restored downloads did not both reach a terminal state.");
                }
                await Task.Delay(10);
            }

            Assert.All(resumed.GetJobs(), job => Assert.Equal(DownloadStatus.Completed, job.Status));
            Assert.Equal(3, firstHandler.RequestCount + resumedHandler.RequestCount);
            Assert.Equal(0, PersistedJobCount(Path.Combine(root, "state", "download-queue.json")));
            await resumed.StopAsync(CancellationToken.None);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CancelAsync_ActiveDownloadPersistsCancellationUntilWorkerCleanup()
    {
        var root = CreateTestRoot();
        try
        {
            var storage = new FakeStorage(root);
            var handler = new PauseThenSuccessHandler();
            var coordinator = CreateCoordinator(storage, handler, 4);
            await coordinator.StartAsync(CancellationToken.None);
            await coordinator.WaitForRecoveryAsync();
            await coordinator.QueueAsync(new SavedMovie("row", "tt1234567", "Test Movie", "2026", DateTimeOffset.UtcNow, null, null));
            await handler.FirstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await coordinator.CancelAsync("tt1234567");
            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            var queuePath = Path.Combine(root, "state", "download-queue.json");
            while (Assert.Single(coordinator.GetJobs()).Status != DownloadStatus.Cancelled
                   || PersistedJobCount(queuePath) != 0)
            {
                if (DateTimeOffset.UtcNow >= deadline)
                {
                    throw new TimeoutException("The cancelled download did not reach a terminal state.");
                }
                await Task.Delay(10);
            }

            Assert.True(handler.FirstRequestCancelled.Task.IsCompleted);
            Assert.False(storage.Published);
            Assert.False(File.Exists(queuePath));
            await coordinator.StopAsync(CancellationToken.None);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task StagingCleanupSymlinkFailure_BlocksMaintenanceWithoutDeletingTarget()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var root = CreateTestRoot();
        try
        {
            var outside = Path.Combine(root, "outside.media");
            var symlink = Path.Combine(root, "tt1234567.partial");
            await File.WriteAllTextAsync(outside, "preserve");
            File.CreateSymbolicLink(symlink, outside);
            var storage = new FakeStorage(root) { StagingPathOverride = symlink };
            var gate = new MaintenanceGate();
            var coordinator = CreateCoordinator(storage,
                new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([1, 2, 3, 4])
                }), 4, gate: gate);
            await coordinator.StartAsync(CancellationToken.None);
            await coordinator.WaitForRecoveryAsync();
            await coordinator.QueueAsync(new SavedMovie("row", "tt1234567", "Test Movie", "2026", DateTimeOffset.UtcNow, null, null));
            await WaitForTerminalJobAsync(coordinator);

            Assert.Equal(DownloadStatus.Failed, Assert.Single(coordinator.GetJobs()).Status);
            gate.BeginDrain();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gate.WaitForIdleAsync(timeout.Token));
            Assert.Equal(1, gate.ActiveOperations);
            Assert.True(File.Exists(symlink));
            Assert.Equal("preserve", await File.ReadAllTextAsync(outside));
            await coordinator.StopAsync(CancellationToken.None);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task RunJobAsync(DownloadCoordinator coordinator)
    {
        await coordinator.StartAsync(CancellationToken.None);
        try
        {
            await coordinator.QueueAsync(new SavedMovie("row", "tt1234567", "Test Movie", "2026", DateTimeOffset.UtcNow, null, null));
            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (coordinator.GetJobs().Single().Status is DownloadStatus.Queued or DownloadStatus.Searching or DownloadStatus.Downloading or DownloadStatus.Copying or DownloadStatus.Finishing)
            {
                if (DateTimeOffset.UtcNow >= deadline)
                {
                    var job = coordinator.GetJobs().Single();
                    throw new TimeoutException($"Download did not finish: {job.Status}; {job.Error ?? "no error"}; worker={coordinator.ExecuteTask?.Status}; worker-error={coordinator.ExecuteTask?.Exception?.GetBaseException().GetType().Name}: {coordinator.ExecuteTask?.Exception?.GetBaseException().Message}");
                }
                await Task.Delay(10);
            }
        }
        finally
        {
            await coordinator.StopAsync(CancellationToken.None);
        }
    }

    private static DownloadCoordinator CreateCoordinator(
        IManagedMovieStorage storage,
        HttpMessageHandler handler,
        long sizeBytes,
        long maximumBytes = 1024,
        MaintenanceGate? gate = null,
        IDbContextFactory<LibraryDbContext>? databaseContexts = null,
        SourceSearchResult? sourceResult = null,
        FakeEventLog? eventLog = null,
        Exception? sourceException = null)
    {
        var stateRoot = Path.Combine(((FakeStorage)storage).Root, "state");
        if (databaseContexts is null)
        {
            Directory.CreateDirectory(stateRoot);
            var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(stateRoot, "nuvio.db"), Pooling = false
            }.ToString();
            var generations = new CacheGenerationStore(stateRoot, "profile-test", "source-test");
            var options = new DbContextOptionsBuilder<LibraryDbContext>().UseSqlite(connectionString).Options;
            databaseContexts = new TestContextFactory(options, generations);
            new LibraryDatabaseInitializer(databaseContexts, Options.Create(new LibraryCheckOptions()),
                NullLogger<LibraryDatabaseInitializer>.Instance).StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        return new(
            new FakeResolver(sizeBytes, sourceResult, sourceException),
            storage,
            new SafeDownloadTransport(new FakeHttpClientFactory(new HttpClient(handler))),
            Options.Create(new MediaOptions
            {
                StateRoot = stateRoot,
                StagingRoot = ((FakeStorage)storage).Root,
                MinimumFreeSpaceBytes = 0,
                MaximumDownloadBytes = maximumBytes
            }),
            eventLog ?? new FakeEventLog(),
            gate ?? new MaintenanceGate(),
            new AlwaysSavedLibrarySnapshotStore(),
            databaseContexts);
    }

    private sealed class TestContextFactory(DbContextOptions<LibraryDbContext> options, CacheGenerationStore generations)
        : IDbContextFactory<LibraryDbContext>
    {
        public LibraryDbContext CreateDbContext() => new(options, generations);
        public Task<LibraryDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private static async Task WaitForTerminalJobAsync(DownloadCoordinator coordinator)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (coordinator.GetJobs().Single().Status is DownloadStatus.Queued or DownloadStatus.Paused or DownloadStatus.Searching or DownloadStatus.Downloading or DownloadStatus.Copying or DownloadStatus.Finishing)
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                var job = coordinator.GetJobs().Single();
                throw new TimeoutException($"Download did not finish: {job.Status}; {job.Error ?? "no error"}.");
            }
            await Task.Delay(10);
        }
    }

    private static int PersistedJobCount(string queuePath)
    {
        using var connection = OpenRecoveryDatabase(queuePath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM DownloadRecovery;";
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string PersistedJobContentId(string queuePath)
    {
        using var connection = OpenRecoveryDatabase(queuePath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ContentId FROM DownloadRecovery LIMIT 1;";
        return (string)command.ExecuteScalar()!;
    }

    private static string? PersistedJobStagingFileName(string queuePath)
    {
        using var connection = OpenRecoveryDatabase(queuePath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT StagingFileName FROM DownloadRecovery LIMIT 1;";
        var value = command.ExecuteScalar();
        return value is DBNull ? null : (string?)value;
    }

    private static Microsoft.Data.Sqlite.SqliteConnection OpenRecoveryDatabase(string queuePath)
    {
        var stateRoot = Path.GetDirectoryName(queuePath)!;
        var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(stateRoot, "nuvio.db"), Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    private static string CreateTestRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nuvio-download-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private sealed class FakeResolver(long sizeBytes, SourceSearchResult? sourceResult = null, Exception? sourceException = null) : IMovieSourceResolver
    {
        public Task<SourceSearchResult> SearchAsync(SavedMovie movie, CancellationToken cancellationToken = default) => sourceException is not null
            ? Task.FromException<SourceSearchResult>(sourceException)
            : Task.FromResult(sourceResult ?? new SourceSearchResult(
                [new DownloadCandidate(new Uri("https://media.example/movie.mkv"), "movie.mkv", "test", sizeBytes, true, false, new Dictionary<string, string>())],
                0));
    }

    private sealed class FakeStorage(string root) : IManagedMovieStorage
    {
        public string Root => root;
        public string? StagingPathOverride { get; init; }
        public bool Published { get; private set; }
        public long PublishedSize { get; private set; }
        public long AvailableBytes { get; set; } = 900_000;
        public IReadOnlyList<ManagedMovieFile> Files { get; set; } = [];
        public List<string> DeletedContentIds { get; } = [];

        public Task<StorageSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new StorageSnapshot(root, 1_000_000, AvailableBytes, 0, Files.Count, 1_000_000, AvailableBytes, true));

        public Task<IReadOnlyList<ManagedMovieFile>> GetManagedMoviesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Files);

        public string CreateStagingPath(string contentId) => StagingPathOverride ?? Path.Combine(root, $"{contentId}.partial");

        public Task<ManagedMovieFile> PublishAsync(SavedMovie movie, DownloadCandidate candidate, string stagingPath, long sizeBytes, CancellationToken cancellationToken = default)
        {
            Published = true;
            PublishedSize = sizeBytes;
            return Task.FromResult(new ManagedMovieFile(movie.ContentId, movie.Title, candidate.FileName ?? "movie.mkv", stagingPath, sizeBytes, DateTimeOffset.UtcNow, DateTime.UtcNow));
        }

        public Task DeleteManagedMovieAsync(string contentId, CancellationToken cancellationToken = default)
        {
            var movie = Files.FirstOrDefault(item => item.ContentId == contentId);
            if (movie is not null)
            {
                Files = Files.Where(item => item.ContentId != contentId).ToArray();
                AvailableBytes += movie.SizeBytes;
                DeletedContentIds.Add(contentId);
            }
            return Task.CompletedTask;
        }
    }

    private sealed class FakeHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class FakeEventLog : IApplicationEventLog
    {
        public List<(string Severity, string Code, string Message)> Events { get; } = [];
        public Task WriteAsync(string severity, string code, string message, string? contentId = null, string? movieTitle = null, string? correlationId = null, CancellationToken cancellationToken = default)
        {
            Events.Add((severity, code, message));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ApplicationEvent>> ReadRecentAsync(int count = 200, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ApplicationEvent>>([]);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responseFactory(request));
    }

    private sealed class PauseThenSuccessHandler(bool firstRequestPauses = true) : HttpMessageHandler
    {
        private int _requestCount;
        public TaskCompletionSource FirstRequestStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstRequestCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken LastCancellationToken { get; private set; }
        public int RequestCount => _requestCount;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastCancellationToken = cancellationToken;
            var requestNumber = Interlocked.Increment(ref _requestCount);
            if (firstRequestPauses && requestNumber == 1)
            {
                FirstRequestStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    FirstRequestCancelled.TrySetResult();
                    throw;
                }
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3, 4])
            };
        }
    }

}
