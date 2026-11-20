namespace NuvioDownloader.Core.Abstractions;

public sealed record NuvioProfile(int Index, string Name);

public interface INuvioProfileClient
{
    Task<IReadOnlyList<NuvioProfile>> GetProfilesAsync(CancellationToken cancellationToken = default);
}

public interface INuvioProfileSelectionStore
{
    Task<int?> GetSelectedProfileIndexAsync(CancellationToken cancellationToken = default);
    Task SetSelectedProfileIndexAsync(int profileIndex, CancellationToken cancellationToken = default);
}
