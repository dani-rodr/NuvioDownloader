namespace NuvioDownloader.Infrastructure.Configuration;

public sealed class AioStreamsOptions
{
    public string ManifestUrl { get; set; } = string.Empty;
    public string UserUuid { get; set; } = string.Empty;
    public string UserPassword { get; set; } = string.Empty;
}
