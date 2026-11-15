using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Jellyfin;
using NuvioDownloader.Core.Logging;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Storage;
using NuvioDownloader.Infrastructure.Configuration;

namespace NuvioDownloader.Infrastructure.Library;

public sealed class JellyfinLibraryClient(
    IHttpClientFactory clients,
    IDbContextFactory<LibraryDbContext> contexts,
    IOptions<JellyfinOptions> options,
    IJellyfinConfigurationStore configurationStore,
    IApplicationEventLog eventLog,
    TimeProvider clock,
    IMaintenanceGate maintenanceGate,
    IManagedMovieStorage storage) : IJellyfinLibrary
{
    private const int PageSize = 200;
    private const int MaximumMovies = 25_000;
    private const int MaximumPageBytes = 8 * 1024 * 1024;
    private const int MaximumSnapshotBytes = 64 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly SemaphoreSlim _notificationGate = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _uncertainDeletes = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _lastFullScanAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastPostPublicationSyncAt = DateTimeOffset.MinValue;
    private JellyfinOptions Options => options.Value;

    public async Task<IReadOnlyList<JellyfinMovie>> GetMoviesAsync(CancellationToken cancellationToken = default)
    {
        var configuration = await configurationStore.GetActiveAsync(cancellationToken);
        if (configuration.Configuration is null) return [];
        var generation = configuration.Generation;
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var rows = await db.JellyfinMovies.AsNoTracking()
            .Where(row => row.Generation == generation)
            .OrderByDescending(row => row.AddedAt).ToArrayAsync(cancellationToken);
        var current = await configurationStore.GetActiveAsync(cancellationToken);
        if (current.Configuration is null || current.Generation != generation) return [];
        return rows.Select(ToMovie).ToArray();
    }

    public async Task<JellyfinSyncStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var configuration = await configurationStore.GetActiveAsync(cancellationToken);
        if (configuration.Configuration is null)
            return new(false, false, false, null, null,
                configuration.SafeError ?? (configuration.IsAwaitingLegacyAcknowledgment ? "credential-change-pending" : "not-configured"), 0);
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var state = await db.JellyfinSyncState.AsNoTracking().SingleOrDefaultAsync(row => row.Id == 1, cancellationToken);
        var current = await configurationStore.GetActiveAsync(cancellationToken);
        if (current.Configuration is null || current.Generation != configuration.Generation)
            return new(false, false, false, null, null,
                current.SafeError ?? (current.IsAwaitingLegacyAcknowledgment ? "credential-change-pending" : "not-configured"), 0);
        if (state is null || state.Generation != configuration.Generation)
            return new(true, false, false, null, null, null, 0);
        return new(true, state.LastSucceededAt is not null, state.LastSucceededAt is null || state.LastSucceededAt < clock.GetUtcNow().AddMinutes(-30),
            state.LastSucceededAt, state.LastAttemptAt, state.SafeError, state.MovieCount);
    }

    public async Task<JellyfinSyncResult> SyncAsync(CancellationToken cancellationToken = default)
    {
        var configuration = await configurationStore.GetActiveAsync(cancellationToken);
        if (configuration.Configuration is null)
            return new(false, 0, configuration.SafeError ?? (configuration.IsAwaitingLegacyAcknowledgment ? "credential-change-pending" : "not-configured"), null);
        await _syncGate.WaitAsync(cancellationToken);
        try
        {
            var generation = configuration.Generation;
            var current = await configurationStore.GetActiveAsync(cancellationToken);
            if (current.Configuration is null || current.Generation != generation)
                return new(false, 0, "configuration-changed", null);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            var syncToken = timeout.Token;
            var started = clock.GetUtcNow();
            await UpdateAttemptAsync(generation, started, syncToken);
            try
            {
                await TestConnectionCoreAsync(configuration.Configuration, syncToken);
                var movies = await FetchAllMoviesAsync(configuration.Configuration, syncToken);
                var completed = clock.GetUtcNow();
                await ReplaceSnapshotAsync(movies, generation, completed, syncToken);
                return new(true, movies.Count, null, completed);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (OperationCanceledException)
            {
                await RecordFailureAsync(generation, "request-timeout", CancellationToken.None);
                return new(false, 0, "request-timeout", null);
            }
            catch (HttpRequestException exception)
            {
                var error = SafeErrorFor(exception.StatusCode);
                await RecordFailureAsync(generation, error, cancellationToken);
                await LogFailureAsync("jellyfin.sync-failed", error, cancellationToken);
                return new(false, 0, error, null);
            }
            catch (Exception exception) when (exception is JsonException or InvalidDataException or FormatException or UriFormatException)
            {
                await RecordFailureAsync(generation, "invalid-library-response", cancellationToken);
                await LogFailureAsync("jellyfin.sync-failed", "invalid-library-response", cancellationToken);
                return new(false, 0, "invalid-library-response", null);
            }
        }
        finally { _syncGate.Release(); }
    }

    public async Task<JellyfinSyncResult> ScanAndSyncAsync(CancellationToken cancellationToken = default)
    {
        var configuration = await configurationStore.GetActiveAsync(cancellationToken);
        if (configuration.Configuration is null)
            return new(false, 0, configuration.SafeError ?? "not-configured", null);
        try
        {
            using var response = await SendAsync(configuration.Configuration, HttpMethod.Post, "/Library/Refresh", null, cancellationToken);
        }
        catch (HttpRequestException exception)
        {
            return new(false, 0, SafeErrorFor(exception.StatusCode), null);
        }
        return await SyncAsync(cancellationToken);
    }

    public async Task<JellyfinConnectionResult> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var configuration = await configurationStore.GetActiveAsync(cancellationToken);
            if (configuration.Configuration is null)
                return new(false, configuration.SafeError ?? (configuration.IsAwaitingLegacyAcknowledgment ? "credential-change-pending" : "not-configured"));
            await TestConnectionCoreAsync(configuration.Configuration, cancellationToken);
            return new(true, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (HttpRequestException exception)
        {
            var reason = SafeErrorFor(exception.StatusCode);
            await LogFailureAsync("jellyfin.connection-check-failed", reason, cancellationToken);
            return new(false, reason);
        }
        catch (TaskCanceledException)
        {
            await LogFailureAsync("jellyfin.connection-check-failed", "request-timeout", cancellationToken);
            return new(false, "request-timeout");
        }
        catch (CryptographicException)
        {
            await LogFailureAsync("jellyfin.connection-check-failed", "configuration-unreadable", cancellationToken);
            return new(false, "configuration-unreadable");
        }
    }

    public async Task NotifyMovieCreatedAsync(string managedPath, CancellationToken cancellationToken = default)
    {
        var configuration = await configurationStore.GetActiveAsync(cancellationToken);
        if (configuration.Configuration is null) return;
        var mediaRoot = Path.GetFullPath(Options.MediaRoot);
        var fullPath = Path.GetFullPath(managedPath);
        var relative = Path.GetRelativePath(mediaRoot, fullPath);
        var extension = Path.GetExtension(fullPath);
        if (relative == "." || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || Path.IsPathRooted(relative) || extension is not (".mkv" or ".mp4" or ".m4v" or ".avi" or ".mov" or ".wmv" or ".webm" or ".ts" or ".m2ts"))
            throw new InvalidOperationException("The published movie is outside the configured media root.");
        var jellyfinPath = Path.GetFullPath(Path.Combine(Options.JellyfinMediaRoot, relative));
        var jellyfinRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Options.JellyfinMediaRoot));
        if (!jellyfinPath.StartsWith(jellyfinRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("The Jellyfin media path mapping is invalid.");
        await _notificationGate.WaitAsync(cancellationToken);
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    using var response = await SendAsync(configuration.Configuration, HttpMethod.Post, "/Library/Media/Updated", JsonSerializer.Serialize(new
                    {
                        Updates = new[] { new { Path = jellyfinPath, UpdateType = "Created" } }
                    }, JsonOptions), cancellationToken);
                    await ReconcileAfterPublicationAsync(cancellationToken);
                    return;
                }
                catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
                {
                    if (_lastFullScanAt < clock.GetUtcNow().AddMinutes(-2))
                    {
                        using var response = await SendAsync(configuration.Configuration, HttpMethod.Post, "/Library/Refresh", null, cancellationToken);
                        _lastFullScanAt = clock.GetUtcNow();
                    }
                    await ReconcileAfterPublicationAsync(cancellationToken);
                    return;
                }
                catch (HttpRequestException) when (attempt == 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                }
            }
        }
        finally { _notificationGate.Release(); }
    }

    private async Task ReconcileAfterPublicationAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        if (_lastPostPublicationSyncAt > now.AddMinutes(-2)) return;
        _lastPostPublicationSyncAt = now;
        try { await SyncAsync(cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { /* The targeted notification remains best effort; periodic/manual sync can reconcile later. */ }
    }

    public async Task<JellyfinDeleteResult> DeleteMovieAsync(string contentId, string itemId, CancellationToken cancellationToken = default)
    {
        using var operation = maintenanceGate.EnterOperation("Jellyfin movie deletion");
        var deleteAttempted = false;
        if (!Guid.TryParse(itemId, out _)) return new(false, false, "target-invalid");
        try { await storage.GetSnapshotAsync(cancellationToken); }
        catch (StorageUnavailableException) { return new(false, false, "storage-unavailable"); }
        if ((await storage.GetManagedMoviesAsync(cancellationToken)).Any(file =>
                file.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase)))
            return new(false, false, "managed-file-protected");
        var configuration = await configurationStore.GetActiveAsync(cancellationToken);
        if (configuration.Configuration is null) return new(false, false, "not-configured");
        var generation = configuration.Generation;
        var deletionKey = generation + ":" + itemId;
        if (_uncertainDeletes.ContainsKey(deletionKey))
        {
            var reconciliation = await SyncAsync(cancellationToken);
            if (!reconciliation.Succeeded) return new(false, false, "delete-outcome-unknown");
            _uncertainDeletes.TryRemove(deletionKey, out _);
            if (!(await GetMoviesAsync(cancellationToken)).Any(movie =>
                    movie.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase)
                    && movie.JellyfinItemId.Equals(itemId, StringComparison.OrdinalIgnoreCase)))
                return new(true, true, null);
        }
        var cached = await GetMoviesAsync(cancellationToken);
        if (!cached.Any(movie => movie.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase)
                && movie.JellyfinItemId.Equals(itemId, StringComparison.OrdinalIgnoreCase)))
            return new(false, false, "target-changed");

        try
        {
            using (var details = await SendAsync(configuration.Configuration, HttpMethod.Get,
                $"/Items/{Uri.EscapeDataString(itemId)}?Fields=Path,LocationType,MediaType,IsVirtualItem,ProviderIds", null, cancellationToken, readBody: true))
            {
                using var document = JsonDocument.Parse(await ReadBoundedBodyAsync(details.Content, cancellationToken));
                var root = document.RootElement;
                if (!TryString(root, "Id", out var resolvedId) || !resolvedId.Equals(itemId, StringComparison.OrdinalIgnoreCase)
                    || !TryString(root, "Type", out var type) || !type.Equals("Movie", StringComparison.OrdinalIgnoreCase)
                    || !TryString(root, "LocationType", out var location) || !location.Equals("FileSystem", StringComparison.OrdinalIgnoreCase)
                    || !TryString(root, "Path", out var path)
                    || root.TryGetProperty("IsVirtualItem", out var virtualItem) && virtualItem.ValueKind == JsonValueKind.True)
                    return new(false, false, "target-unsafe");
                var resolvedContentId = root.TryGetProperty("ProviderIds", out var providerIds)
                    && providerIds.ValueKind == JsonValueKind.Object
                    && providerIds.TryGetProperty("Imdb", out var imdb) && imdb.ValueKind == JsonValueKind.String
                    ? imdb.GetString() : null;
                resolvedContentId = resolvedContentId is { Length: > 2 and <= 32 } && resolvedContentId.StartsWith("tt", StringComparison.OrdinalIgnoreCase)
                    && resolvedContentId[2..].All(char.IsAsciiDigit) ? resolvedContentId : "jellyfin:" + itemId.ToLowerInvariant();
                if (!resolvedContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase)) return new(false, false, "target-changed");
                var jellyfinRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Options.JellyfinMediaRoot));
                var jellyfinPath = Path.GetFullPath(path);
                var relative = Path.GetRelativePath(jellyfinRoot, jellyfinPath);
                if (relative is "." or ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                    || Path.IsPathRooted(relative) || !IsVideoPath(jellyfinPath))
                    return new(false, false, "target-unsafe");
                // Jellyfin and Downloader can mount the same host media directory at different container paths.
                // Validate the server path against its configured root, then check the corresponding app-visible path.
                var mediaRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Options.MediaRoot));
                var mediaPath = Path.GetFullPath(Path.Combine(mediaRoot, relative));
                var mappedRelative = Path.GetRelativePath(mediaRoot, mediaPath);
                if (mappedRelative is "." or ".." || mappedRelative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                    || Path.IsPathRooted(mappedRelative) || !File.Exists(mediaPath) || HasReparsePoint(mediaRoot, mappedRelative))
                    return new(false, false, "target-unsafe");
                var movieFolder = Path.GetDirectoryName(mediaPath);
                if (movieFolder is null || Path.GetFullPath(movieFolder).Equals(mediaRoot, StringComparison.Ordinal))
                    return new(false, false, "target-unsafe");
            }

            var current = await configurationStore.GetActiveAsync(cancellationToken);
            if (current.Configuration is null || current.Generation != generation) return new(false, false, "configuration-changed");
            deleteAttempted = true;
            using (await SendAsync(configuration.Configuration, HttpMethod.Delete, $"/Items/{Uri.EscapeDataString(itemId)}", null, cancellationToken)) { }
            current = await configurationStore.GetActiveAsync(cancellationToken);
            if (current.Configuration is null || current.Generation != generation) return new(true, false, "configuration-changed");
            var sync = await SyncAsync(cancellationToken);
            return new(true, sync.Succeeded, sync.Succeeded ? null : "deleted-sync-pending");
        }
        catch (HttpRequestException exception)
        {
            if (deleteAttempted)
            {
                var sync = await SyncAsync(cancellationToken);
                if (sync.Succeeded && !(await GetMoviesAsync(cancellationToken)).Any(movie =>
                        movie.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase)
                        && movie.JellyfinItemId.Equals(itemId, StringComparison.OrdinalIgnoreCase)))
                    return new(true, true, null);
                if (!sync.Succeeded)
                {
                    _uncertainDeletes.TryAdd(deletionKey, 0);
                    return new(false, false, "delete-outcome-unknown");
                }
                return new(false, true, "delete-not-confirmed");
            }
            return new(false, false, SafeErrorFor(exception.StatusCode));
        }
        catch (IOException)
        {
            return new(false, false, "target-unsafe");
        }
        catch (JsonException)
        {
            return new(false, false, "target-unsafe");
        }
    }

    private static bool IsVideoPath(string path) => Path.GetExtension(path).ToLowerInvariant() is ".mkv" or ".mp4" or ".m4v" or ".avi" or ".mov" or ".wmv" or ".webm" or ".ts" or ".m2ts";

    private static bool HasReparsePoint(string root, string relative)
    {
        var current = root;
        try
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
            foreach (var segment in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, segment);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
            }
            return false;
        }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    public async Task<JellyfinImageResult?> GetPrimaryImageAsync(string itemId, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(itemId, out _) || !(await GetMoviesAsync(cancellationToken)).Any(movie =>
                movie.JellyfinItemId.Equals(itemId, StringComparison.OrdinalIgnoreCase))) return null;
        var configuration = await configurationStore.GetActiveAsync(cancellationToken);
        if (configuration.Configuration is null) return null;
        using var response = await SendAsync(configuration.Configuration, HttpMethod.Get,
            $"/Items/{Uri.EscapeDataString(itemId)}/Images/Primary", null, cancellationToken, readBody: true);
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is not ("image/jpeg" or "image/png" or "image/webp") || response.Content.Headers.ContentLength is > 5_000_000)
            return null;
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[32 * 1024];
        while (true)
        {
            var count = await stream.ReadAsync(buffer, cancellationToken);
            if (count == 0) break;
            if (output.Length + count > 5_000_000) return null;
            await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
        }
        return new(output.ToArray(), mediaType);
    }

    private async Task TestConnectionCoreAsync(JellyfinServerConfiguration configuration, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(configuration, HttpMethod.Get, "/System/Info", null, cancellationToken);
    }

    private async Task<List<JellyfinMovie>> FetchAllMoviesAsync(JellyfinServerConfiguration configuration, CancellationToken cancellationToken)
    {
        var result = new List<JellyfinMovie>();
        var offset = 0;
        int? expectedTotal = null;
        var snapshotBytes = 0;
        while (true)
        {
            var path = $"/Items?recursive=true&includeItemTypes=Movie&locationTypes=FileSystem&isVirtualItem=false&fields=ProviderIds,Overview,DateCreated&startIndex={offset}&limit={PageSize}&enableTotalRecordCount=true";
            using var response = await SendAsync(configuration, HttpMethod.Get, path, null, cancellationToken, readBody: true);
            var pageBytes = await ReadBoundedBodyAsync(response.Content, cancellationToken);
            snapshotBytes += pageBytes.Length;
            if (snapshotBytes > MaximumSnapshotBytes)
                throw new InvalidDataException("Jellyfin movie snapshot exceeded the response size limit.");
            using var document = JsonDocument.Parse(pageBytes);
            if (!document.RootElement.TryGetProperty("Items", out var items) || items.ValueKind != JsonValueKind.Array
                || !document.RootElement.TryGetProperty("TotalRecordCount", out var totalElement) || !totalElement.TryGetInt32(out var total) || total < 0)
                throw new InvalidDataException("Jellyfin returned an incomplete movie page.");
            expectedTotal ??= total;
            if (total > MaximumMovies || total != expectedTotal || offset + items.GetArrayLength() > total)
                throw new InvalidDataException("Jellyfin returned inconsistent movie pagination.");
            foreach (var item in items.EnumerateArray())
            {
                if (!TryReadMovie(item, out var movie)) throw new InvalidDataException("Jellyfin returned invalid movie metadata.");
                result.Add(movie);
            }
            if (items.GetArrayLength() == 0 && offset < total)
                throw new InvalidDataException("Jellyfin returned an incomplete movie page.");
            offset += items.GetArrayLength();
            if (offset >= total) break;
        }
        if (expectedTotal != result.Count) throw new InvalidDataException("Jellyfin returned an incomplete movie snapshot.");
        if (result.Select(movie => movie.JellyfinItemId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != result.Count)
            throw new InvalidDataException("Jellyfin returned duplicate movie items.");
        return result.GroupBy(movie => movie.ContentId, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToList();
    }

    private static bool TryReadMovie(JsonElement item, out JellyfinMovie movie)
    {
        movie = default!;
        if (!TryString(item, "Id", out var itemId) || !Guid.TryParse(itemId, out _)
            || !TryString(item, "Name", out var title) || title.Length > 2048 || itemId.Length > 64
            || !item.TryGetProperty("LocationType", out var location) || location.ValueKind != JsonValueKind.String
            || !string.Equals(location.GetString(), "FileSystem", StringComparison.OrdinalIgnoreCase)
            || item.TryGetProperty("IsVirtualItem", out var virtualItem) && virtualItem.ValueKind == JsonValueKind.True)
            return false;
        string? imdb = null;
        if (item.TryGetProperty("ProviderIds", out var providerIds) && providerIds.ValueKind == JsonValueKind.Object
            && providerIds.TryGetProperty("Imdb", out var imdbElement) && imdbElement.ValueKind == JsonValueKind.String)
            imdb = imdbElement.GetString();
        var contentId = imdb is not null && imdb.Length <= 32 && imdb.StartsWith("tt", StringComparison.OrdinalIgnoreCase) && imdb.Length > 2 && imdb[2..].All(char.IsAsciiDigit)
            ? imdb : "jellyfin:" + itemId.ToLowerInvariant();
        var releaseInfo = item.TryGetProperty("ProductionYear", out var year) && year.TryGetInt32(out var yearValue)
            ? yearValue.ToString(CultureInfo.InvariantCulture) : string.Empty;
        var addedAt = item.TryGetProperty("DateCreated", out var created) && created.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(created.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedCreated)
            ? parsedCreated : DateTimeOffset.UnixEpoch;
        var poster = item.TryGetProperty("ImageTags", out var tags) && tags.ValueKind == JsonValueKind.Object
            && tags.TryGetProperty("Primary", out var tag) && tag.ValueKind == JsonValueKind.String ? tag.GetString() : null;
        var overview = TryString(item, "Overview", out var description) ? description : null;
        if (poster?.Length > 256 || overview?.Length > 8192) return false;
        movie = new JellyfinMovie(contentId, itemId, title, releaseInfo, addedAt, poster, overview, DateTimeOffset.UnixEpoch);
        return true;
    }

    private async Task<HttpResponseMessage> SendAsync(JellyfinServerConfiguration configuration, HttpMethod method, string relativePath, string? body, CancellationToken cancellationToken, bool readBody = false)
    {
        var baseUri = new Uri(configuration.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute);
        if (baseUri.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(baseUri.UserInfo)
            || !string.IsNullOrEmpty(baseUri.Query) || !string.IsNullOrEmpty(baseUri.Fragment) || baseUri.AbsolutePath != "/")
            throw new InvalidOperationException("The Jellyfin server URL is invalid.");
        var requestUri = new Uri(baseUri, relativePath.TrimStart('/'));
        if (requestUri.Host != baseUri.Host || requestUri.Port != baseUri.Port || requestUri.Scheme != baseUri.Scheme)
            throw new InvalidOperationException("The Jellyfin request path is invalid.");
        using var request = new HttpRequestMessage(method, requestUri);
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "MediaBrowser", $"Token=\"{Uri.EscapeDataString(configuration.ApiKey)}\"");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await clients.CreateClient("jellyfin").SendAsync(request,
            readBody ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var status = response.StatusCode;
            response.Dispose();
            throw new HttpRequestException("Jellyfin rejected the request.", null, status);
        }
        return response;
    }

    private static async Task<byte[]> ReadBoundedBodyAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaximumPageBytes)
            throw new InvalidDataException("Jellyfin movie page exceeded the response size limit.");
        await using var input = await content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            if (output.Length + read > MaximumPageBytes)
                throw new InvalidDataException("Jellyfin movie page exceeded the response size limit.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        return output.ToArray();
    }

    private async Task UpdateAttemptAsync(string generation, DateTimeOffset attemptedAt, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var state = await db.JellyfinSyncState.SingleOrDefaultAsync(row => row.Id == 1, cancellationToken);
        if (state is null) db.JellyfinSyncState.Add(new JellyfinSyncStateRow { Id = 1, Generation = generation, LastAttemptAt = attemptedAt });
        else if (state.Generation != generation)
        {
            state.Generation = generation; state.LastAttemptAt = attemptedAt; state.LastSucceededAt = null; state.SafeError = null; state.MovieCount = 0;
        }
        else { state.LastAttemptAt = attemptedAt; state.SafeError = null; }
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task RecordFailureAsync(string generation, string error, CancellationToken cancellationToken)
    {
        var configuration = await configurationStore.GetActiveAsync(cancellationToken);
        if (configuration.Generation != generation) return;
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var state = await db.JellyfinSyncState.SingleOrDefaultAsync(row => row.Id == 1, cancellationToken);
        if (state is null) db.JellyfinSyncState.Add(new JellyfinSyncStateRow
            { Id = 1, Generation = generation, LastAttemptAt = clock.GetUtcNow(), SafeError = error });
        else if (state.Generation == generation) { state.LastAttemptAt = clock.GetUtcNow(); state.SafeError = error; }
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task ReplaceSnapshotAsync(IReadOnlyList<JellyfinMovie> movies, string generation, DateTimeOffset syncedAt, CancellationToken cancellationToken)
    {
        var current = await configurationStore.GetActiveAsync(cancellationToken);
        if (current.Configuration is null || current.Generation != generation)
            throw new InvalidOperationException("Jellyfin credentials changed during synchronization.");
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.JellyfinMovies.ExecuteDeleteAsync(cancellationToken);
        db.JellyfinMovies.AddRange(movies.Select(movie => new JellyfinMovieRow
        {
            ContentId = movie.ContentId, Generation = generation, ItemId = movie.JellyfinItemId,
            Title = movie.Title, ReleaseInfo = movie.ReleaseInfo, AddedAt = movie.AddedAt,
            PosterTag = movie.PosterTag, Description = movie.Description, SyncedAt = syncedAt
        }));
        var state = await db.JellyfinSyncState.SingleOrDefaultAsync(row => row.Id == 1, cancellationToken);
        if (state is null) db.JellyfinSyncState.Add(new JellyfinSyncStateRow
            { Id = 1, Generation = generation, LastAttemptAt = syncedAt, LastSucceededAt = syncedAt, MovieCount = movies.Count });
        else
        {
            state.Generation = generation; state.LastSucceededAt = syncedAt;
            state.LastAttemptAt = syncedAt; state.SafeError = null; state.MovieCount = movies.Count;
        }
        await db.SaveChangesAsync(cancellationToken);
        current = await configurationStore.GetActiveAsync(cancellationToken);
        if (current.Configuration is null || current.Generation != generation)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new InvalidOperationException("Jellyfin credentials changed during synchronization.");
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private static bool TryString(JsonElement element, string name, out string value)
    {
        value = string.Empty;
        return element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value = property.GetString()!);
    }

    private static JellyfinMovie ToMovie(JellyfinMovieRow row) => new(row.ContentId, row.ItemId, row.Title,
        row.ReleaseInfo, row.AddedAt, row.PosterTag, row.Description, row.SyncedAt);

    private async Task LogFailureAsync(string code, string safeError, CancellationToken cancellationToken)
    {
        try
        {
            await eventLog.WriteAsync("Warning", code, SafeMessage(safeError), cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch { }
    }

    private static string SafeErrorFor(HttpStatusCode? statusCode)
    {
        if (statusCode is null) return "server-unavailable";
        if ((int)statusCode >= 500) return "server-error";
        return statusCode switch
        {
            HttpStatusCode.Unauthorized => "api-key-rejected",
            HttpStatusCode.Forbidden => "access-denied",
            HttpStatusCode.NotFound => "server-path-not-found",
            HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect => "redirect-blocked",
            _ => "request-rejected"
        };
    }

    private static string SafeMessage(string reason) => reason switch
    {
        "api-key-rejected" => "Jellyfin rejected the configured API key (HTTP 401). Check that the key is valid and belongs to this server.",
        "access-denied" => "Jellyfin denied access (HTTP 403). Check the API key permissions and server access policy.",
        "server-path-not-found" => "Jellyfin returned HTTP 404. Check that the configured URL points to the Jellyfin server root.",
        "redirect-blocked" => "Jellyfin redirected the API request. Configure the final Jellyfin server URL directly; credentials are not forwarded across redirects.",
        "request-rejected" => "Jellyfin rejected the API request. Check the server URL and API key permissions.",
        "server-error" => "Jellyfin returned a server error. Check Jellyfin server availability and logs.",
        "request-timeout" => "Jellyfin did not respond before the request timed out.",
        "invalid-library-response" => "Jellyfin returned an incomplete or invalid movie-library response; the previous snapshot was retained.",
        "configuration-unreadable" => "The encrypted Jellyfin configuration could not be read. Check the application protection-key storage; no configuration values were logged.",
        _ => "The Jellyfin server could not be reached. Check network connectivity and the configured server URL."
    };
}
