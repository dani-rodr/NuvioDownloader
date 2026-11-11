namespace NuvioDownloader.Core.Abstractions;

public interface IVideoFileValidator
{
    Task ValidateAsync(string filePath, CancellationToken cancellationToken = default);
}
