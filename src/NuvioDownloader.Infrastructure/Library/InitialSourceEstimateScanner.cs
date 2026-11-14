using Microsoft.Extensions.Logging;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Infrastructure.Maintenance;

namespace NuvioDownloader.Infrastructure.Library;

public sealed class InitialSourceEstimateScanner(
    ILibrarySnapshotStore library,
    ISourceSizeEstimateStore checks,
    IMovieSourcePreviewService previews,
    TimeProvider timeProvider,
    ILogger<InitialSourceEstimateScanner> logger)
{
    private const int MaximumConcurrentSearches = 2;

    public async Task<int> CheckUnattemptedMoviesAsync(CancellationToken cancellationToken = default)
    {
        var context = checks.CaptureContext();
        if (!checks.IsCurrent(context)) return 0;
        var snapshot = await library.GetSnapshotAsync(cancellationToken);
        if (!snapshot.Status.HasSuccessfulSnapshot || !checks.IsCurrent(context)) return 0;

        var movies = snapshot.Movies;
        var stored = await checks.GetInitialChecksAsync(movies.Select(movie => movie.ContentId).ToArray(), context, cancellationToken);
        var pending = movies.Where(movie => !stored.TryGetValue(movie.ContentId, out var state)
            || state.Status == InitialSourceCheckStatus.Checking).ToArray();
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
            await checks.SaveInitialCheckAsync(
                new InitialSourceCheck(movie.ContentId, InitialSourceCheckStatus.Checking, null, startedAt), context, token);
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
                await checks.SaveInitialCheckAsync(new InitialSourceCheck(
                    movie.ContentId,
                    status,
                    status == InitialSourceCheckStatus.Available ? preview.EstimatedSizeBytes : null,
                    checkedAt), context, token);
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
                    await checks.SaveInitialCheckAsync(new InitialSourceCheck(
                        movie.ContentId, InitialSourceCheckStatus.Failed, null, timeProvider.GetUtcNow()), context, token);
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
}
