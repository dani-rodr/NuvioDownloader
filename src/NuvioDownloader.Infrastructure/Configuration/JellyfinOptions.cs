namespace NuvioDownloader.Infrastructure.Configuration;

public sealed class JellyfinOptions
{
    public string BaseUrl { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public string MediaRoot { get; set; } = "/media/movies";
    public string JellyfinMediaRoot { get; set; } = "/media/movies";
    public string CacheGeneration { get; set; } = "default";
}
