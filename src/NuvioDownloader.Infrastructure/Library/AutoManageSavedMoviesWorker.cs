using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Jellyfin;
using NuvioDownloader.Core.Logging;
using NuvioDownloader.Core.Settings;

namespace NuvioDownloader.Infrastructure.Library;

public sealed class AutoManageSavedMoviesWorker(
    ILibrarySnapshotStore library,
    IApplicationSettingsStore settingsStore,
    IDownloadCoordinator downloads,
    IManagedMovieStorage storage,
    ISourceSizeEstimateStore sourceChecks,
    IAutoManageSuppressionStore suppressions,
    IJellyfinLibrary jellyfin,
    IApplicationEventLog eventLog,
    CacheGenerationStore generations,
    TimeProvider timeProvider,
    ILogger<AutoManageSavedMoviesWorker> logger) : BackgroundService
{
    private HashSet<string>? _previousSaved;
    private DateTimeOffset? _lastSuccessfulCheck;
    private string? _profileGeneration;
    private bool _disabledStateHandled;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5), timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await ReconcileAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch { logger.LogWarning("Automatic saved-movie reconciliation failed safely; the next successful poll will retry."); }
        }
    }

    internal async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        ApplicationSettingsReadResult settings;
        try { settings = await settingsStore.ReadAsync(cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            await CancelAutomaticJobsAsync(cancellationToken);
            if (!_disabledStateHandled)
            {
                await ResetMissingCountersAsync(cancellationToken);
                _disabledStateHandled = true;
            }
            ResetBaseline();
            logger.LogWarning("Automatic movie management settings are unavailable; automatic actions are paused.");
            return;
        }
        if (settings.IsCorrupt || !settings.Settings.AutoManageSavedMovies)
        {
            await CancelAutomaticJobsAsync(cancellationToken);
            if (!_disabledStateHandled)
            {
                await ResetMissingCountersAsync(cancellationToken);
                _disabledStateHandled = true;
            }
            ResetBaseline();
            return;
        }
        _disabledStateHandled = false;

        var snapshot = await library.GetSnapshotAsync(cancellationToken);
        if (!snapshot.Status.HasSuccessfulSnapshot || snapshot.Status.LastSucceededAt is not { } succeededAt)
        {
            await CancelAutomaticJobsAsync(cancellationToken);
            ResetBaseline();
            return;
        }
        var current = snapshot.Movies.Select(movie => movie.ContentId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        await CancelAutomaticJobsNotSavedAsync(current, cancellationToken);
        var profileGeneration = generations.Current.ProfileGeneration;

        // On enable or restart, reconcile every currently saved movie; present local files and active jobs are excluded.
        if (_previousSaved is null)
        {
            if (!string.Equals(settings.Settings.AutoManageProfileGeneration, profileGeneration, StringComparison.Ordinal))
                await ResetMissingCountersAsync(cancellationToken);
            await QueueAddedMoviesAsync(snapshot.Movies, cancellationToken);
            _previousSaved = current;
            _lastSuccessfulCheck = succeededAt;
            _profileGeneration = profileGeneration;
            return;
        }
        if (!string.Equals(_profileGeneration, profileGeneration, StringComparison.Ordinal))
        {
            await CancelAutomaticJobsAsync(cancellationToken);
            _previousSaved = current;
            _lastSuccessfulCheck = succeededAt;
            _profileGeneration = profileGeneration;
            await ResetMissingCountersAsync(cancellationToken);
            await QueueAddedMoviesAsync(snapshot.Movies, cancellationToken);
            return;
        }
        if (_lastSuccessfulCheck == succeededAt) return;

        var added = current.Except(_previousSaved, StringComparer.OrdinalIgnoreCase).ToArray();
        var removed = _previousSaved.Except(current, StringComparer.OrdinalIgnoreCase).ToArray();

        var addedMovies = added.Select(contentId => snapshot.Movies.FirstOrDefault(item =>
            item.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase))).OfType<NuvioDownloader.Core.Movies.SavedMovie>().ToArray();
        await QueueAddedMoviesAsync(addedMovies, cancellationToken);

        var managed = await storage.GetManagedMoviesAsync(cancellationToken);
        var managedById = managed
            .ToDictionary(item => item.ContentId, StringComparer.OrdinalIgnoreCase);
        var deletedAny = false;
        foreach (var contentId in removed)
        {
            await downloads.CancelAutomaticallyAsync(contentId, cancellationToken);
            await suppressions.ClearAsync(contentId, cancellationToken);
        }

        foreach (var movie in managedById.Values)
        {
            var contentId = movie.ContentId;
            var confirmations = current.Contains(contentId)
                ? 0
                : removed.Contains(contentId, StringComparer.OrdinalIgnoreCase)
                    ? 1
                    : Math.Min(movie.AutoManageMissingPolls + 1, 2);
            if (confirmations != movie.AutoManageMissingPolls)
                await storage.SetAutoManageMissingPollsAsync(contentId, confirmations, cancellationToken);
            if (confirmations < 2 || current.Contains(contentId)) continue;

            try
            {
                await storage.DeleteManagedMovieAsync(contentId, cancellationToken);
                deletedAny = true;
                var jellyfinMatches = await jellyfin.GetMoviesAsync(cancellationToken);
                var jellyfinMatch = jellyfinMatches.Where(item => item.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                if (jellyfinMatch.Length == 1)
                    await jellyfin.MarkLocallyDeletedAsync(jellyfinMatch[0].JellyfinItemId, cancellationToken);
                await WriteEventSafelyAsync("Information", "auto-manage.unsaved-deleted", "App-managed movie removed after two successful Nuvio checks confirmed it was unsaved.", contentId, cancellationToken: cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch
            {
                await WriteEventSafelyAsync("Warning", "auto-manage.delete-failed", "An app-managed movie could not be safely deleted.", contentId, cancellationToken: cancellationToken);
            }
        }

        if (deletedAny)
        {
            try
            {
                var result = await jellyfin.ScanAndSyncAsync(cancellationToken);
                if (!result.Succeeded)
                    await WriteEventSafelyAsync("Warning", "auto-manage.jellyfin-refresh-pending", "Local movie deletion succeeded, but Jellyfin refresh is pending.", cancellationToken: cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch
            {
                await WriteEventSafelyAsync("Warning", "auto-manage.jellyfin-refresh-pending", "Local movie deletion succeeded, but Jellyfin refresh is pending.", cancellationToken: cancellationToken);
            }
        }
        _previousSaved = current;
        _lastSuccessfulCheck = succeededAt;
    }

    private async Task QueueAddedMoviesAsync(IReadOnlyCollection<NuvioDownloader.Core.Movies.SavedMovie> movies,
        CancellationToken cancellationToken)
    {
        if (movies.Count == 0) return;
        var suppressed = await suppressions.GetSuppressedAsync(movies.Select(movie => movie.ContentId).ToArray(), cancellationToken);
        var localIds = (await storage.GetManagedMoviesAsync(cancellationToken)).Where(file => file.IsPresent)
            .Select(file => file.ContentId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var activeIds = downloads.GetJobs().Where(job => job.Status is DownloadStatus.Queued or DownloadStatus.Paused
                or DownloadStatus.Searching or DownloadStatus.Downloading or DownloadStatus.Copying or DownloadStatus.Finishing)
            .Select(job => job.ContentId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var context = sourceChecks.CaptureContext();
        var eligible = movies.Where(movie => !suppressed.Contains(movie.ContentId)
            && !localIds.Contains(movie.ContentId) && !activeIds.Contains(movie.ContentId)).ToArray();
        var checks = await sourceChecks.GetInitialChecksAsync(eligible.Select(movie => movie.ContentId).ToArray(), context, cancellationToken);
        foreach (var movie in eligible)
        {
            if (checks.TryGetValue(movie.ContentId, out var sourceCheck) && sourceCheck.Status == InitialSourceCheckStatus.NoSources)
            {
                await suppressions.SuppressAsync(movie.ContentId, "NoSources", cancellationToken);
                await WriteEventSafelyAsync("Information", "auto-manage.unavailable-skipped", "Automatic download skipped because the latest source check found no eligible cached source.", movie.ContentId, movie.Title, cancellationToken);
                continue;
            }
            try { await downloads.QueueAutomaticallyAsync(movie, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (InvalidOperationException)
            {
                await WriteEventSafelyAsync("Warning", "auto-manage.download-not-queued", "A newly saved movie could not be queued automatically.", movie.ContentId, movie.Title, cancellationToken);
                logger.LogInformation("Automatic download was not queued for content ID {ContentId}.", movie.ContentId);
            }
        }
    }

    private async Task WriteEventSafelyAsync(string severity, string code, string message, string? contentId = null,
        string? movieTitle = null, CancellationToken cancellationToken = default)
    {
        try { await eventLog.WriteAsync(severity, code, message, contentId, movieTitle, cancellationToken: cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { /* Event logging must not alter automatic movie operations. */ }
    }

    private async Task CancelAutomaticJobsAsync(CancellationToken cancellationToken)
    {
        foreach (var job in downloads.GetJobs())
        {
            try { await downloads.CancelAutomaticallyAsync(job.ContentId, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { logger.LogWarning("An automatic download could not be cancelled while Auto-manage is disabled."); }
        }
    }

    private async Task CancelAutomaticJobsNotSavedAsync(HashSet<string> savedContentIds, CancellationToken cancellationToken)
    {
        foreach (var job in downloads.GetJobs().Where(job => !savedContentIds.Contains(job.ContentId)))
        {
            try { await downloads.CancelAutomaticallyAsync(job.ContentId, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { logger.LogWarning("An unsaved automatic download could not be cancelled after recovery."); }
        }
    }

    private void ResetBaseline()
    {
        _previousSaved = null;
        _lastSuccessfulCheck = null;
        _profileGeneration = null;
    }

    private async Task ResetMissingCountersAsync(CancellationToken cancellationToken)
    {
        try
        {
            var movies = await storage.GetManagedMoviesAsync(cancellationToken);
            foreach (var movie in movies.Where(item => item.AutoManageMissingPolls > 0))
                await storage.SetAutoManageMissingPollsAsync(movie.ContentId, 0, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { logger.LogWarning("Automatic removal confirmations could not be reset; automatic deletion remains paused until storage is available."); }
    }
}
