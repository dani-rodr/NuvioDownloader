namespace NuvioDownloader.Core.Abstractions;

public interface IJellyfinLibraryRefresher
{
    Task RefreshMoviesAsync(CancellationToken cancellationToken = default);
}
