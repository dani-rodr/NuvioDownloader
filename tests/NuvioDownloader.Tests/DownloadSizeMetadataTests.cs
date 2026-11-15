using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Logging;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Core.Storage;
using NuvioDownloader.Infrastructure.Configuration;
using NuvioDownloader.Infrastructure.Downloads;
using NuvioDownloader.Infrastructure.Library;

namespace NuvioDownloader.Tests;

public sealed class DownloadSizeMetadataTests
{
    [Fact]
    public async Task DownloadCandidateAsync_AcceptsHttpLengthDifferentFromEstimate()
    {
        var root = CreateRoot();
        try
        {
            var storage = new TestStorage(root);
            var coordinator = CreateCoordinator(storage, new ByteArrayContent([1, 2, 3, 4]), estimate: 8);

            await RunAsync(coordinator);

            var job = Assert.Single(coordinator.GetJobs());
            Assert.Equal(DownloadStatus.Completed, job.Status);
            Assert.Equal(4, job.BytesReceived);
            Assert.Equal(4, storage.PublishedBytes);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadCandidateAsync_RejectsTruncatedHttpLengthWithoutPublishing()
    {
        var root = CreateRoot();
        try
        {
            var storage = new TestStorage(root);
            var content = new ByteArrayContent([1, 2, 3, 4]);
            content.Headers.ContentLength = 5;
            var coordinator = CreateCoordinator(storage, content, estimate: 8);

            await RunAsync(coordinator);

            Assert.Equal(DownloadStatus.Failed, Assert.Single(coordinator.GetJobs()).Status);
            Assert.False(storage.Published);
            Assert.Empty(Directory.EnumerateFiles(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadCandidateAsync_AllowsUnknownHttpLengthToDifferFromEstimate()
    {
        var root = CreateRoot();
        try
        {
            var storage = new TestStorage(root);
            var coordinator = CreateCoordinator(storage, new UnknownLengthContent([1, 2, 3, 4]), estimate: 2);

            await RunAsync(coordinator);

            Assert.Equal(DownloadStatus.Completed, Assert.Single(coordinator.GetJobs()).Status);
            Assert.Equal(4, storage.PublishedBytes);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadCandidateAsync_EnforcesMaximumAgainstActualResponseBytes()
    {
        var root = CreateRoot();
        try
        {
            var storage = new TestStorage(root);
            var coordinator = CreateCoordinator(storage, new ByteArrayContent([1, 2, 3, 4]), estimate: 2, maximumBytes: 3);

            await RunAsync(coordinator);

            Assert.Equal(DownloadStatus.Failed, Assert.Single(coordinator.GetJobs()).Status);
            Assert.False(storage.Published);
            Assert.Empty(Directory.EnumerateFiles(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static DownloadCoordinator CreateCoordinator(TestStorage storage, HttpContent content, long estimate, long maximumBytes = 1024)
    {
        var stateRoot = Path.Combine(storage.Root, "state");
        Directory.CreateDirectory(stateRoot);
        var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(stateRoot, "nuvio.db"), Pooling = false
        }.ToString();
        var generations = new CacheGenerationStore(stateRoot, "profile-test", "source-test");
        var options = new DbContextOptionsBuilder<LibraryDbContext>().UseSqlite(connectionString).Options;
        var contexts = new TestContextFactory(options, generations);
        new LibraryDatabaseInitializer(contexts, Options.Create(new LibraryCheckOptions()),
            NullLogger<LibraryDatabaseInitializer>.Instance).StartAsync(CancellationToken.None).GetAwaiter().GetResult();

        return new(
            new TestResolver(estimate),
            storage,
            new TestValidator(),
            new SafeDownloadTransport(new TestHttpClientFactory(new HttpClient(new TestHandler(content)))),
            Options.Create(new MediaOptions { StateRoot = stateRoot, MinimumFreeSpaceBytes = 0, MaximumDownloadBytes = maximumBytes }),
            new TestEventLog(),
            new NuvioDownloader.Infrastructure.Maintenance.MaintenanceGate(),
            new AlwaysSavedLibrarySnapshotStore(), contexts);
    }

    private sealed class TestContextFactory(DbContextOptions<LibraryDbContext> options, CacheGenerationStore generations)
        : IDbContextFactory<LibraryDbContext>
    {
        public LibraryDbContext CreateDbContext() => new(options, generations);
        public Task<LibraryDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private static async Task RunAsync(DownloadCoordinator coordinator)
    {
        await coordinator.StartAsync(CancellationToken.None);
        try
        {
            await coordinator.QueueAsync(new SavedMovie("row", "tt1234567", "Test Movie", "2026", DateTimeOffset.UtcNow, null, null));
            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (coordinator.GetJobs().Single().Status is DownloadStatus.Queued or DownloadStatus.Searching or DownloadStatus.Downloading or DownloadStatus.Validating)
            {
                if (DateTimeOffset.UtcNow >= deadline)
                {
                    throw new TimeoutException("The synthetic download did not reach a terminal state.");
                }
                await Task.Delay(10);
            }
        }
        finally
        {
            await coordinator.StopAsync(CancellationToken.None);
        }
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nuvio-download-size-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private sealed class TestResolver(long estimate) : IMovieSourceResolver
    {
        public Task<SourceSearchResult> SearchAsync(SavedMovie movie, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SourceSearchResult(
                [new DownloadCandidate(new Uri("https://media.example/movie.mkv"), "movie.mkv", "test", estimate, true, false, new Dictionary<string, string>())],
                0));
    }

    private sealed class TestStorage(string root) : IManagedMovieStorage
    {
        public string Root => root;
        public bool Published { get; private set; }
        public long PublishedBytes { get; private set; }

        public Task<StorageSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new StorageSnapshot(root, 1_000_000, 900_000, 0, 0, 1_000_000, 900_000, true));

        public Task<IReadOnlyList<ManagedMovieFile>> GetManagedMoviesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ManagedMovieFile>>([]);

        public string CreateStagingPath(string contentId) => Path.Combine(root, $"{contentId}.partial");

        public Task<ManagedMovieFile> PublishAsync(SavedMovie movie, DownloadCandidate candidate, string stagingPath, long sizeBytes, CancellationToken cancellationToken = default)
        {
            Published = true;
            PublishedBytes = sizeBytes;
            return Task.FromResult(new ManagedMovieFile(movie.ContentId, movie.Title, candidate.FileName ?? "movie.mkv", stagingPath, sizeBytes, DateTimeOffset.UtcNow, DateTime.UtcNow));
        }

        public Task DeleteManagedMovieAsync(string contentId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class TestValidator : IVideoFileValidator
    {
        public Task ValidateAsync(string filePath, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class TestHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class TestEventLog : IApplicationEventLog
    {
        public Task WriteAsync(string severity, string code, string message, string? contentId = null, string? movieTitle = null, string? correlationId = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<ApplicationEvent>> ReadRecentAsync(int count = 200, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ApplicationEvent>>([]);
    }

    private sealed class TestHandler(HttpContent content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }

    private sealed class UnknownLengthContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => stream.WriteAsync(bytes).AsTask();
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }
}
