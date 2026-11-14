namespace NuvioDownloader.Core.Abstractions;

public interface ILibraryCheckPreferencesStore
{
    Task<int> GetIntervalMinutesAsync(CancellationToken cancellationToken = default);
    Task SetIntervalMinutesAsync(int minutes, CancellationToken cancellationToken = default);
}
