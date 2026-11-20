namespace NuvioDownloader.Core.Abstractions;

public sealed record NuvioProfile(int Index, string Name);

public interface INuvioProfileClient
{
    Task<IReadOnlyList<NuvioProfile>> GetProfilesAsync(CancellationToken cancellationToken = default);
}
