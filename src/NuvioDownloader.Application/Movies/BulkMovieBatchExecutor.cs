using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Movies;

namespace NuvioDownloader.Application.Movies;

public sealed record BulkMovieTarget(string ContentId, SavedMovie Movie, bool HasManagedFile, bool AlreadyLocal = false);

public sealed record BulkMovieBatchFailure(string ContentId, string Title, Exception Error);

public sealed record BulkMovieBatchResult(
    IReadOnlyList<string> SucceededContentIds,
    IReadOnlyList<BulkMovieBatchFailure> Failures,
    int SkippedCount);

public static class BulkMovieBatchExecutor
{
    public static async Task<BulkMovieBatchResult> ExecuteAsync(
        IReadOnlyList<string> targetIds,
        bool deleting,
        int initialSkipped,
        Func<string, BulkMovieTarget?> resolveCurrentTarget,
        Func<string, DownloadStatus?> getCurrentStatus,
        Func<SavedMovie, CancellationToken, Task> queueDownload,
        Func<string, CancellationToken, Task> deleteManagedFile,
        CancellationToken cancellationToken)
    {
        var succeeded = new List<string>();
        var failures = new List<BulkMovieBatchFailure>();
        var skipped = Math.Max(0, initialSkipped);

        for (var index = 0; index < targetIds.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var contentId = targetIds[index];
            var target = resolveCurrentTarget(contentId);
            var eligible = target is not null && (deleting
                ? BulkMovieEligibility.CanDelete(target.HasManagedFile, getCurrentStatus(contentId))
                : BulkMovieEligibility.CanDownload(target.HasManagedFile, getCurrentStatus(contentId), target.AlreadyLocal));
            if (!eligible)
            {
                skipped++;
                continue;
            }

            try
            {
                if (deleting)
                {
                    await deleteManagedFile(contentId, cancellationToken);
                }
                else
                {
                    await queueDownload(target!.Movie, cancellationToken);
                }
                succeeded.Add(contentId);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                failures.Add(new BulkMovieBatchFailure(contentId, target!.Movie.Title, exception));
                if (exception is IOException or InvalidOperationException)
                {
                    skipped += targetIds.Count - index - 1;
                    break;
                }
            }
        }

        return new BulkMovieBatchResult(succeeded, failures, skipped);
    }
}
