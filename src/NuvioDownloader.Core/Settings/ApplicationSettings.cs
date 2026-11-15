namespace NuvioDownloader.Core.Settings;

public enum UpdateCheckFrequency
{
    FifteenMinutes,
    Hourly,
    EverySixHours,
    Daily
}

public sealed record ApplicationSettings(
    int SchemaVersion = 1,
    bool AutomaticUpdatesEnabled = true,
    UpdateCheckFrequency UpdateFrequency = UpdateCheckFrequency.FifteenMinutes,
    bool AutoManageSavedMovies = false,
    DateTimeOffset? AutoManageEnabledAt = null,
    string? AutoManageProfileGeneration = null);

public sealed record ApplicationSettingsReadResult(ApplicationSettings Settings, bool IsCorrupt, bool IsMissing = false);

public sealed record UpdateStatusSnapshot(
    bool HelperAvailable,
    bool CredentialEditorAvailable,
    string Status,
    string Message,
    DateTimeOffset? LastCheckAt,
    DateTimeOffset? UpdatedAt,
    string? AvailableDigest = null,
    string? RequestId = null);

public interface IApplicationSettingsStore
{
    Task<ApplicationSettingsReadResult> ReadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(ApplicationSettings settings, CancellationToken cancellationToken = default);
}

public interface IUpdateControlClient
{
    Task<UpdateStatusSnapshot> ReadStatusAsync(CancellationToken cancellationToken = default);
    Task<string> RequestCheckAsync(CancellationToken cancellationToken = default);
    Task<string> RequestApplyAsync(string digest, CancellationToken cancellationToken = default);
    Task<string> RequestUpdateNowAsync(CancellationToken cancellationToken = default);
}

public interface IIntegrationCredentialClient
{
    Task<string> SubmitAsync(
        IReadOnlyDictionary<string, string> changes,
        IReadOnlyCollection<string> clear,
        CancellationToken cancellationToken = default);
}
