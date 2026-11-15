using Microsoft.Extensions.Logging.Abstractions;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Infrastructure.Library;

namespace NuvioDownloader.Tests;

public sealed class InitialSourceEstimateScannerTests
{
    [Fact]
    public async Task CheckUnattemptedMoviesAsync_UsesTwoConcurrentSearchesAndNeverRepeatsCompletedItems()
    {
        var library = new FakeLibraryStore([Movie("tt-one"), Movie("tt-two"), Movie("tt-three"), Movie("tt-four")]);
        var estimates = new FakeEstimateStore();
        var previews = new DelayedPreviewService();
        var scanner = new InitialSourceEstimateScanner(library, estimates, previews, TimeProvider.System,
            NullLogger<InitialSourceEstimateScanner>.Instance);

        Assert.Equal(4, await scanner.CheckUnattemptedMoviesAsync());
        Assert.Equal(2, previews.MaximumConcurrency);
        Assert.Equal(4, previews.CallCount);
        Assert.Equal(0, await scanner.CheckUnattemptedMoviesAsync());
        Assert.Equal(4, previews.CallCount);

        library.SetMovies([Movie("tt-one"), Movie("tt-two"), Movie("tt-three"), Movie("tt-four"), Movie("tt-new")]);
        Assert.Equal(1, await scanner.CheckUnattemptedMoviesAsync());
        Assert.Equal(5, previews.CallCount);
    }

    [Fact]
    public async Task CheckUnattemptedMoviesAsync_PersistsSizeUnavailableAndNoSourcesAsDistinctStates()
    {
        var library = new FakeLibraryStore([Movie("tt-unknown"), Movie("tt-none")]);
        var estimates = new FakeEstimateStore();
        var previews = new DelayedPreviewService(contentId => contentId switch
        {
            "tt-unknown" => new MovieSourcePreview(MovieSourcePreviewStatus.Available, null, "synthetic", null, DateTimeOffset.UtcNow),
            _ => new MovieSourcePreview(MovieSourcePreviewStatus.NoSources, null, "synthetic", null, DateTimeOffset.UtcNow)
        });
        var scanner = new InitialSourceEstimateScanner(library, estimates, previews, TimeProvider.System,
            NullLogger<InitialSourceEstimateScanner>.Instance);

        await scanner.CheckUnattemptedMoviesAsync();

        var state = await estimates.GetInitialChecksAsync(["tt-unknown", "tt-none"], estimates.CaptureContext());
        Assert.Equal(InitialSourceCheckStatus.SizeUnavailable, state["tt-unknown"].Status);
        Assert.Equal(InitialSourceCheckStatus.NoSources, state["tt-none"].Status);
    }

    [Fact]
    public async Task CheckUnattemptedMoviesAsync_RetriesFailedSearchOnlyWhenPersistedBackoffExpires()
    {
        var library = new FakeLibraryStore([Movie("tt-failed")]);
        var estimates = new FakeEstimateStore();
        var previews = new DelayedPreviewService(_ => new MovieSourcePreview(MovieSourcePreviewStatus.Failed, null, "synthetic"));
        var scanner = new InitialSourceEstimateScanner(library, estimates, previews, TimeProvider.System,
            NullLogger<InitialSourceEstimateScanner>.Instance);

        Assert.Equal(1, await scanner.CheckUnattemptedMoviesAsync());
        Assert.Equal(0, await scanner.CheckUnattemptedMoviesAsync());
        Assert.Equal(1, previews.CallCount);
        var saved = (await estimates.GetInitialChecksAsync(["tt-failed"], estimates.CaptureContext()))["tt-failed"];
        Assert.Equal(InitialSourceCheckStatus.Failed, saved.Status);
        Assert.Equal(1, saved.RetryCount);
        Assert.True(saved.NextRetryAt > DateTimeOffset.UtcNow);

        await estimates.SaveInitialCheckAsync(saved with { NextRetryAt = DateTimeOffset.UtcNow.AddMinutes(-1) }, estimates.CaptureContext());
        Assert.Equal(1, await scanner.CheckUnattemptedMoviesAsync());
        Assert.Equal(2, previews.CallCount);
    }

    [Fact]
    public async Task CheckUnattemptedMoviesAsync_WaitsForCompleteLibrarySnapshot()
    {
        var library = new FakeLibraryStore([Movie("tt-pending")]) { HasSuccessfulSnapshot = false };
        var previews = new DelayedPreviewService();
        var scanner = new InitialSourceEstimateScanner(library, new FakeEstimateStore(), previews, TimeProvider.System,
            NullLogger<InitialSourceEstimateScanner>.Instance);

        Assert.Equal(0, await scanner.CheckUnattemptedMoviesAsync());
        Assert.Equal(0, previews.CallCount);
    }

    private static SavedMovie Movie(string id) => new(id, id, id, "2026", DateTimeOffset.UtcNow, null, null);

    private sealed class FakeLibraryStore(IReadOnlyList<SavedMovie> movies) : ILibrarySnapshotStore
    {
        private IReadOnlyList<SavedMovie> _movies = movies;
        public bool HasSuccessfulSnapshot { get; set; } = true;
        public void SetMovies(IReadOnlyList<SavedMovie> movies) => _movies = movies;
        public Task<LibrarySnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new LibrarySnapshot(_movies, new LibraryCheckStatus(HasSuccessfulSnapshot, false, null, null, _movies.Count, null)));
        public Task<LibraryCheckStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new LibraryCheckStatus(true, false, null, null, _movies.Count, null));
        public Task<LibraryCheckStatus> RunCheckAsync(string trigger, CancellationToken cancellationToken = default) => GetStatusAsync(cancellationToken);
        public Task AdmitSavedMovieAsync(string contentId, Func<CancellationToken, Task> admission, CancellationToken cancellationToken = default) => admission(cancellationToken);
    }

    private sealed class DelayedPreviewService(Func<string, MovieSourcePreview>? result = null) : IMovieSourcePreviewService
    {
        private int _active;
        private int _maximumConcurrency;
        private int _callCount;
        public int MaximumConcurrency => _maximumConcurrency;
        public int CallCount => _callCount;

        public async Task<MovieSourcePreview> GetAsync(SavedMovie movie, CancellationToken cancellationToken = default)
        {
            var active = Interlocked.Increment(ref _active);
            Interlocked.Increment(ref _callCount);
            UpdateMaximum(active);
            try
            {
                await Task.Delay(30, cancellationToken);
                return result?.Invoke(movie.ContentId)
                    ?? new MovieSourcePreview(MovieSourcePreviewStatus.Available, null, "synthetic", 1024, DateTimeOffset.UtcNow);
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        private void UpdateMaximum(int active)
        {
            int current;
            do
            {
                current = _maximumConcurrency;
                if (active <= current) return;
            } while (Interlocked.CompareExchange(ref _maximumConcurrency, active, current) != current);
        }
    }

    private sealed class FakeEstimateStore : ISourceSizeEstimateStore
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, InitialSourceCheck> _initial = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, SourceSizeEstimate> _estimates = new(StringComparer.OrdinalIgnoreCase);
        private readonly SourceEstimateContext _context = new("profile", "sources");
        public SourceEstimateContext CaptureContext() => _context;
        public bool IsCurrent(SourceEstimateContext context) => context == _context;
        public Task<SourceSizeEstimate?> GetFreshAsync(string contentId, SourceEstimateContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult<SourceSizeEstimate?>(_estimates.GetValueOrDefault(contentId));
        public Task<IReadOnlyDictionary<string, SourceSizeEstimate>> GetFreshBatchAsync(IReadOnlyCollection<string> contentIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, SourceSizeEstimate>>(_estimates.Where(item => contentIds.Contains(item.Key, StringComparer.OrdinalIgnoreCase))
                .ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase));
        public Task SaveAsync(SourceSizeEstimate estimate, SourceEstimateContext context, CancellationToken cancellationToken = default)
        {
            _estimates[estimate.ContentId] = estimate;
            return Task.CompletedTask;
        }
        public Task<IReadOnlyDictionary<string, InitialSourceCheck>> GetInitialChecksAsync(IReadOnlyCollection<string> contentIds,
            SourceEstimateContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, InitialSourceCheck>>(_initial.Where(item => contentIds.Contains(item.Key, StringComparer.OrdinalIgnoreCase))
                .ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase));
        public Task SaveInitialCheckAsync(InitialSourceCheck check, SourceEstimateContext context, CancellationToken cancellationToken = default)
        {
            if (IsCurrent(context)) _initial[check.ContentId] = check;
            return Task.CompletedTask;
        }
        public Task ClearInitialCheckAsync(string contentId, SourceEstimateContext context, CancellationToken cancellationToken = default)
        {
            if (IsCurrent(context)) _initial.TryRemove(contentId, out _);
            return Task.CompletedTask;
        }
    }
}
