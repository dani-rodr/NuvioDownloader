namespace NuvioDownloader.Infrastructure.Configuration;

public sealed class MaintenanceControlOptions
{
    public string RequestPath { get; set; } = string.Empty;
    public string AcknowledgmentPath { get; set; } = string.Empty;
    public string InboxPath { get; set; } = string.Empty;
    public string StatusPath { get; set; } = string.Empty;
    public string CredentialCacheAcknowledgmentPath { get; set; } = string.Empty;
}
