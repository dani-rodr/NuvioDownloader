using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NuvioDownloader.Core.Abstractions;

namespace NuvioDownloader.Infrastructure.Library;

public sealed class LibraryCheckWorker(
    ILibrarySnapshotStore store,
    ILibraryCheckPreferencesStore preferences,
    CacheGenerationStore generations,
    IMaintenanceGate maintenanceGate,
    TimeProvider timeProvider,
    ILogger<LibraryCheckWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        try
        {
            await maintenanceGate.WaitForAdmissionAsync(stoppingToken);
            await WaitForTrustedLibraryContextAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        var failures = 0;
        var result = await RunCheckWhenAdmittedAsync("startup", stoppingToken);
        if (result is not null && result.SafeError is not null) failures++;
        while (true)
        {
            var interval = await preferences.GetIntervalMinutesAsync(stoppingToken);
            var backoffMultiplier = 1L << Math.Min(failures, 5);
            var backoffMinutes = Math.Min((long)interval * backoffMultiplier, Math.Max(interval, 360));
            await Task.Delay(TimeSpan.FromMinutes(backoffMinutes), timeProvider, stoppingToken);
            await WaitForTrustedLibraryContextAsync(stoppingToken);
            result = await RunCheckWhenAdmittedAsync("scheduled", stoppingToken);
            if (result is null) continue;
            failures = result.SafeError is null ? 0 : Math.Min(failures + 1, 5);
        }
    }

    private async Task WaitForTrustedLibraryContextAsync(CancellationToken cancellationToken)
    {
        while (!generations.IsLibraryTrusted)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), timeProvider, cancellationToken);
        }
    }

    private async Task<LibraryCheckStatus?> RunCheckWhenAdmittedAsync(string trigger, CancellationToken cancellationToken)
    {
        try
        {
            if (maintenanceGate.IsDraining)
            {
                return null;
            }
            return await store.RunCheckAsync(trigger, cancellationToken);
        }
        catch (MaintenanceInProgressException)
        {
            logger.LogInformation("Nuvio library check deferred during application maintenance.");
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            logger.LogWarning("Nuvio library check could not be completed.");
            return new LibraryCheckStatus(false, false, null, null, null, "library-check-failed");
        }
    }
}
