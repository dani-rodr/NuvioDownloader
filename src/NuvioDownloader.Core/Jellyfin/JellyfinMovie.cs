namespace NuvioDownloader.Core.Jellyfin;

public sealed record JellyfinMovie(
    string ContentId,
    string JellyfinItemId,
    string Title,
    string ReleaseInfo,
    DateTimeOffset AddedAt,
    string? PosterTag,
    string? Description,
    string? ItemPath,
    DateTimeOffset SyncedAt);

public sealed record JellyfinSyncStatus(
    bool Configured,
    bool HasSnapshot,
    bool IsStale,
    DateTimeOffset? LastSucceededAt,
    DateTimeOffset? LastAttemptAt,
    string? SafeError,
    int MovieCount);

public sealed record JellyfinSyncResult(bool Succeeded, int MovieCount, string? SafeError, DateTimeOffset? CompletedAt);
public sealed record JellyfinConnectionResult(bool Succeeded, string? SafeError);

public interface IJellyfinLibrary
{
    Task<IReadOnlyList<JellyfinMovie>> GetMoviesAsync(CancellationToken cancellationToken = default);
    Task<JellyfinSyncStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task<JellyfinSyncResult> SyncAsync(CancellationToken cancellationToken = default);
    Task<JellyfinConnectionResult> TestConnectionAsync(CancellationToken cancellationToken = default);
    Task NotifyMovieCreatedAsync(string managedPath, CancellationToken cancellationToken = default);
}
