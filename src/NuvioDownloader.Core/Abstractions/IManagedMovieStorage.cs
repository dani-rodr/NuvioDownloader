using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Core.Storage;

namespace NuvioDownloader.Core.Abstractions;

public interface IManagedMovieStorage
{
    Task<StorageSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ManagedMovieFile>> GetManagedMoviesAsync(CancellationToken cancellationToken = default);
    string CreateStagingPath(string contentId);
    Task<ManagedMovieFile> PublishAsync(SavedMovie movie, DownloadCandidate candidate, string stagingPath, long sizeBytes, CancellationToken cancellationToken = default);
    Task DeleteManagedMovieAsync(string contentId, CancellationToken cancellationToken = default);
}
