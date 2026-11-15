using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NuvioDownloader.Core.Jellyfin;

namespace NuvioDownloader.Infrastructure.Library;

public sealed class JellyfinSyncWorker(IJellyfinLibrary library, ILogger<JellyfinSyncWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = TimeSpan.Zero;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (delay > TimeSpan.Zero) await Task.Delay(delay, stoppingToken);
                var status = await library.GetStatusAsync(stoppingToken);
                if (status.Configured)
                {
                    var result = await library.SyncAsync(stoppingToken);
                    if (!result.Succeeded) logger.LogWarning("Jellyfin library sync did not complete ({SafeError}).", result.SafeError);
                }
                delay = TimeSpan.FromMinutes(15);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch
            {
                logger.LogWarning("Jellyfin library sync failed; the previous complete snapshot is retained.");
                delay = TimeSpan.FromMinutes(15);
            }
        }
    }
}
