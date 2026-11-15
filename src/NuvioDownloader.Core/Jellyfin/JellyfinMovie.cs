namespace NuvioDownloader.Core.Jellyfin;

public sealed record JellyfinMovie(
    string ContentId,
    string JellyfinItemId,
    string Title,
    string ReleaseInfo,
    DateTimeOffset AddedAt,
    string? PosterTag,
    string? Description,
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
public sealed record JellyfinDeleteResult(bool Succeeded, bool SyncSucceeded, string? SafeError);
public sealed record JellyfinImageResult(byte[] Content, string ContentType);

public sealed record JellyfinServerConfiguration(string BaseUrl, string ApiKey);

public sealed record JellyfinConfigurationStatus(
    bool Configured,
    bool DatabaseConfigured,
    bool LegacyConfigurationAvailable,
    bool LegacyImportCompleted,
    bool IsAwaitingLegacyAcknowledgment,
    string? SafeError = null);

public sealed record JellyfinConfigurationSnapshot(
    JellyfinServerConfiguration? Configuration,
    string Generation,
    bool LegacyImportCompleted,
    bool IsAwaitingLegacyAcknowledgment,
    string? SafeError = null);

public interface IJellyfinConfigurationStore
{
    Task<JellyfinConfigurationSnapshot> GetActiveAsync(CancellationToken cancellationToken = default);
    Task<JellyfinConfigurationStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(JellyfinServerConfiguration configuration, CancellationToken cancellationToken = default);
    Task ImportLegacyAsync(CancellationToken cancellationToken = default);
    Task ClearAsync(CancellationToken cancellationToken = default);
}

public interface IJellyfinLibrary
{
    Task<IReadOnlyList<JellyfinMovie>> GetMoviesAsync(CancellationToken cancellationToken = default);
    Task<JellyfinSyncStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task<JellyfinSyncResult> SyncAsync(CancellationToken cancellationToken = default);
    Task<JellyfinSyncResult> ScanAndSyncAsync(CancellationToken cancellationToken = default);
    Task<JellyfinConnectionResult> TestConnectionAsync(CancellationToken cancellationToken = default);
    Task NotifyMovieCreatedAsync(string managedPath, CancellationToken cancellationToken = default);
    Task<JellyfinDeleteResult> DeleteMovieAsync(string contentId, string itemId, CancellationToken cancellationToken = default);
    Task<JellyfinImageResult?> GetPrimaryImageAsync(string itemId, CancellationToken cancellationToken = default);
}
