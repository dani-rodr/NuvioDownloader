using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Infrastructure.Configuration;
using NuvioDownloader.Infrastructure.Sources;
using NuvioDownloader.Infrastructure.Maintenance;

namespace NuvioDownloader.Tests;

public sealed class MovieSourcePreviewServiceTests
{
    [Fact]
    public async Task GetAsync_CachesEligibleCandidateWithoutDownloadingMedia()
    {
        var resolver = new CountingResolver(new SourceSearchResult(
            [new DownloadCandidate(new Uri("https://media.example/movie.mkv"), "movie.mkv", "cached", 1234, true, false, new Dictionary<string, string>())],
            0));
        var service = CreateService(resolver);
        var movie = CreateMovie();

        var first = await service.GetAsync(movie);
        var second = await service.GetAsync(movie);

        Assert.Equal(MovieSourcePreviewStatus.Available, first.Status);
        Assert.Equal(1234, first.Candidate?.SizeBytes);
        Assert.Same(first.Candidate, second.Candidate);
        Assert.Equal(1, resolver.CallCount);
    }

    [Fact]
    public async Task GetAsync_DoesNotReportPartialSearchFailureAsNoSources()
    {
        var service = CreateService(new CountingResolver(new SourceSearchResult([], 1)));

        var result = await service.GetAsync(CreateMovie());

        Assert.Equal(MovieSourcePreviewStatus.Failed, result.Status);
        Assert.Null(result.Candidate);
    }

    [Fact]
    public async Task GetAsync_DoesNotReturnOrPersistCandidateWhenContextChangesDuringSearch()
    {
        var estimates = new FakeEstimateStore();
        var resolver = new CountingResolver(new SourceSearchResult(
            [new DownloadCandidate(new Uri("https://media.example/movie.mkv"), "movie.mkv", "cached", 1234, true, false, new Dictionary<string, string>())],
            0), estimates.Rotate);
        var service = CreateService(resolver, estimates);

        var result = await service.GetAsync(CreateMovie());

        Assert.Equal(MovieSourcePreviewStatus.Failed, result.Status);
        Assert.Null(result.Candidate);
        Assert.Empty(await estimates.GetFreshBatchAsync([CreateMovie().ContentId]));
    }

    [Fact]
    public async Task GetAsync_PersistedCacheHitPreservesOriginalCheckTimeWithoutSearching()
    {
        var estimates = new FakeEstimateStore();
        var resolver = new CountingResolver(new SourceSearchResult(
            [new DownloadCandidate(new Uri("https://media.example/movie.mkv"), "movie.mkv", "cached", 1234, true, false, new Dictionary<string, string>())],
            0));
        var movie = CreateMovie();
        var first = await CreateService(resolver, estimates).GetAsync(movie);
        var restartedResolver = new CountingResolver(new SourceSearchResult([], 0));
        var cached = await CreateService(restartedResolver, estimates).GetAsync(movie);

        Assert.Equal(first.CheckedAt, cached.CheckedAt);
        Assert.Equal(first.ExpiresAt, cached.ExpiresAt);
        Assert.Null(cached.Candidate);
        Assert.Equal(0, restartedResolver.CallCount);
    }

    [Fact]
    public async Task RefreshAsync_BypassesFreshPersistedNoSourceEstimateForManualRetry()
    {
        var estimates = new FakeEstimateStore();
        var noSources = new CountingResolver(new SourceSearchResult([], 0));
        var movie = CreateMovie();
        Assert.Equal(MovieSourcePreviewStatus.NoSources, (await CreateService(noSources, estimates).GetAsync(movie)).Status);

        var resolver = new CountingResolver(new SourceSearchResult(
            [new DownloadCandidate(new Uri("https://media.example/movie.mkv"), "movie.mkv", "cached", 1234, true, false, new Dictionary<string, string>())],
            0));
        var refreshed = await CreateService(resolver, estimates).RefreshAsync(movie);

        Assert.Equal(MovieSourcePreviewStatus.Available, refreshed.Status);
        Assert.Equal(1, resolver.CallCount);
    }

    private static MovieSourcePreviewService CreateService(IMovieSourceResolver resolver) =>
        CreateService(resolver, new FakeEstimateStore());

    private static MovieSourcePreviewService CreateService(IMovieSourceResolver resolver, FakeEstimateStore estimates) =>
        new(resolver, estimates, Options.Create(new MediaOptions { MaximumDownloadBytes = 100_000 }), new MaintenanceGate());

    private static SavedMovie CreateMovie() =>
        new("row", "tt1234567", "Test Movie", "2026", DateTimeOffset.UtcNow, null, null);

    private sealed class CountingResolver(SourceSearchResult result, Action? afterSearch = null) : IMovieSourceResolver
    {
        public int CallCount { get; private set; }

        public Task<SourceSearchResult> SearchAsync(SavedMovie movie, CancellationToken cancellationToken = default)
        {
            CallCount++;
            afterSearch?.Invoke();
            return Task.FromResult(result);
        }
    }

    private sealed class FakeEstimateStore : ISourceSizeEstimateStore
    {
        private readonly Dictionary<string, SourceSizeEstimate> _estimates = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, InitialSourceCheck> _initialChecks = new(StringComparer.OrdinalIgnoreCase);
        private SourceEstimateContext _context = new("profile-a", "sources-a");

        public SourceEstimateContext CaptureContext() => _context;

        public bool IsCurrent(SourceEstimateContext context) => context == _context;

        public Task<SourceSizeEstimate?> GetFreshAsync(string contentId, SourceEstimateContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(IsCurrent(context) && _estimates.TryGetValue(contentId, out var estimate) && estimate.ExpiresAt > DateTimeOffset.UtcNow ? estimate : null);

        public Task<IReadOnlyDictionary<string, SourceSizeEstimate>> GetFreshBatchAsync(IReadOnlyCollection<string> contentIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, SourceSizeEstimate>>(_estimates
                .Where(pair => contentIds.Contains(pair.Key, StringComparer.OrdinalIgnoreCase) && pair.Value.ExpiresAt > DateTimeOffset.UtcNow)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase));

        public Task SaveAsync(SourceSizeEstimate estimate, SourceEstimateContext context, CancellationToken cancellationToken = default)
        {
            if (IsCurrent(context)) _estimates[estimate.ContentId] = estimate;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyDictionary<string, InitialSourceCheck>> GetInitialChecksAsync(
            IReadOnlyCollection<string> contentIds, SourceEstimateContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, InitialSourceCheck>>(IsCurrent(context)
                ? _initialChecks.Where(pair => contentIds.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, InitialSourceCheck>(StringComparer.OrdinalIgnoreCase));

        public Task SaveInitialCheckAsync(InitialSourceCheck check, SourceEstimateContext context, CancellationToken cancellationToken = default)
        {
            if (IsCurrent(context)) _initialChecks[check.ContentId] = check;
            return Task.CompletedTask;
        }

        public Task ClearInitialCheckAsync(string contentId, SourceEstimateContext context, CancellationToken cancellationToken = default)
        {
            if (IsCurrent(context)) _initialChecks.Remove(contentId);
            return Task.CompletedTask;
        }

        public void Rotate() => _context = new SourceEstimateContext("profile-b", "sources-b");
    }
}
