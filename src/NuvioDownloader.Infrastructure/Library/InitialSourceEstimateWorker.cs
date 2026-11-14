using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace NuvioDownloader.Infrastructure.Library;

public sealed class InitialSourceEstimateWorker(
    InitialSourceEstimateScanner scanner,
    TimeProvider timeProvider,
    ILogger<InitialSourceEstimateWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await scanner.CheckUnattemptedMoviesAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                logger.LogWarning("Initial movie source-size checks could not be completed; they will be retried later.");
            }

            await Task.Delay(TimeSpan.FromSeconds(30), timeProvider, stoppingToken);
        }
    }
}
