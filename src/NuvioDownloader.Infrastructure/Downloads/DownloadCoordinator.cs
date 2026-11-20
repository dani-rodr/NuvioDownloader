using System.Collections.Concurrent;
using System.Net;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Core.Logging;
using NuvioDownloader.Core.Jellyfin;
using NuvioDownloader.Infrastructure.Configuration;
using NuvioDownloader.Infrastructure.Library;

namespace NuvioDownloader.Infrastructure.Downloads;

public sealed class DownloadCoordinator(
    IMovieSourceResolver sourceResolver,
    IManagedMovieStorage storage,
    SafeDownloadTransport downloadTransport,
    IOptions<MediaOptions> mediaOptions,
    IApplicationEventLog eventLog,
    IMaintenanceGate maintenanceGate,
    ILibrarySnapshotStore librarySnapshots,
    IDbContextFactory<LibraryDbContext> databaseContexts,
    IJellyfinLibrary? jellyfin = null,
    IAutoManageSuppressionStore? autoManageSuppressions = null) : BackgroundService, IDownloadCoordinator
{
    private const long ProgressUpdateIntervalBytes = 2 * 1024 * 1024;
    private readonly Channel<QueuedDownload> _queue = Channel.CreateBounded<QueuedDownload>(new BoundedChannelOptions(20)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.Wait
    });
    private readonly ConcurrentDictionary<string, DownloadJobSnapshot> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cancellations = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _automaticDownloads = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<QueuedDownload> _pausedDownloads = new();
    private readonly PersistedDownloadQueue _pendingQueue = new(mediaOptions.Value.StateRoot, databaseContexts);
    private readonly TaskCompletionSource _recoveryReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task QueueAsync(SavedMovie movie, CancellationToken cancellationToken = default) =>
        EnqueueAsync(movie, automaticallyManaged: false, cancellationToken);

    public Task QueueAutomaticallyAsync(SavedMovie movie, CancellationToken cancellationToken = default) =>
        EnqueueAsync(movie, automaticallyManaged: true, cancellationToken);

    private async Task EnqueueAsync(SavedMovie movie, bool automaticallyManaged, CancellationToken cancellationToken)
    {
        await _recoveryReady.Task.WaitAsync(cancellationToken);
        using var operation = maintenanceGate.EnterOperation("download queue admission");
        await librarySnapshots.AdmitSavedMovieAsync(movie.ContentId,
            async admissionToken =>
            {
                if ((await storage.GetManagedMoviesAsync(admissionToken)).Any(file => file.IsPresent
                    && file.ContentId.Equals(movie.ContentId, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("This movie is already available in managed storage.");
                if (jellyfin is not null)
                {
                    var status = await jellyfin.GetStatusAsync(admissionToken);
                    if (status.Configured)
                    {
                        if (!status.HasSnapshot || status.IsStale)
                        {
                            var sync = await jellyfin.SyncAsync(admissionToken);
                            if (!sync.Succeeded)
                                throw new InvalidOperationException("Jellyfin availability could not be verified. Retry after its library sync succeeds.");
                        }
                        var local = await jellyfin.GetMoviesAsync(admissionToken);
                        if (local.Any(item => item.ContentId.Equals(movie.ContentId, StringComparison.OrdinalIgnoreCase)))
                            throw new InvalidOperationException("This movie is already available in Jellyfin.");
                    }
                }
                await EnqueueCurrentSavedMovieAsync(movie, automaticallyManaged, admissionToken);
            }, cancellationToken);
    }

    private async Task EnqueueCurrentSavedMovieAsync(SavedMovie movie, bool automaticallyManaged, CancellationToken cancellationToken)
    {
        CancellationTokenSource? cancellation = null;
        var persisted = false;
        try
        {
            if (_jobs.TryGetValue(movie.ContentId, out var existing)
                && existing.Status is DownloadStatus.Queued or DownloadStatus.Searching or DownloadStatus.Downloading or DownloadStatus.Copying or DownloadStatus.Finishing)
            {
                throw new InvalidOperationException("A download for this movie is already in progress.");
            }

            cancellation = new CancellationTokenSource();
            if (!_cancellations.TryAdd(movie.ContentId, cancellation))
            {
                throw new InvalidOperationException("A download for this movie is already in progress.");
            }

            await _pendingQueue.AddAsync(movie, automaticallyManaged, cancellationToken);
            persisted = true;
            SetJob(movie, DownloadStatus.Queued, 0, null, null);
            if (automaticallyManaged) _automaticDownloads.TryAdd(movie.ContentId, 0);
            await _queue.Writer.WriteAsync(new QueuedDownload(movie, cancellation, automaticallyManaged), cancellationToken);
        }
        catch
        {
            if (persisted)
            {
                await _pendingQueue.RemoveAsync(movie.ContentId, CancellationToken.None);
            }
            if (cancellation is not null)
            {
                _cancellations.TryRemove(new KeyValuePair<string, CancellationTokenSource>(movie.ContentId, cancellation));
            }
            cancellation?.Dispose();
            throw;
        }

        try
        {
            await eventLog.WriteAsync("Information", "download.queued", "Download queued.", movie.ContentId, movie.Title);
        }
        catch
        {
            // Event logging must not change queue admission.
        }
    }

    public async Task CancelAsync(string contentId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var operation = maintenanceGate.EnterOperation("download cancellation");
        if (_cancellations.TryGetValue(contentId, out var cancellation))
        {
            try
            {
                cancellation.Cancel();
                await _pendingQueue.MarkCancelledAsync(contentId, CancellationToken.None);
                if (_jobs.TryGetValue(contentId, out var cancelledJob))
                {
                    await eventLog.WriteAsync("Information", "download.cancel_requested", "Download cancellation requested.", contentId, cancelledJob.Title, cancellationToken: cancellationToken);
                }
                if (_jobs.TryGetValue(contentId, out var job) && job.Status is DownloadStatus.Queued or DownloadStatus.Paused)
                {
                    _jobs[contentId] = job with
                    {
                        Status = DownloadStatus.Cancelled,
                        Error = "Download cancelled.",
                        UpdatedAt = DateTimeOffset.UtcNow
                    };
                }
            }
            catch (ObjectDisposedException)
            {
                // The job finished while cancellation was requested.
            }
        }
    }

    public async Task CancelAutomaticallyAsync(string contentId, CancellationToken cancellationToken = default)
    {
        if (!_automaticDownloads.TryRemove(contentId, out _)) return;
        try { await CancelAsync(contentId, cancellationToken); }
        catch (MaintenanceInProgressException)
        {
            _automaticDownloads.TryAdd(contentId, 0);
        }
        catch
        {
            _automaticDownloads.TryAdd(contentId, 0);
            throw;
        }
    }

    public IReadOnlyList<DownloadJobSnapshot> GetJobs() =>
        _jobs.Values.OrderByDescending(job => job.UpdatedAt).ToArray();

    public async Task CancelForMaintenanceAsync(CancellationToken cancellationToken)
    {
        using var cleanup = maintenanceGate.EnterCancellationCleanup();
        foreach (var (contentId, cancellation) in _cancellations)
        {
            try { cancellation.Cancel(); }
            catch (ObjectDisposedException) { continue; }
            await _pendingQueue.MarkCancelledAsync(contentId, cancellationToken);
        }

        while (_queue.Reader.TryRead(out var queued))
        {
            if (queued.Cancellation.IsCancellationRequested) await FinishCancelledAsync(queued);
            else PauseQueuedDownload(queued);
        }
        var pausedCount = _pausedDownloads.Count;
        for (var index = 0; index < pausedCount && _pausedDownloads.TryDequeue(out var paused); index++)
        {
            if (paused.Cancellation.IsCancellationRequested) await FinishCancelledAsync(paused);
            else _pausedDownloads.Enqueue(paused);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RestorePendingDownloadsAsync(stoppingToken);
            _recoveryReady.TrySetResult();

            while (!stoppingToken.IsCancellationRequested)
            {
                if (maintenanceGate.IsDraining)
                {
                    while (_queue.Reader.TryRead(out var pending))
                    {
                        if (pending.Cancellation.IsCancellationRequested)
                        {
                            using var cleanup = maintenanceGate.EnterCancellationCleanup();
                            await FinishCancelledAsync(pending);
                        }
                        else PauseQueuedDownload(pending);
                    }
                    var pausedCount = _pausedDownloads.Count;
                    for (var index = 0; index < pausedCount && _pausedDownloads.TryDequeue(out var paused); index++)
                    {
                        if (paused.Cancellation.IsCancellationRequested)
                        {
                            using var cleanup = maintenanceGate.EnterCancellationCleanup();
                            await FinishCancelledAsync(paused);
                        }
                        else _pausedDownloads.Enqueue(paused);
                    }
                    await maintenanceGate.WaitForAdmissionAsync(stoppingToken);
                    continue;
                }

                QueuedDownload queued;
                if (!_pausedDownloads.TryDequeue(out queued!))
                {
                    if (!await _queue.Reader.WaitToReadAsync(stoppingToken))
                    {
                        break;
                    }
                    if (!_queue.Reader.TryRead(out queued!))
                    {
                        continue;
                    }
                }

                if (queued.Cancellation.IsCancellationRequested)
                {
                    IDisposable cancellationCleanup;
                    try
                    {
                        cancellationCleanup = maintenanceGate.IsDraining
                            ? maintenanceGate.EnterCancellationCleanup()
                            : maintenanceGate.EnterOperation("cancelled download cleanup");
                    }
                    catch (MaintenanceInProgressException)
                    {
                        PauseQueuedDownload(queued);
                        continue;
                    }

                    using (cancellationCleanup)
                    {
                        await FinishCancelledAsync(queued);
                    }
                    continue;
                }

                IDisposable operation;
                try
                {
                    operation = maintenanceGate.EnterOperation("download");
                }
                catch (MaintenanceInProgressException)
                {
                    PauseQueuedDownload(queued);
                    continue;
                }

                if (await ProcessAsync(queued, operation, stoppingToken))
                {
                    _pausedDownloads.Enqueue(queued);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _recoveryReady.TrySetCanceled(stoppingToken);
            throw;
        }
        catch
        {
            var failure = new InvalidDataException("Pending download recovery could not be completed safely.");
            _recoveryReady.TrySetException(failure);
            throw failure;
        }
        finally
        {
            while (_queue.Reader.TryRead(out var queued))
            {
                _cancellations.TryRemove(queued.Movie.ContentId, out _);
                queued.Cancellation.Dispose();
            }
            while (_pausedDownloads.TryDequeue(out var queued))
            {
                _cancellations.TryRemove(queued.Movie.ContentId, out _);
                queued.Cancellation.Dispose();
            }
        }
    }

    public Task WaitForRecoveryAsync(CancellationToken cancellationToken = default) =>
        _recoveryReady.Task.WaitAsync(cancellationToken);

    private async Task RestorePendingDownloadsAsync(CancellationToken cancellationToken)
    {
        var pending = await _pendingQueue.ReadAsync(cancellationToken);
        if (pending.Count == 0)
        {
            return;
        }

        var managedIds = (await storage.GetManagedMoviesAsync(cancellationToken))
            .Select(file => file.ContentId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in pending)
        {
            await CleanupCheckpointAsync(item, cancellationToken);
            if (item.Cancelled || managedIds.Contains(item.Movie.ContentId))
            {
                await _pendingQueue.RemoveAsync(item.Movie.ContentId, cancellationToken);
                continue;
            }

            var cancellation = new CancellationTokenSource();
            if (!_cancellations.TryAdd(item.Movie.ContentId, cancellation))
            {
                cancellation.Dispose();
                throw new InvalidDataException("The persisted download queue contains duplicate work.");
            }
            SetJob(item.Movie, DownloadStatus.Queued, 0, null,
                item.BytesReceived > 0 ? "Restarting the requested download from byte zero after interruption." : null);
            if (item.AutomaticallyManaged) _automaticDownloads.TryAdd(item.Movie.ContentId, 0);
            await _queue.Writer.WriteAsync(new QueuedDownload(item.Movie, cancellation, item.AutomaticallyManaged), cancellationToken);
        }
    }

    private async Task CleanupCheckpointAsync(PersistedDownloadQueue.PendingDownload item, CancellationToken cancellationToken)
    {
        if (item.StagingFileName is not null)
        {
            // Validate the configured media/staging identities before deleting any persisted path.
            await storage.GetSnapshotAsync(cancellationToken);
            var stagingRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(mediaOptions.Value.StagingRoot));
            var path = Path.Combine(stagingRoot, item.StagingFileName);
            var fullPath = Path.GetFullPath(path);
            if (!string.Equals(Path.GetDirectoryName(fullPath), stagingRoot,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                throw new InvalidDataException("A persisted download checkpoint is outside staging storage.");
            }

            try
            {
                var attributes = File.GetAttributes(fullPath);
                if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) != 0)
                {
                    throw new InvalidDataException("A persisted staging checkpoint is not a regular file.");
                }
                File.Delete(fullPath);
            }
            catch (FileNotFoundException)
            {
                // The process may have exited after removing the partial but before clearing the checkpoint.
            }
        }

        await _pendingQueue.ClearCheckpointAsync(item.Movie.ContentId, cancellationToken);
    }

    private void PauseQueuedDownload(QueuedDownload queued)
    {
        SetJob(queued.Movie, DownloadStatus.Paused, 0, null, "Paused for application maintenance.");
        _pausedDownloads.Enqueue(queued);
    }

    private async Task FinishCancelledAsync(QueuedDownload queued)
    {
        SetJob(queued.Movie, DownloadStatus.Cancelled, 0, null, "Download cancelled.");
        await _pendingQueue.RemoveAsync(queued.Movie.ContentId, CancellationToken.None);
        _cancellations.TryRemove(queued.Movie.ContentId, out _);
        _automaticDownloads.TryRemove(queued.Movie.ContentId, out _);
        queued.Cancellation.Dispose();
    }

    private async Task<bool> ProcessAsync(QueuedDownload queued, IDisposable operation, CancellationToken stoppingToken)
    {
        var movie = queued.Movie;
        var drainToken = maintenanceGate.DrainToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, queued.Cancellation.Token, drainToken);
        var token = cancellation.Token;
        string? stagingPath = null;
        var pausedForMaintenance = false;
        var cleanupSucceeded = true;
        var stage = "preparation";

        try
        {
            token.ThrowIfCancellationRequested();
            if (queued.AutomaticallyManaged)
            {
                try
                {
                    await librarySnapshots.AdmitSavedMovieAsync(movie.ContentId, _ => Task.CompletedTask, token);
                }
                catch (InvalidOperationException)
                {
                    SetJob(movie, DownloadStatus.Cancelled, 0, null, "Automatic download stopped because the movie is no longer in the current saved Nuvio snapshot.");
                    return false;
                }
            }
            var previousCheckpoint = (await _pendingQueue.ReadAsync(token))
                .FirstOrDefault(item => string.Equals(item.Movie.ContentId, movie.ContentId, StringComparison.OrdinalIgnoreCase));
            if (previousCheckpoint is not null)
            {
                await CleanupCheckpointAsync(previousCheckpoint, token);
            }

            SetJob(movie, DownloadStatus.Searching, 0, null, null);
            stage = "source-search";
            await eventLog.WriteAsync("Information", "source.search_started", "Searching for eligible cached sources.", movie.ContentId, movie.Title);
            var search = await sourceResolver.SearchAsync(movie, token);
            await eventLog.WriteAsync("Information", "source.search_completed", search.Candidates.Count == 0
                ? "Source search returned no eligible candidates."
                : "Source search found an eligible candidate.", movie.ContentId, movie.Title);
            if (search.SourceErrorCount > 0 && search.Candidates.Count > 0)
            {
                await eventLog.WriteAsync("Warning", "source.search_partial_failure",
                    $"Source search found {search.Candidates.Count} eligible candidate(s), but {search.SourceErrorCount} source(s) reported an error.",
                    movie.ContentId, movie.Title);
            }
            if (search.Candidates.Count == 0)
            {
                if (search.SourceErrorCount > 0)
                {
                    SetJob(movie, DownloadStatus.Failed, 0, null, "Some sources failed during search. Refresh and retry.");
                    await eventLog.WriteAsync("Error", "source.search_failed",
                        $"No eligible cached source was found; {search.SourceErrorCount} source(s) reported an error.",
                        movie.ContentId, movie.Title);
                }
                else
                {
                    if (queued.AutomaticallyManaged && autoManageSuppressions is not null)
                        await autoManageSuppressions.SuppressAsync(movie.ContentId, "NoSources", token);
                    SetJob(movie, DownloadStatus.NoSources, 0, null, "AIOStreams returned no cached download sources.");
                    await eventLog.WriteAsync("Information", "source.no_cached_candidates",
                        "No eligible cached source was returned; this can be a normal availability outcome.", movie.ContentId, movie.Title);
                }
                return false;
            }

            var candidate = search.Candidates[0];
            stage = "transfer";
            if (candidate.SizeBytes.HasValue
                && (candidate.SizeBytes.Value <= 0 || candidate.SizeBytes.Value > mediaOptions.Value.MaximumDownloadBytes))
            {
                SetJob(movie, DownloadStatus.Failed, 0, candidate.SizeBytes, "The source has invalid or unsupported size metadata.");
                await eventLog.WriteAsync("Error", "download.invalid_source_size",
                    "The selected source reported invalid or unsupported size metadata.", movie.ContentId, movie.Title);
                return false;
            }

            var snapshot = await storage.GetSnapshotAsync(token);
            var estimatedBytes = candidate.SizeBytes ?? 0;
            if (!queued.AutomaticallyManaged && estimatedBytes > 0
                && snapshot.StagingAvailableBytes - estimatedBytes < mediaOptions.Value.MinimumFreeSpaceBytes)
            {
                SetJob(movie, DownloadStatus.Failed, 0, estimatedBytes, "Insufficient staging space while preserving the configured reserve.");
                await eventLog.WriteAsync("Error", "download.staging_space_insufficient",
                    "The transfer was not started because staging space would fall below the configured reserve.", movie.ContentId, movie.Title);
                return false;
            }

            stagingPath = storage.CreateStagingPath(movie.ContentId);
            await _pendingQueue.RecordCheckpointAsync(movie.ContentId, Path.GetFileName(stagingPath), 0, token);
            await DownloadCandidateAsync(movie, candidate, stagingPath, queued.AutomaticallyManaged, async received =>
                await _pendingQueue.RecordCheckpointAsync(movie.ContentId, Path.GetFileName(stagingPath), received, token), token);
        }
        catch (OperationCanceledException) when (queued.Cancellation.IsCancellationRequested)
        {
            SetJob(movie, DownloadStatus.Cancelled, 0, null, "Download cancelled.");
            await eventLog.WriteAsync("Information", "download.cancelled", "Download cancelled.", movie.ContentId, movie.Title);
        }
        catch (OperationCanceledException) when (drainToken.IsCancellationRequested || stoppingToken.IsCancellationRequested)
        {
            pausedForMaintenance = true;
            var current = _jobs.TryGetValue(movie.ContentId, out var job) ? job : null;
            SetJob(movie, DownloadStatus.Paused, current?.BytesReceived ?? 0, current?.TotalBytes, "Paused safely; the requested download will restart from byte zero after maintenance.");
        }
        catch (Exception exception)
        {
            var safeError = SafeError(exception, stage);
            SetJob(movie, DownloadStatus.Failed, 0, null, safeError);
            await eventLog.WriteAsync("Error", stage == "source-search" ? "source.search_request_failed" : "download.failed",
                $"{stage}: {safeError}", movie.ContentId, movie.Title);
        }
        finally
        {
            if (stagingPath is not null)
            {
                try
                {
                    var attributes = File.GetAttributes(stagingPath);
                    if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                    {
                        throw new IOException("The staging cleanup target is not a regular file.");
                    }
                    File.Delete(stagingPath);
                }
                catch (FileNotFoundException)
                {
                    // The process may have exited after publication or after removing the partial.
                }
                catch (Exception cleanupException) when (cleanupException is IOException or UnauthorizedAccessException)
                {
                    cleanupSucceeded = false;
                    await eventLog.WriteAsync("Warning", "download.staging_cleanup_failed", "Temporary download cleanup failed.", movie.ContentId, movie.Title);
                }
            }

            if (cleanupSucceeded)
            {
                await _pendingQueue.ClearCheckpointAsync(movie.ContentId, CancellationToken.None);
            }
            if (!pausedForMaintenance && cleanupSucceeded)
            {
                await _pendingQueue.RemoveAsync(movie.ContentId, CancellationToken.None);
                _cancellations.TryRemove(movie.ContentId, out _);
                _automaticDownloads.TryRemove(movie.ContentId, out _);
                queued.Cancellation.Dispose();
            }

            cancellation.Dispose();
            if (cleanupSucceeded)
            {
                operation.Dispose();
            }
        }

        return pausedForMaintenance;
    }

    private async Task DownloadCandidateAsync(
        SavedMovie movie,
        DownloadCandidate candidate,
        string stagingPath,
        bool automaticallyManaged,
        Func<long, Task> checkpointProgressAsync,
        CancellationToken cancellationToken)
    {
        using var response = await downloadTransport.SendAsync(candidate, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"The selected source returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        }

        var responseLength = response.Content.Headers.ContentLength;
        var totalBytes = responseLength ?? candidate.SizeBytes;
        var snapshot = await storage.GetSnapshotAsync(cancellationToken);
        if (responseLength is <= 0 || responseLength > mediaOptions.Value.MaximumDownloadBytes)
        {
            throw new IOException("The response has invalid or unsupported size information.");
        }
        if (automaticallyManaged && responseLength is > 0)
        {
            await MakeAutomaticStorageSpaceAsync(responseLength.Value, cancellationToken);
            snapshot = await storage.GetSnapshotAsync(cancellationToken);
        }
        if (totalBytes > 0 && snapshot.StagingAvailableBytes - totalBytes < mediaOptions.Value.MinimumFreeSpaceBytes)
        {
            throw new IOException("Insufficient staging space while preserving the configured reserve.");
        }
        if (totalBytes > 0 && !snapshot.StagingSharesMediaFilesystem
            && snapshot.AvailableBytes - totalBytes < mediaOptions.Value.MinimumFreeSpaceBytes)
        {
            throw new IOException("Insufficient media destination space while preserving the configured reserve.");
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is "text/html" or "application/json" or "text/plain")
        {
            throw new InvalidDataException("The source returned a non-media response.");
        }

        SetJob(movie, DownloadStatus.Downloading, 0, totalBytes, null);
        long received = 0;
        await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
        await using (var target = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true))
        {
            var buffer = new byte[1024 * 1024];
            long nextProgress = ProgressUpdateIntervalBytes;
            while (true)
            {
                var read = await source.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                {
                    break;
                }

                received = checked(received + read);
                if (received > mediaOptions.Value.MaximumDownloadBytes || (responseLength is > 0 && received > responseLength))
                {
                    throw new IOException("The source exceeded its advertised or configured maximum size.");
                }

                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                if (received >= nextProgress)
                {
                    var currentSnapshot = await storage.GetSnapshotAsync(cancellationToken);
                    if (currentSnapshot.StagingAvailableBytes < mediaOptions.Value.MinimumFreeSpaceBytes
                        || (!currentSnapshot.StagingSharesMediaFilesystem
                            && currentSnapshot.AvailableBytes < mediaOptions.Value.MinimumFreeSpaceBytes))
                    {
                        throw new IOException("Download stopped to preserve the configured free-space reserve.");
                    }
                    SetJob(movie, DownloadStatus.Downloading, received, totalBytes, null);
                    await checkpointProgressAsync(received);
                    nextProgress = received + ProgressUpdateIntervalBytes;
                }
            }

            await target.FlushAsync(cancellationToken);
        }
        if (received == 0 || (responseLength is > 0 && received != responseLength))
        {
            throw new IOException("The source ended before the advertised media size was received.");
        }

        SetJob(movie, DownloadStatus.Copying, 0, received, null);
        void ReportCopyProgress(long copied) => SetJob(movie, DownloadStatus.Copying, copied, received, null);
        void ReportFinishing() => SetJob(movie, DownloadStatus.Finishing, received, received, null);
        var published = automaticallyManaged
            ? await storage.PublishAutomaticallyWithProgressAsync(movie, candidate, stagingPath, received,
                ReportCopyProgress, ReportFinishing, CancellationToken.None)
            : await storage.PublishWithProgressAsync(movie, candidate, stagingPath, received,
                ReportCopyProgress, ReportFinishing, CancellationToken.None);
        SetJob(movie, DownloadStatus.Completed, received, totalBytes ?? received, null);
        await eventLog.WriteAsync("Information", "download.published", "Download transferred and published to managed storage.", movie.ContentId, movie.Title);
        if (jellyfin is not null)
        {
            try { await jellyfin.NotifyMovieCreatedAsync(published.FullPath, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch { await eventLog.WriteAsync("Warning", "jellyfin.index-notification-failed", "Jellyfin could not be notified about the published movie. The download remains available in managed storage; refresh the Jellyfin library if it does not appear.", movie.ContentId, movie.Title); }
        }
    }

    private async Task MakeAutomaticStorageSpaceAsync(long requiredBytes, CancellationToken cancellationToken)
    {
        var snapshot = await storage.GetSnapshotAsync(cancellationToken);
        var reserve = mediaOptions.Value.MinimumFreeSpaceBytes;
        var mediaRequiredBytes = requiredBytes + (snapshot.StagingSharesMediaFilesystem ? requiredBytes : 0) + reserve;
        var stageDeficit = Math.Max(0, mediaRequiredBytes - snapshot.StagingAvailableBytes);
        if (stageDeficit > 0 && !snapshot.StagingSharesMediaFilesystem)
            throw new IOException("Insufficient staging space; automatic eviction cannot reclaim the separate staging filesystem.");
        var mediaDeficit = snapshot.StagingSharesMediaFilesystem ? stageDeficit : Math.Max(0, requiredBytes + reserve - snapshot.AvailableBytes);
        if (mediaDeficit <= 0) return;

        var eligible = (await storage.GetManagedMoviesAsync(cancellationToken))
            .Where(movie => movie.IsPresent && movie.IsAutomaticallyManaged && movie.NuvioAddedAt is not null)
            .OrderBy(movie => movie.NuvioAddedAt)
            .ToArray();
        if (eligible.Sum(movie => movie.SizeBytes) < mediaDeficit)
            throw new IOException("Not enough automatically managed movie storage can be reclaimed safely.");

        foreach (var movie in eligible)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (autoManageSuppressions is not null)
                await autoManageSuppressions.SuppressAsync(movie.ContentId, "Evicted", cancellationToken);
            await storage.DeleteManagedMovieAsync(movie.ContentId, cancellationToken);
            snapshot = await storage.GetSnapshotAsync(cancellationToken);
            if (snapshot.StagingSharesMediaFilesystem
                ? snapshot.StagingAvailableBytes >= mediaRequiredBytes
                : snapshot.AvailableBytes >= requiredBytes + reserve)
            {
                if (jellyfin is not null)
                {
                    try { await jellyfin.SyncAsync(cancellationToken); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch { /* Local eviction remains authoritative if the Jellyfin refresh fails. */ }
                }
                return;
            }
        }
        throw new IOException("Automatic eviction did not restore the required free-space reserve.");
    }

    private sealed record QueuedDownload(SavedMovie Movie, CancellationTokenSource Cancellation, bool AutomaticallyManaged);

    private void SetJob(SavedMovie movie, DownloadStatus status, long received, long? total, string? error)
    {
        _jobs[movie.ContentId] = new DownloadJobSnapshot(
            movie.ContentId,
            movie.Title,
            status,
            received,
            total,
            error,
            DateTimeOffset.UtcNow);
    }

    private static string SafeError(Exception exception, string stage) => exception switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } when stage == "source-search" =>
            "AIOStreams rejected the configured credentials. Check its integration settings.",
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } when stage == "source-search" =>
            "AIOStreams rate-limited the source search. Wait briefly, then retry.",
        HttpRequestException requestException when requestException.StatusCode is { } status && (int)status >= 500 && stage == "source-search" =>
            $"AIOStreams returned a temporary server error (HTTP {(int)status}).",
        HttpRequestException requestException when requestException.StatusCode is not null =>
            $"A request failed with HTTP {(int)requestException.StatusCode.Value}.",
        HttpRequestException when stage == "source-search" => "AIOStreams could not be reached. Check connectivity and retry.",
        HttpRequestException => "A source or service could not be reached.",
        InvalidOperationException when stage == "source-search" => "AIOStreams returned an invalid search response.",
        IOException or InvalidOperationException => "A local storage or source validation operation failed. Refresh and retry.",
        _ => "The download failed unexpectedly. Check application logs for a redacted diagnostic."
    };
}
