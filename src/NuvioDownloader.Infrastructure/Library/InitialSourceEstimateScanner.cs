using Microsoft.Extensions.Logging;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Jellyfin;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Infrastructure.Maintenance;

namespace NuvioDownloader.Infrastructure.Library;

public sealed class InitialSourceEstimateScanner(
    ILibrarySnapshotStore library,
    ISourceSizeEstimateStore checks,
    IMovieSourcePreviewService previews,
    TimeProvider timeProvider,
    ILogger<InitialSourceEstimateScanner> logger,
    IJellyfinLibrary? jellyfin = null,
    IManagedMovieStorage? storage = null)
{
    private const int MaximumConcurrentSearches = 2;

    public async Task<int> CheckUnattemptedMoviesAsync(CancellationToken cancellationToken = default)
    {
        var context = checks.CaptureContext();
        if (!checks.IsCurrent(context)) return 0;
        var snapshot = await library.GetSnapshotAsync(cancellationToken);
        if (!snapshot.Status.HasSuccessfulSnapshot || !checks.IsCurrent(context)) return 0;

        var movies = snapshot.Movies;
        var localIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (jellyfin is not null)
        {
            var jellyfinStatus = await jellyfin.GetStatusAsync(cancellationToken);
            if (jellyfinStatus.Configured && (!jellyfinStatus.HasSnapshot || jellyfinStatus.IsStale)) return 0;
            localIds.UnionWith((await jellyfin.GetMoviesAsync(cancellationToken)).Select(movie => movie.ContentId));
        }
        if (storage is not null)
            localIds.UnionWith((await storage.GetManagedMoviesAsync(cancellationToken)).Where(file => file.IsPresent).Select(file => file.ContentId));
        var stored = await checks.GetInitialChecksAsync(movies.Select(movie => movie.ContentId).ToArray(), context, cancellationToken);
        var now = timeProvider.GetUtcNow();
        var pending = movies.Where(movie => !localIds.Contains(movie.ContentId)
            && (!stored.TryGetValue(movie.ContentId, out var state)
                || (state.Status == InitialSourceCheckStatus.Checking && (state.NextRetryAt is null || state.NextRetryAt <= now))
                || ((state.Status is InitialSourceCheckStatus.NoSources or InitialSourceCheckStatus.Failed)
                    && state.NextRetryAt is { } due && due <= now))).ToArray();
        if (pending.Length == 0) return 0;

        var completed = 0;
        await Parallel.ForEachAsync(pending, new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = MaximumConcurrentSearches
        }, async (movie, token) =>
        {
            if (!checks.IsCurrent(context)) return;
            var startedAt = timeProvider.GetUtcNow();
            var previousRetryCount = stored.TryGetValue(movie.ContentId, out var prior) ? prior.RetryCount : 0;
            var attemptCount = Math.Min(previousRetryCount + 1, 16);
            await checks.SaveInitialCheckAsync(
                new InitialSourceCheck(movie.ContentId, InitialSourceCheckStatus.Checking, null, startedAt,
                    attemptCount, startedAt.AddMinutes(RetryDelayMinutes(attemptCount))), context, token);
            try
            {
                var preview = await previews.GetAsync(movie, token);
                if (!checks.IsCurrent(context)) return;
                var status = preview.Status switch
                {
                    MovieSourcePreviewStatus.Available when preview.EstimatedSizeBytes is > 0 => InitialSourceCheckStatus.Available,
                    MovieSourcePreviewStatus.Available => InitialSourceCheckStatus.SizeUnavailable,
                    MovieSourcePreviewStatus.NoSources => InitialSourceCheckStatus.NoSources,
                    _ => InitialSourceCheckStatus.Failed
                };
                var checkedAt = preview.CheckedAt ?? timeProvider.GetUtcNow();
                var retryCount = status is InitialSourceCheckStatus.NoSources or InitialSourceCheckStatus.Failed ? attemptCount : 0;
                DateTimeOffset? nextRetryAt = retryCount == 0 ? null : checkedAt.AddMinutes(RetryDelayMinutes(retryCount));
                await checks.SaveInitialCheckAsync(new InitialSourceCheck(
                    movie.ContentId,
                    status,
                    status == InitialSourceCheckStatus.Available ? preview.EstimatedSizeBytes : null,
                    checkedAt, retryCount, nextRetryAt), context, token);
                Interlocked.Increment(ref completed);
            }
            catch (MaintenanceInProgressException)
            {
                await checks.ClearInitialCheckAsync(movie.ContentId, context, CancellationToken.None);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                if (checks.IsCurrent(context))
                {
                    var checkedAt = timeProvider.GetUtcNow();
                    var retryCount = attemptCount;
                    var delayMinutes = RetryDelayMinutes(retryCount);
                    await checks.SaveInitialCheckAsync(new InitialSourceCheck(
                        movie.ContentId, InitialSourceCheckStatus.Failed, null, checkedAt, retryCount,
                        checkedAt.AddMinutes(delayMinutes)), context, token);
                    Interlocked.Increment(ref completed);
                }
            }
        });

        if (completed > 0)
        {
            logger.LogInformation("Initial source-size checks completed for {CompletedCount} movies.", completed);
        }
        return completed;
    }

    private static int RetryDelayMinutes(int attempt) => Math.Min(360, 5 * (1 << Math.Min(Math.Max(attempt - 1, 0), 7)));
}
