using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NuvioDownloader.Infrastructure.Configuration;

namespace NuvioDownloader.Infrastructure.Library;

public sealed class CredentialCacheAcknowledgmentWorker(
    CacheGenerationStore generations,
    IOptions<MaintenanceControlOptions> options,
    ILogger<CredentialCacheAcknowledgmentWorker> logger,
    TimeProvider timeProvider) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            if (generations.Current.PendingRequestId is not null
                && generations.TryResolvePendingFromAcknowledgment(options.Value.CredentialCacheAcknowledgmentPath))
            {
                logger.LogInformation("A pending cache context was reconciled from the credential helper acknowledgment.");
            }
            await Task.Delay(TimeSpan.FromSeconds(2), timeProvider, stoppingToken);
        }
    }
}
