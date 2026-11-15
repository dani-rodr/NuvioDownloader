using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Infrastructure.Configuration;
using NuvioDownloader.Infrastructure.Maintenance;

namespace NuvioDownloader.Infrastructure.Sources;

public sealed class MovieSourcePreviewService(
    IMovieSourceResolver resolver,
    ISourceSizeEstimateStore estimates,
    IOptions<MediaOptions> mediaOptions,
    IMaintenanceGate maintenanceGate,
    TimeProvider? timeProvider = null) : IMovieSourcePreviewService
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _searchSlots = new(2, 2);
    private TimeProvider Clock => timeProvider ?? TimeProvider.System;

    public Task<MovieSourcePreview> GetAsync(SavedMovie movie, CancellationToken cancellationToken = default) =>
        GetCoreAsync(movie, forceRefresh: false, cancellationToken);

    public Task<MovieSourcePreview> RefreshAsync(SavedMovie movie, CancellationToken cancellationToken = default) =>
        GetCoreAsync(movie, forceRefresh: true, cancellationToken);

    private async Task<MovieSourcePreview> GetCoreAsync(SavedMovie movie, bool forceRefresh, CancellationToken cancellationToken)
    {
        var context = estimates.CaptureContext();
        var cacheKey = CacheKey(movie.ContentId, context);
        if (!forceRefresh && _cache.TryGetValue(cacheKey, out var inMemory)
            && inMemory.ExpiresAt > Clock.GetUtcNow())
        {
            return await AwaitCurrentAsync(inMemory, cacheKey, context, cancellationToken);
        }

        var persisted = forceRefresh ? null : await estimates.GetFreshAsync(movie.ContentId, context, cancellationToken);
        if (persisted is not null)
        {
            return new MovieSourcePreview(
                persisted.HasUsableSource ? MovieSourcePreviewStatus.Available : MovieSourcePreviewStatus.NoSources,
                null,
                persisted.HasUsableSource ? "A recent source estimate is available." : "No usable source was found recently.",
                persisted.SizeBytes,
                persisted.CheckedAt,
                persisted.ExpiresAt);
        }

        while (true)
        {
            if (!estimates.IsCurrent(context)) return ContextChangedPreview();
            if (_cache.TryGetValue(cacheKey, out var cached)
                && (cached.ExpiresAt > Clock.GetUtcNow() && !forceRefresh || cached.ExpiresAt == DateTimeOffset.MaxValue))
            {
                return await AwaitCurrentAsync(cached, cacheKey, context, cancellationToken);
            }

            var pending = new CacheEntry(DateTimeOffset.MaxValue, new Lazy<Task<MovieSourcePreview>>(
                () => SearchAsync(movie, context), LazyThreadSafetyMode.ExecutionAndPublication));
            var entry = _cache.AddOrUpdate(cacheKey, pending, (_, existing) =>
                existing.ExpiresAt == DateTimeOffset.MaxValue ? existing
                    : forceRefresh || existing.ExpiresAt <= Clock.GetUtcNow() ? pending : existing);

            try
            {
                var result = await entry.Result.Value.WaitAsync(cancellationToken);
                if (!estimates.IsCurrent(context))
                {
                    _cache.TryRemove(new KeyValuePair<string, CacheEntry>(cacheKey, entry));
                    return ContextChangedPreview();
                }
                if (result.Status == MovieSourcePreviewStatus.Failed)
                {
                    _cache.TryRemove(new KeyValuePair<string, CacheEntry>(cacheKey, entry));
                }
                else
                {
                    _cache.TryUpdate(cacheKey, entry with { ExpiresAt = Clock.GetUtcNow().Add(CacheDuration) }, entry);
                }
                PruneExpired();
                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                _cache.TryRemove(new KeyValuePair<string, CacheEntry>(cacheKey, entry));
                throw;
            }
        }
    }

    private async Task<MovieSourcePreview> AwaitCurrentAsync(CacheEntry entry, string cacheKey, SourceEstimateContext context, CancellationToken cancellationToken)
    {
        var result = await entry.Result.Value.WaitAsync(cancellationToken);
        if (estimates.IsCurrent(context)) return result;
        _cache.TryRemove(new KeyValuePair<string, CacheEntry>(cacheKey, entry));
        return ContextChangedPreview();
    }

    private static MovieSourcePreview ContextChangedPreview() =>
        new(MovieSourcePreviewStatus.Failed, null, "The source configuration changed during this check. Check the source again.");

    private static string CacheKey(string contentId, SourceEstimateContext context) =>
        string.Concat(context.ProfileGeneration, "\0", context.SourceGeneration, "\0", contentId);

    private async Task<MovieSourcePreview> SearchAsync(SavedMovie movie, SourceEstimateContext context)
    {
        using var operation = maintenanceGate.EnterOperation("source preview");
        await _searchSlots.WaitAsync();
        try
        {
            var result = await resolver.SearchAsync(movie);
            if (!estimates.IsCurrent(context)) return ContextChangedPreview();
            if (result.Candidates.Count == 0)
            {
                var noSourceCheckedAt = Clock.GetUtcNow();
                if (result.SourceErrorCount == 0)
                {
                    await estimates.SaveAsync(new SourceSizeEstimate(
                        movie.ContentId, null, false, noSourceCheckedAt, noSourceCheckedAt.Add(CacheDuration)), context);
                }

                return result.SourceErrorCount > 0
                    ? new MovieSourcePreview(MovieSourcePreviewStatus.Failed, null, "Some sources failed during search. Try again.")
                    : new MovieSourcePreview(MovieSourcePreviewStatus.NoSources, null, "No usable cached source was found.", null, noSourceCheckedAt, noSourceCheckedAt.Add(CacheDuration));
            }

            var candidate = result.Candidates[0];
            if (candidate.SizeBytes is <= 0 || candidate.SizeBytes > mediaOptions.Value.MaximumDownloadBytes)
            {
                return new MovieSourcePreview(MovieSourcePreviewStatus.Failed, null, "The source has invalid or unsupported size metadata.");
            }

            var checkedAt = Clock.GetUtcNow();
            await estimates.SaveAsync(new SourceSizeEstimate(
                movie.ContentId, candidate.SizeBytes, true, checkedAt, checkedAt.Add(CacheDuration)), context);
            if (!estimates.IsCurrent(context)) return ContextChangedPreview();
            return new MovieSourcePreview(MovieSourcePreviewStatus.Available, candidate, "Eligible source found.", candidate.SizeBytes, checkedAt, checkedAt.Add(CacheDuration));
        }
        catch (MaintenanceInProgressException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return new MovieSourcePreview(MovieSourcePreviewStatus.Failed, null, "The source search could not be completed.");
        }
        finally
        {
            _searchSlots.Release();
        }
    }

    private void PruneExpired()
    {
        var now = Clock.GetUtcNow();
        foreach (var (key, entry) in _cache)
        {
            if (entry.ExpiresAt <= now)
            {
                _cache.TryRemove(new KeyValuePair<string, CacheEntry>(key, entry));
            }
        }
    }

    private sealed record CacheEntry(DateTimeOffset ExpiresAt, Lazy<Task<MovieSourcePreview>> Result);
}
