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
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private JellyfinOptions Options => options.Value;
    private bool Configured => !string.IsNullOrWhiteSpace(Options.BaseUrl) && !string.IsNullOrWhiteSpace(Options.ApiKey) && generations.IsJellyfinTrusted;

    public async Task<IReadOnlyList<JellyfinMovie>> GetMoviesAsync(CancellationToken cancellationToken = default)
    {
        if (!Configured) return [];
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var rows = await db.JellyfinMovies.AsNoTracking()
            .Where(row => row.Generation == generations.Current.JellyfinGeneration)
            .OrderByDescending(row => row.AddedAt).ToArrayAsync(cancellationToken);
        return rows.Select(ToMovie).ToArray();
    }

    public async Task<JellyfinSyncStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        if (!Configured) return new(false, false, false, null, null, generations.IsJellyfinTrusted ? null : "credential-change-pending", 0);
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var state = await db.JellyfinSyncState.AsNoTracking().SingleOrDefaultAsync(row => row.Id == 1, cancellationToken);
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
            var started = clock.GetUtcNow();
            await UpdateAttemptAsync(started, cancellationToken);
            try
            {
                await TestConnectionCoreAsync(cancellationToken);
                var movies = await FetchAllMoviesAsync(cancellationToken);
                var completed = clock.GetUtcNow();
                await ReplaceSnapshotAsync(movies, completed, cancellationToken);
                return new(true, movies.Count, null, completed);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (HttpRequestException exception)
            {
                var error = exception.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? "authentication-failed" : "server-unavailable";
                await RecordFailureAsync(error, cancellationToken);
                return new(false, 0, error, null);
            }
            catch (Exception exception) when (exception is JsonException or InvalidDataException or FormatException or UriFormatException)
            {
                await RecordFailureAsync("invalid-library-response", cancellationToken);
                return new(false, 0, "invalid-library-response", null);
            }
            catch (TaskCanceledException)
            {
                await RecordFailureAsync("request-timeout", cancellationToken);
                return new(false, 0, "request-timeout", null);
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
        if (relative == "." || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || Path.IsPathRooted(relative) || !string.Equals(Path.GetExtension(fullPath), ".mkv", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The published movie is outside the configured media root.");
        var jellyfinPath = Path.GetFullPath(Path.Combine(Options.JellyfinMediaRoot, relative));
        var jellyfinRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Options.JellyfinMediaRoot));
        if (!jellyfinPath.StartsWith(jellyfinRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("The Jellyfin media path mapping is invalid.");
        await SendAsync(HttpMethod.Post, "/Library/Media/Updated", JsonSerializer.Serialize(new
        {
            Updates = new[] { new { Path = jellyfinPath, UpdateType = "Created" } }
        }, JsonOptions), cancellationToken);
    }

    private async Task TestConnectionCoreAsync(CancellationToken cancellationToken) =>
        await SendAsync(HttpMethod.Get, "/System/Info", null, cancellationToken);

    private async Task<List<JellyfinMovie>> FetchAllMoviesAsync(CancellationToken cancellationToken)
    {
        var result = new List<JellyfinMovie>();
        var offset = 0;
        int? expectedTotal = null;
        while (true)
        {
            var path = $"/Items?recursive=true&includeItemTypes=Movie&locationTypes=FileSystem&isVirtualItem=false&fields=ProviderIds,Overview,DateCreated,Path&startIndex={offset}&limit={PageSize}&enableTotalRecordCount=true";
            using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken, readBody: true);
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            if (!document.RootElement.TryGetProperty("Items", out var items) || items.ValueKind != JsonValueKind.Array
                || !document.RootElement.TryGetProperty("TotalRecordCount", out var totalElement) || !totalElement.TryGetInt32(out var total) || total < 0)
                throw new InvalidDataException("Jellyfin returned an incomplete movie page.");
            expectedTotal ??= total;
            if (total != expectedTotal || offset + items.GetArrayLength() > total)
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
        return result.GroupBy(movie => movie.ContentId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First()).ToList();
    }

    private static bool TryReadMovie(JsonElement item, out JellyfinMovie movie)
    {
        movie = default!;
        if (!TryString(item, "Id", out var itemId) || !Guid.TryParse(itemId, out _)
            || !TryString(item, "Name", out var title) || !item.TryGetProperty("LocationType", out var location)
            || !string.Equals(location.GetString(), "FileSystem", StringComparison.OrdinalIgnoreCase)
            || item.TryGetProperty("IsVirtualItem", out var virtualItem) && virtualItem.ValueKind == JsonValueKind.True)
            return false;
        string? imdb = null;
        if (item.TryGetProperty("ProviderIds", out var providerIds) && providerIds.ValueKind == JsonValueKind.Object
            && providerIds.TryGetProperty("Imdb", out var imdbElement) && imdbElement.ValueKind == JsonValueKind.String)
            imdb = imdbElement.GetString();
        var contentId = imdb is not null && imdb.StartsWith("tt", StringComparison.OrdinalIgnoreCase) && imdb.Length > 2 && imdb[2..].All(char.IsAsciiDigit)
            ? imdb : "jellyfin:" + itemId.ToLowerInvariant();
        var releaseInfo = item.TryGetProperty("ProductionYear", out var year) && year.TryGetInt32(out var yearValue)
            ? yearValue.ToString(CultureInfo.InvariantCulture) : string.Empty;
        var addedAt = item.TryGetProperty("DateCreated", out var created) && created.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(created.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedCreated)
            ? parsedCreated : DateTimeOffset.UnixEpoch;
        var poster = item.TryGetProperty("ImageTags", out var tags) && tags.ValueKind == JsonValueKind.Object
            && tags.TryGetProperty("Primary", out var tag) && tag.ValueKind == JsonValueKind.String ? tag.GetString() : null;
        var overview = TryString(item, "Overview", out var description) ? description : null;
        var path = TryString(item, "Path", out var itemPath) ? itemPath : null;
        movie = new JellyfinMovie(contentId, itemId, title, releaseInfo, addedAt, poster, overview, path, DateTimeOffset.UnixEpoch);
        return true;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string relativePath, string? body, CancellationToken cancellationToken, bool readBody = false)
    {
        var baseUri = new Uri(Options.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute);
        if (baseUri.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(baseUri.UserInfo))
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

    private async Task UpdateAttemptAsync(DateTimeOffset attemptedAt, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var state = await db.JellyfinSyncState.SingleOrDefaultAsync(row => row.Id == 1, cancellationToken);
        if (state is null) db.JellyfinSyncState.Add(new JellyfinSyncStateRow { Id = 1, Generation = generations.Current.JellyfinGeneration, LastAttemptAt = attemptedAt });
        else { state.Generation = generations.Current.JellyfinGeneration; state.LastAttemptAt = attemptedAt; state.SafeError = null; }
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task RecordFailureAsync(string error, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var state = await db.JellyfinSyncState.SingleOrDefaultAsync(row => row.Id == 1, cancellationToken);
        if (state is null) db.JellyfinSyncState.Add(new JellyfinSyncStateRow
            { Id = 1, Generation = generations.Current.JellyfinGeneration, LastAttemptAt = clock.GetUtcNow(), SafeError = error });
        else { state.Generation = generations.Current.JellyfinGeneration; state.LastAttemptAt = clock.GetUtcNow(); state.SafeError = error; }
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task ReplaceSnapshotAsync(IReadOnlyList<JellyfinMovie> movies, DateTimeOffset syncedAt, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var rows = await db.JellyfinMovies.ToArrayAsync(cancellationToken);
        db.JellyfinMovies.RemoveRange(rows);
        db.JellyfinMovies.AddRange(movies.Select(movie => new JellyfinMovieRow
        {
            ContentId = movie.ContentId, Generation = generations.Current.JellyfinGeneration, ItemId = movie.JellyfinItemId,
            Title = movie.Title, ReleaseInfo = movie.ReleaseInfo, AddedAt = movie.AddedAt,
            PosterTag = movie.PosterTag, Description = movie.Description, ItemPath = movie.ItemPath, SyncedAt = syncedAt
        }));
        var state = await db.JellyfinSyncState.SingleOrDefaultAsync(row => row.Id == 1, cancellationToken);
        if (state is null) db.JellyfinSyncState.Add(new JellyfinSyncStateRow
            { Id = 1, Generation = generations.Current.JellyfinGeneration, LastAttemptAt = syncedAt, LastSucceededAt = syncedAt, MovieCount = movies.Count });
        else
        {
            state.Generation = generations.Current.JellyfinGeneration; state.LastSucceededAt = syncedAt;
            state.LastAttemptAt = syncedAt; state.SafeError = null; state.MovieCount = movies.Count;
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static bool TryString(JsonElement element, string name, out string value)
    {
        value = string.Empty;
        return element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value = property.GetString()!);
    }

    private static JellyfinMovie ToMovie(JellyfinMovieRow row) => new(row.ContentId, row.ItemId, row.Title,
        row.ReleaseInfo, row.AddedAt, row.PosterTag, row.Description, row.ItemPath, row.SyncedAt);
}
