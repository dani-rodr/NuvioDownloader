using NuvioDownloader.Core.Movies;

namespace NuvioDownloader.Core.Abstractions;

public interface ILibrarySnapshotStore
{
    Task<LibrarySnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default);
    Task<LibraryCheckStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<LibraryChange>> GetChangesAsync(CancellationToken cancellationToken = default);
    Task<LibraryCheckStatus> RunCheckAsync(string trigger, CancellationToken cancellationToken = default);
    Task AdmitSavedMovieAsync(string contentId, Func<CancellationToken, Task> admission, CancellationToken cancellationToken = default);
}

public sealed record LibrarySnapshot(IReadOnlyList<SavedMovie> Movies, LibraryCheckStatus Status);

public sealed record LibraryCheckStatus(
    bool HasSuccessfulSnapshot,
    bool IsChecking,
    DateTimeOffset? LastCheckedAt,
    DateTimeOffset? LastSucceededAt,
    int? MovieCount,
    string? SafeError);

public sealed record LibraryChange(string ContentId, string Title, string ChangeType, DateTimeOffset DetectedAt);
