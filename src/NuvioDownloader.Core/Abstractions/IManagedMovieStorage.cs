using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Core.Storage;

namespace NuvioDownloader.Core.Abstractions;

public interface IManagedMovieStorage
{
    Task<StorageSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ManagedMovieFile>> GetManagedMoviesAsync(CancellationToken cancellationToken = default);
    Task SetAutoManageMissingPollsAsync(string contentId, int missingPolls, CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task<MediaFileAvailability> GetMediaFileAvailabilityAsync(string relativePath, CancellationToken cancellationToken = default) =>
        Task.FromResult(MediaFileAvailability.Unknown);
    string CreateStagingPath(string contentId);
    Task<ManagedMovieFile> PublishAsync(SavedMovie movie, DownloadCandidate candidate, string stagingPath, long sizeBytes, CancellationToken cancellationToken = default);
    Task<ManagedMovieFile> PublishAutomaticallyAsync(SavedMovie movie, DownloadCandidate candidate, string stagingPath,
        long sizeBytes, CancellationToken cancellationToken = default) =>
        PublishAsync(movie, candidate, stagingPath, sizeBytes, cancellationToken);
    Task<ManagedMovieFile> PublishWithProgressAsync(SavedMovie movie, DownloadCandidate candidate, string stagingPath,
        long sizeBytes, Action<long> copyProgress, Action finishing, CancellationToken cancellationToken = default) =>
        PublishAsync(movie, candidate, stagingPath, sizeBytes, cancellationToken);
    Task<ManagedMovieFile> PublishAutomaticallyWithProgressAsync(SavedMovie movie, DownloadCandidate candidate, string stagingPath,
        long sizeBytes, Action<long> copyProgress, Action finishing, CancellationToken cancellationToken = default) =>
        PublishAutomaticallyAsync(movie, candidate, stagingPath, sizeBytes, cancellationToken);
    Task DeleteManagedMovieAsync(string contentId, CancellationToken cancellationToken = default);
    Task<MovieDeletionPlan> PreviewManagedMovieDeletionAsync(string contentId, CancellationToken cancellationToken = default) =>
        Task.FromException<MovieDeletionPlan>(new NotSupportedException("Deletion previews are not supported by this storage implementation."));
    async Task<MovieDeletionResult> DeleteManagedMovieAsync(string contentId, string confirmationToken, CancellationToken cancellationToken = default)
    {
        await DeleteManagedMovieAsync(contentId, cancellationToken);
        return new(true, [], false, null);
    }
}
