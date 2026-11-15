using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Jellyfin;
using NuvioDownloader.Infrastructure.Configuration;

namespace NuvioDownloader.Infrastructure.Library;

public sealed class JellyfinLibraryClient(
    IHttpClientFactory clients,
    IDbContextFactory<LibraryDbContext> contexts,
    IOptions<JellyfinOptions> options,
    CacheGenerationStore generations,
    TimeProvider clock) : IJellyfinLibrary
{
    private const int PageSize = 200;
    private const int MaximumMovies = 25_000;
    private const int MaximumPageBytes = 8 * 1024 * 1024;
    private const int MaximumSnapshotBytes = 64 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly SemaphoreSlim _notificationGate = new(1, 1);
    private DateTimeOffset _lastFullScanAt = DateTimeOffset.MinValue;
    private JellyfinOptions Options => options.Value;
    private bool Configured => !string.IsNullOrWhiteSpace(Options.BaseUrl) && !string.IsNullOrWhiteSpace(Options.ApiKey) && generations.IsJellyfinTrusted;

    public async Task<IReadOnlyList<JellyfinMovie>> GetMoviesAsync(CancellationToken cancellationToken = default)
    {
        if (!Configured) return [];
        var generation = generations.Current.JellyfinGeneration;
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var rows = await db.JellyfinMovies.AsNoTracking()
            .Where(row => row.Generation == generation)
            .OrderByDescending(row => row.AddedAt).ToArrayAsync(cancellationToken);
        if (!Configured || generations.Current.JellyfinGeneration != generation) return [];
        return rows.Select(ToMovie).ToArray();
    }

    public async Task<JellyfinSyncStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        if (!Configured) return new(false, false, false, null, null, generations.IsJellyfinTrusted ? null : "credential-change-pending", 0);
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var state = await db.JellyfinSyncState.AsNoTracking().SingleOrDefaultAsync(row => row.Id == 1, cancellationToken);
        if (!Configured) return new(false, false, false, null, null, generations.IsJellyfinTrusted ? null : "credential-change-pending", 0);
        if (state is null || state.Generation != generations.Current.JellyfinGeneration)
            return new(true, false, false, null, null, null, 0);
        return new(true, state.LastSucceededAt is not null, state.LastSucceededAt is null || state.LastSucceededAt < clock.GetUtcNow().AddMinutes(-30),
            state.LastSucceededAt, state.LastAttemptAt, state.SafeError, state.MovieCount);
    }

    public async Task<JellyfinSyncResult> SyncAsync(CancellationToken cancellationToken = default)
    {
        if (!Configured) return new(false, 0, generations.IsJellyfinTrusted ? "not-configured" : "credential-change-pending", null);
        await _syncGate.WaitAsync(cancellationToken);
        try
        {
            var generation = generations.Current.JellyfinGeneration;
            if (!Configured) return new(false, 0, "credential-change-pending", null);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            var syncToken = timeout.Token;
            var started = clock.GetUtcNow();
            await UpdateAttemptAsync(generation, started, syncToken);
            try
            {
                await TestConnectionCoreAsync(syncToken);
                var movies = await FetchAllMoviesAsync(syncToken);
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
                var error = exception.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? "authentication-failed" : "server-unavailable";
                await RecordFailureAsync(generation, error, cancellationToken);
                return new(false, 0, error, null);
            }
            catch (Exception exception) when (exception is JsonException or InvalidDataException or FormatException or UriFormatException)
            {
                await RecordFailureAsync(generation, "invalid-library-response", cancellationToken);
                return new(false, 0, "invalid-library-response", null);
            }
        }
        finally { _syncGate.Release(); }
    }

    public async Task<JellyfinConnectionResult> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (!Configured) return new(false, generations.IsJellyfinTrusted ? "not-configured" : "credential-change-pending");
        try { await TestConnectionCoreAsync(cancellationToken); return new(true, null); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (HttpRequestException exception)
        {
            return new(false, exception.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? "authentication-failed" : "server-unavailable");
        }
        catch (TaskCanceledException) { return new(false, "request-timeout"); }
    }

    public async Task NotifyMovieCreatedAsync(string managedPath, CancellationToken cancellationToken = default)
    {
        if (!Configured) return;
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
                    using var response = await SendAsync(HttpMethod.Post, "/Library/Media/Updated", JsonSerializer.Serialize(new
                    {
                        Updates = new[] { new { Path = jellyfinPath, UpdateType = "Created" } }
                    }, JsonOptions), cancellationToken);
                    return;
                }
                catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
                {
                    if (_lastFullScanAt < clock.GetUtcNow().AddMinutes(-2))
                    {
                        using var response = await SendAsync(HttpMethod.Post, "/Library/Refresh", null, cancellationToken);
                        _lastFullScanAt = clock.GetUtcNow();
                    }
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

    private async Task TestConnectionCoreAsync(CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, "/System/Info", null, cancellationToken);
    }

    private async Task<List<JellyfinMovie>> FetchAllMoviesAsync(CancellationToken cancellationToken)
    {
        var result = new List<JellyfinMovie>();
        var offset = 0;
        int? expectedTotal = null;
        var snapshotBytes = 0;
        while (true)
        {
            var path = $"/Items?recursive=true&includeItemTypes=Movie&locationTypes=FileSystem&isVirtualItem=false&fields=ProviderIds,Overview,DateCreated&startIndex={offset}&limit={PageSize}&enableTotalRecordCount=true";
            using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken, readBody: true);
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

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string relativePath, string? body, CancellationToken cancellationToken, bool readBody = false)
    {
        var baseUri = new Uri(Options.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute);
        if (baseUri.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(baseUri.UserInfo)
            || !string.IsNullOrEmpty(baseUri.Query) || !string.IsNullOrEmpty(baseUri.Fragment) || baseUri.AbsolutePath != "/")
            throw new InvalidOperationException("The Jellyfin server URL is invalid.");
        var requestUri = new Uri(baseUri, relativePath.TrimStart('/'));
        if (requestUri.Host != baseUri.Host || requestUri.Port != baseUri.Port || requestUri.Scheme != baseUri.Scheme)
            throw new InvalidOperationException("The Jellyfin request path is invalid.");
        using var request = new HttpRequestMessage(method, requestUri);
        request.Headers.TryAddWithoutValidation("X-Emby-Token", Options.ApiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await clients.CreateClient("jellyfin").SendAsync(request,
            readBody ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, cancellationToken);
        if (response.StatusCode is >= HttpStatusCode.MovedPermanently and <= HttpStatusCode.PermanentRedirect)
        {
            response.Dispose();
            throw new HttpRequestException("Jellyfin redirected the request; credentials were not forwarded.");
        }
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
        if (!generations.IsJellyfinTrusted || generations.Current.JellyfinGeneration != generation) return;
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var state = await db.JellyfinSyncState.SingleOrDefaultAsync(row => row.Id == 1, cancellationToken);
        if (state is null) db.JellyfinSyncState.Add(new JellyfinSyncStateRow
            { Id = 1, Generation = generation, LastAttemptAt = clock.GetUtcNow(), SafeError = error });
        else if (state.Generation == generation) { state.LastAttemptAt = clock.GetUtcNow(); state.SafeError = error; }
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task ReplaceSnapshotAsync(IReadOnlyList<JellyfinMovie> movies, string generation, DateTimeOffset syncedAt, CancellationToken cancellationToken)
    {
        if (!generations.IsJellyfinTrusted || generations.Current.JellyfinGeneration != generation)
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
        if (!generations.IsJellyfinTrusted || generations.Current.JellyfinGeneration != generation)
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
}
