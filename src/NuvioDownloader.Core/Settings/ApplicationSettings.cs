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
    bool AutomaticUpdatesEnabled = false,
    UpdateCheckFrequency UpdateFrequency = UpdateCheckFrequency.FifteenMinutes);

public sealed record ApplicationSettingsReadResult(ApplicationSettings Settings, bool IsCorrupt);

public interface IApplicationSettingsStore
{
    Task<ApplicationSettingsReadResult> ReadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(ApplicationSettings settings, CancellationToken cancellationToken = default);
}
