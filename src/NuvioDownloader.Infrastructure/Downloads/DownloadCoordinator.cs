using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Core.Logging;
using NuvioDownloader.Infrastructure.Configuration;

namespace NuvioDownloader.Infrastructure.Downloads;

public sealed class DownloadCoordinator(
    IMovieSourceResolver sourceResolver,
    IManagedMovieStorage storage,
    IVideoFileValidator videoFileValidator,
    IHttpClientFactory httpClientFactory,
    IOptions<MediaOptions> mediaOptions,
    IApplicationEventLog eventLog,
    IMaintenanceGate maintenanceGate) : BackgroundService, IDownloadCoordinator
{
    public const string HttpClientName = "download";
    private const long ProgressUpdateIntervalBytes = 2 * 1024 * 1024;
    private readonly Channel<QueuedDownload> _queue = Channel.CreateBounded<QueuedDownload>(new BoundedChannelOptions(20)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.Wait
    });
    private readonly ConcurrentDictionary<string, DownloadJobSnapshot> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cancellations = new(StringComparer.OrdinalIgnoreCase);

    public Task QueueAsync(SavedMovie movie, CancellationToken cancellationToken = default) =>
        EnqueueAsync(movie, cancellationToken);

    private async Task EnqueueAsync(SavedMovie movie, CancellationToken cancellationToken)
    {
        var operation = maintenanceGate.EnterOperation("download");
        CancellationTokenSource? cancellation = null;
        var enqueued = false;
        try
        {
            if (_jobs.TryGetValue(movie.ContentId, out var existing)
                && existing.Status is DownloadStatus.Queued or DownloadStatus.Searching or DownloadStatus.Downloading or DownloadStatus.Validating)
            {
                throw new InvalidOperationException("A download for this movie is already in progress.");
            }

            cancellation = new CancellationTokenSource();
            if (!_cancellations.TryAdd(movie.ContentId, cancellation))
            {
                throw new InvalidOperationException("A download for this movie is already in progress.");
            }

            SetJob(movie, DownloadStatus.Queued, 0, null, null);
            await _queue.Writer.WriteAsync(new QueuedDownload(movie, cancellation, operation), cancellationToken);
            enqueued = true;
        }
        catch
        {
            if (cancellation is not null)
            {
                _cancellations.TryRemove(new KeyValuePair<string, CancellationTokenSource>(movie.ContentId, cancellation));
            }
            cancellation?.Dispose();
            operation.Dispose();
            throw;
        }

        if (enqueued)
        {
            try
            {
                await eventLog.WriteAsync("Information", "download.queued", "Download queued.", movie.ContentId, movie.Title);
            }
            catch
            {
                // Event logging must not change queue admission or release the job's maintenance lease.
            }
        }
    }

    public async Task CancelAsync(string contentId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_cancellations.TryGetValue(contentId, out var cancellation))
        {
            try
            {
                cancellation.Cancel();
                if (_jobs.TryGetValue(contentId, out var cancelledJob))
                {
                    await eventLog.WriteAsync("Information", "download.cancel_requested", "Download cancellation requested.", contentId, cancelledJob.Title, cancellationToken: cancellationToken);
                }
                if (_jobs.TryGetValue(contentId, out var job) && job.Status == DownloadStatus.Queued)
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

    public IReadOnlyList<DownloadJobSnapshot> GetJobs() =>
        _jobs.Values.OrderByDescending(job => job.UpdatedAt).ToArray();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var queued in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                await ProcessAsync(queued, stoppingToken);
            }
        }
        finally
        {
            while (_queue.Reader.TryRead(out var queued))
            {
                SetJob(queued.Movie, DownloadStatus.Cancelled, 0, null, "Download cancelled because the application is stopping.");
                _cancellations.TryRemove(queued.Movie.ContentId, out _);
                queued.Cancellation.Dispose();
                queued.Operation.Dispose();
            }
        }
    }

    private async Task ProcessAsync(QueuedDownload queued, CancellationToken stoppingToken)
    {
        var movie = queued.Movie;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, queued.Cancellation.Token);
        var token = cancellation.Token;
        string? stagingPath = null;

        try
        {
            token.ThrowIfCancellationRequested();
            SetJob(movie, DownloadStatus.Searching, 0, null, null);
            await eventLog.WriteAsync("Information", "source.search_started", "Searching for eligible cached sources.", movie.ContentId, movie.Title);
            var search = await sourceResolver.SearchAsync(movie, token);
            await eventLog.WriteAsync("Information", "source.search_completed", search.Candidates.Count == 0
                ? "Source search returned no eligible candidates."
                : "Source search found an eligible candidate.", movie.ContentId, movie.Title);
            if (search.Candidates.Count == 0)
            {
                if (search.SourceErrorCount > 0)
                {
                    SetJob(movie, DownloadStatus.Failed, 0, null, "Some sources failed during search. Refresh and retry.");
                }
                else
                {
                    SetJob(movie, DownloadStatus.NoSources, 0, null, "AIOStreams returned no cached download sources.");
                }
                return;
            }

            var candidate = search.Candidates[0];
            if (candidate.SizeBytes.HasValue
                && (candidate.SizeBytes.Value <= 0 || candidate.SizeBytes.Value > mediaOptions.Value.MaximumDownloadBytes))
            {
                SetJob(movie, DownloadStatus.Failed, 0, candidate.SizeBytes, "The source has invalid or unsupported size metadata.");
                return;
            }

            var snapshot = await storage.GetSnapshotAsync(token);
            var estimatedBytes = candidate.SizeBytes ?? 0;
            if (estimatedBytes > 0 && snapshot.StagingAvailableBytes - estimatedBytes < mediaOptions.Value.MinimumFreeSpaceBytes)
            {
                SetJob(movie, DownloadStatus.Failed, 0, estimatedBytes, "Insufficient staging space while preserving the configured reserve.");
                return;
            }

            stagingPath = storage.CreateStagingPath(movie.ContentId);
            await DownloadCandidateAsync(movie, candidate, stagingPath, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            SetJob(movie, DownloadStatus.Cancelled, 0, null, "Download cancelled.");
            await eventLog.WriteAsync("Information", "download.cancelled", "Download cancelled.", movie.ContentId, movie.Title);
        }
        catch (Exception exception)
        {
            SetJob(movie, DownloadStatus.Failed, 0, null, SafeError(exception));
            await eventLog.WriteAsync("Error", "download.failed", SafeError(exception), movie.ContentId, movie.Title);
        }
        finally
        {
            if (stagingPath is not null && File.Exists(stagingPath))
            {
                try
                {
                    File.Delete(stagingPath);
                }
                catch (Exception cleanupException) when (cleanupException is IOException or UnauthorizedAccessException)
                {
                    await eventLog.WriteAsync("Warning", "download.staging_cleanup_failed", "Temporary download cleanup failed.", movie.ContentId, movie.Title);
                }
            }
            _cancellations.TryRemove(movie.ContentId, out _);
            queued.Cancellation.Dispose();
            queued.Operation.Dispose();
        }
    }

    private async Task DownloadCandidateAsync(
        SavedMovie movie,
        DownloadCandidate candidate,
        string stagingPath,
        CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await SendFollowingSafeRedirectsAsync(client, candidate, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"The selected source returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        }

        var totalBytes = response.Content.Headers.ContentLength ?? candidate.SizeBytes;
        var snapshot = await storage.GetSnapshotAsync(cancellationToken);
        if (totalBytes is <= 0 || totalBytes > mediaOptions.Value.MaximumDownloadBytes)
        {
            throw new IOException("The response has invalid or unsupported size information.");
        }
        if (candidate.SizeBytes is > 0 && response.Content.Headers.ContentLength is > 0
            && candidate.SizeBytes != response.Content.Headers.ContentLength)
        {
            throw new IOException("The source size did not match its advertised metadata.");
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
                if (received > mediaOptions.Value.MaximumDownloadBytes || received > totalBytes)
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
                    nextProgress = received + ProgressUpdateIntervalBytes;
                }
            }

            await target.FlushAsync(cancellationToken);
        }
        if (received == 0 || (totalBytes is > 0 && received != totalBytes))
        {
            throw new IOException("The source ended before the advertised media size was received.");
        }

        SetJob(movie, DownloadStatus.Validating, received, totalBytes, null);
        await videoFileValidator.ValidateAsync(stagingPath, cancellationToken);
        await storage.PublishAsync(movie, candidate, stagingPath, received, cancellationToken);
        SetJob(movie, DownloadStatus.Completed, received, totalBytes ?? received, null);
        await eventLog.WriteAsync("Information", "download.published", "Download validated and published to managed storage.", movie.ContentId, movie.Title);
    }

    private static async Task<HttpResponseMessage> SendFollowingSafeRedirectsAsync(
        HttpClient client,
        DownloadCandidate candidate,
        CancellationToken cancellationToken)
    {
        var currentUri = candidate.Url;
        var originalUri = candidate.Url;
        for (var redirectCount = 0; redirectCount <= 5; redirectCount++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
            request.Headers.UserAgent.ParseAdd("NuvioDownloader/0.1");

            if (SameOrigin(originalUri, currentUri))
            {
                foreach (var (name, value) in candidate.RequestHeaders)
                {
                    if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("Referer", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("Origin", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("Accept", StringComparison.OrdinalIgnoreCase))
                    {
                        request.Headers.TryAddWithoutValidation(name, value);
                    }
                }
            }

            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!IsRedirect(response.StatusCode))
            {
                return response;
            }

            var location = response.Headers.Location;
            response.Dispose();
            if (location is null || redirectCount == 5)
            {
                throw new HttpRequestException("The source returned an invalid or excessive redirect response.");
            }

            currentUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
            if (currentUri.Scheme != Uri.UriSchemeHttps)
            {
                throw new HttpRequestException("The source redirected to a non-HTTPS address; the download was stopped.");
            }
        }

        throw new HttpRequestException("The source returned too many redirects.");
    }

    private static bool SameOrigin(Uri left, Uri right) =>
        left.Scheme.Equals(right.Scheme, StringComparison.OrdinalIgnoreCase)
        && left.Host.Equals(right.Host, StringComparison.OrdinalIgnoreCase)
        && left.Port == right.Port;

    private static bool IsRedirect(System.Net.HttpStatusCode statusCode) =>
        statusCode is System.Net.HttpStatusCode.MovedPermanently
            or System.Net.HttpStatusCode.Redirect
            or System.Net.HttpStatusCode.RedirectMethod
            or System.Net.HttpStatusCode.TemporaryRedirect
            or System.Net.HttpStatusCode.PermanentRedirect;

    private sealed record QueuedDownload(SavedMovie Movie, CancellationTokenSource Cancellation, IDisposable Operation);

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

    private static string SafeError(Exception exception) => exception switch
    {
        HttpRequestException requestException when requestException.StatusCode is not null =>
            $"A request failed with HTTP {(int)requestException.StatusCode.Value}.",
        HttpRequestException => "A source or service could not be reached.",
        IOException => exception.Message,
        InvalidOperationException => exception.Message,
        _ => "The download failed unexpectedly. Check application logs for a redacted diagnostic."
    };
}
