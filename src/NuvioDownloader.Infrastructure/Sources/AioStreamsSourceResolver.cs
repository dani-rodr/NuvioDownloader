using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Downloads;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Infrastructure.Configuration;

namespace NuvioDownloader.Infrastructure.Sources;

public sealed class AioStreamsSourceResolver(
    IHttpClientFactory httpClientFactory,
    IOptions<AioStreamsOptions> options) : IMovieSourceResolver
{
    public const string HttpClientName = "aiostreams";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<SourceSearchResult> SearchAsync(SavedMovie movie, CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        if (!Uri.TryCreate(settings.ManifestUrl, UriKind.Absolute, out var manifestUri)
            || manifestUri.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrWhiteSpace(settings.UserUuid)
            || string.IsNullOrWhiteSpace(settings.UserPassword))
        {
            throw new InvalidOperationException("Configure AIOSTREAMS_MANIFEST_URL, AIOSTREAMS_USER_UUID, and AIOSTREAMS_USER_PASSWORD in .env.");
        }

        var client = httpClientFactory.CreateClient(HttpClientName);
        var origin = manifestUri.GetLeftPart(UriPartial.Authority);
        var query = $"?type=movie&id={Uri.EscapeDataString(movie.ContentId)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{origin}/api/v1/search{query}");
        var credentials = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{settings.UserUuid}:{settings.UserPassword}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);

        using var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"AIOStreams search failed with HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        }

        var envelope = await response.Content.ReadFromJsonAsync<SearchEnvelope>(JsonOptions, cancellationToken)
                       ?? throw new InvalidOperationException("AIOStreams returned an empty search response.");
        if (!envelope.Success)
        {
            var code = envelope.Error?.Code ?? "unreported";
            throw new InvalidOperationException($"AIOStreams search was unsuccessful ({code}).");
        }

        var data = envelope.Data ?? throw new InvalidOperationException("AIOStreams response did not contain search data.");
        var candidates = (data.Results ?? [])
            .Where(result => result.Cached is true
                             && string.IsNullOrWhiteSpace(result.Message)
                             && !string.IsNullOrWhiteSpace(result.Addon)
                             && !IsLocalLibrarySource(result.Addon)
                             && Uri.TryCreate(result.Url, UriKind.Absolute, out var uri)
                             && uri.Scheme == Uri.UriSchemeHttps)
            .Select(result => new DownloadCandidate(
                new Uri(result.Url!, UriKind.Absolute),
                result.FileName,
                result.Addon,
                result.Size,
                Cached: true,
                IsLibraryResult: result.Library,
                RequestHeaders: result.RequestHeaders ?? new Dictionary<string, string>()))
            .ToArray();

        return new SourceSearchResult(candidates, data.Errors?.Count ?? 0);
    }

    private static bool IsLocalLibrarySource(string? sourceName) =>
        !string.IsNullOrWhiteSpace(sourceName)
        && (sourceName.Contains("jellyfin", StringComparison.OrdinalIgnoreCase)
            || sourceName.Contains("local library", StringComparison.OrdinalIgnoreCase)
            || string.Equals(sourceName, "nuvio", StringComparison.OrdinalIgnoreCase));

    private sealed record SearchEnvelope(
        [property: JsonPropertyName("success")] bool Success,
        [property: JsonPropertyName("error")] ApiError? Error,
        [property: JsonPropertyName("data")] SearchData? Data);

    private sealed record ApiError([property: JsonPropertyName("code")] string? Code);
    private sealed record SearchData(
        [property: JsonPropertyName("results")] List<SearchResult>? Results,
        [property: JsonPropertyName("errors")] List<JsonElement>? Errors);
    private sealed record SearchResult(
        [property: JsonPropertyName("url")] string? Url,
        [property: JsonPropertyName("filename")] string? FileName,
        [property: JsonPropertyName("addon")] string? Addon,
        [property: JsonPropertyName("size")] long? Size,
        [property: JsonPropertyName("cached")] bool? Cached,
        [property: JsonPropertyName("library")] bool Library,
        [property: JsonPropertyName("message")] string? Message,
        [property: JsonPropertyName("requestHeaders")] Dictionary<string, string>? RequestHeaders);
}
