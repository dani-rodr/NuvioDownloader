using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Infrastructure.Configuration;

namespace NuvioDownloader.Infrastructure.Sources;

public sealed class MovieSourcePreviewService(
    IMovieSourceResolver resolver,
    IOptions<MediaOptions> mediaOptions,
    IMaintenanceGate maintenanceGate) : IMovieSourcePreviewService
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _searchSlots = new(2, 2);

    public async Task<MovieSourcePreview> GetAsync(SavedMovie movie, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            if (_cache.TryGetValue(movie.ContentId, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
            {
                return await cached.Result.Value.WaitAsync(cancellationToken);
            }

            var pending = new CacheEntry(DateTimeOffset.MaxValue, new Lazy<Task<MovieSourcePreview>>(
                () => SearchAsync(movie), LazyThreadSafetyMode.ExecutionAndPublication));
            var entry = _cache.AddOrUpdate(movie.ContentId, pending, (_, existing) =>
                existing.ExpiresAt <= DateTimeOffset.UtcNow ? pending : existing);

            try
            {
                var result = await entry.Result.Value.WaitAsync(cancellationToken);
                if (result.Status == MovieSourcePreviewStatus.Failed)
                {
                    _cache.TryRemove(new KeyValuePair<string, CacheEntry>(movie.ContentId, entry));
                }
                else
                {
                    _cache.TryUpdate(movie.ContentId, entry with { ExpiresAt = DateTimeOffset.UtcNow.Add(CacheDuration) }, entry);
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
                _cache.TryRemove(new KeyValuePair<string, CacheEntry>(movie.ContentId, entry));
                throw;
            }
        }
    }

    private async Task<MovieSourcePreview> SearchAsync(SavedMovie movie)
    {
        using var operation = maintenanceGate.EnterOperation("source preview");
        await _searchSlots.WaitAsync();
        try
        {
            var result = await resolver.SearchAsync(movie);
            if (result.Candidates.Count == 0)
            {
                return result.SourceErrorCount > 0
                    ? new MovieSourcePreview(MovieSourcePreviewStatus.Failed, null, "Some sources failed during search. Try again.")
                    : new MovieSourcePreview(MovieSourcePreviewStatus.NoSources, null, "No usable cached source was found.");
            }

            var candidate = result.Candidates[0];
            if (candidate.SizeBytes is <= 0 || candidate.SizeBytes > mediaOptions.Value.MaximumDownloadBytes)
            {
                return new MovieSourcePreview(MovieSourcePreviewStatus.Failed, null, "The source has invalid or unsupported size metadata.");
            }

            return new MovieSourcePreview(MovieSourcePreviewStatus.Available, candidate, "Eligible source found.");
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
        var now = DateTimeOffset.UtcNow;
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
