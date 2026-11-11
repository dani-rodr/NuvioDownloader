namespace NuvioDownloader.Infrastructure.Configuration;

public sealed class NuvioOptions
{
    public string ApiBaseUrl { get; set; } = "https://api.nuvio.tv";
    public string ApiKey { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public int? ProfileIndex { get; set; }
}
