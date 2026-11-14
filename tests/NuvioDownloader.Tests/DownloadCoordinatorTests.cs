using System.Net;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Core.Logging;
using NuvioDownloader.Core.Storage;
using NuvioDownloader.Infrastructure.Configuration;
using NuvioDownloader.Infrastructure.Downloads;
using NuvioDownloader.Infrastructure.Maintenance;

namespace NuvioDownloader.Tests;

public sealed class DownloadCoordinatorTests
{
    [Fact]
    public async Task DownloadCandidateAsync_RejectsHtmlBeforeValidationOrPublication()
    {
        var root = CreateTestRoot();
        try
        {
            var storage = new FakeStorage(root);
            var validator = new FakeValidator();
            var coordinator = CreateCoordinator(storage, validator, new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html>not a movie</html>", System.Text.Encoding.UTF8, "text/html")
            }), sizeBytes: 24);

            await RunJobAsync(coordinator);

            var job = Assert.Single(coordinator.GetJobs());
            Assert.Equal(DownloadStatus.Failed, job.Status);
            Assert.False(validator.Called);
            Assert.False(storage.Published);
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
            var coordinator = CreateCoordinator(storage, new FakeValidator(), handler, sizeBytes: 101, maximumBytes: 100);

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

    private static async Task RunJobAsync(DownloadCoordinator coordinator)
    {
        await coordinator.StartAsync(CancellationToken.None);
        try
        {
            await coordinator.QueueAsync(new SavedMovie("row", "tt1234567", "Test Movie", "2026", DateTimeOffset.UtcNow, null, null));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (coordinator.GetJobs().Single().Status is DownloadStatus.Queued or DownloadStatus.Searching or DownloadStatus.Downloading or DownloadStatus.Validating)
            {
                await Task.Delay(10, timeout.Token);
            }
        }
        finally
        {
            await coordinator.StopAsync(CancellationToken.None);
        }
    }

    private static DownloadCoordinator CreateCoordinator(
        IManagedMovieStorage storage,
        FakeValidator validator,
        HttpMessageHandler handler,
        long sizeBytes,
        long maximumBytes = 1024) =>
        new(
            new FakeResolver(sizeBytes),
            storage,
            validator,
            new FakeHttpClientFactory(new HttpClient(handler)),
            Options.Create(new MediaOptions
            {
                MinimumFreeSpaceBytes = 0,
                MaximumDownloadBytes = maximumBytes
            }),
            new FakeEventLog(),
            new MaintenanceGate());

    private static string CreateTestRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nuvio-download-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private sealed class FakeResolver(long sizeBytes) : IMovieSourceResolver
    {
        public Task<SourceSearchResult> SearchAsync(SavedMovie movie, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SourceSearchResult(
                [new DownloadCandidate(new Uri("https://media.example/movie.mkv"), "movie.mkv", "test", sizeBytes, true, false, new Dictionary<string, string>())],
                0));
    }

    private sealed class FakeValidator : IVideoFileValidator
    {
        public bool Called { get; private set; }

        public Task ValidateAsync(string filePath, CancellationToken cancellationToken = default)
        {
            Called = true;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeStorage(string root) : IManagedMovieStorage
    {
        public bool Published { get; private set; }

        public Task<StorageSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new StorageSnapshot(root, 1_000_000, 900_000, 0, 0, 1_000_000, 900_000, true));

        public Task<IReadOnlyList<ManagedMovieFile>> GetManagedMoviesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ManagedMovieFile>>([]);

        public string CreateStagingPath(string contentId) => Path.Combine(root, $"{contentId}.partial");

        public Task<ManagedMovieFile> PublishAsync(SavedMovie movie, DownloadCandidate candidate, string stagingPath, long sizeBytes, CancellationToken cancellationToken = default)
        {
            Published = true;
            throw new NotSupportedException();
        }

        public Task DeleteManagedMovieAsync(string contentId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class FakeEventLog : IApplicationEventLog
    {
        public Task WriteAsync(string severity, string code, string message, string? contentId = null, string? movieTitle = null, string? correlationId = null, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<ApplicationEvent>> ReadRecentAsync(int count = 200, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ApplicationEvent>>([]);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responseFactory(request));
    }
}
