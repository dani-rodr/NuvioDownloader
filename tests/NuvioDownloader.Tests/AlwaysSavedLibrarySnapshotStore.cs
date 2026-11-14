using NuvioDownloader.Core.Abstractions;

namespace NuvioDownloader.Tests;

internal sealed class AlwaysSavedLibrarySnapshotStore : ILibrarySnapshotStore
{
    public Task<LibrarySnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new LibrarySnapshot([], new LibraryCheckStatus(true, false, null, null, 0, null)));

    public Task<LibraryCheckStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new LibraryCheckStatus(true, false, null, null, 0, null));

    public Task<IReadOnlyList<LibraryChange>> GetChangesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<LibraryChange>>([]);

    public Task<LibraryCheckStatus> RunCheckAsync(string trigger, CancellationToken cancellationToken = default) =>
        GetStatusAsync(cancellationToken);

    public Task AdmitSavedMovieAsync(string contentId, Func<CancellationToken, Task> admission, CancellationToken cancellationToken = default) =>
        admission(cancellationToken);
}
