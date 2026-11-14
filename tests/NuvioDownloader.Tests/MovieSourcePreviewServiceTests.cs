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

    private static MovieSourcePreviewService CreateService(IMovieSourceResolver resolver) =>
        new(resolver, Options.Create(new MediaOptions { MaximumDownloadBytes = 100_000 }), new MaintenanceGate());

    private static SavedMovie CreateMovie() =>
        new("row", "tt1234567", "Test Movie", "2026", DateTimeOffset.UtcNow, null, null);

    private sealed class CountingResolver(SourceSearchResult result) : IMovieSourceResolver
    {
        public int CallCount { get; private set; }

        public Task<SourceSearchResult> SearchAsync(SavedMovie movie, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(result);
        }
    }
}
