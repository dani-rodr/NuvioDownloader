using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Infrastructure.Configuration;

namespace NuvioDownloader.Infrastructure.Nuvio;

public sealed class NuvioApiClient(
    IHttpClientFactory httpClientFactory,
    IOptions<NuvioOptions> options) : INuvioLibraryClient
{
    public const string HttpClientName = "nuvio";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<IReadOnlyList<SavedMovie>> GetSavedMoviesAsync(CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        Validate(settings);

        var client = httpClientFactory.CreateClient(HttpClientName);
        client.BaseAddress = new Uri(settings.ApiBaseUrl.TrimEnd('/') + "/");
        var token = await SignInAsync(client, settings, cancellationToken);
        var profileIndex = settings.ProfileIndex ?? await GetSingleProfileIndexAsync(client, settings, token, cancellationToken);

        const int pageSize = 500;
        var offset = 0;
        var movies = new List<SavedMovie>();
        while (true)
        {
            using var request = CreateRpcRequest(
                "rest/v1/rpc/sync_pull_library",
                token,
                new LibraryRequest(profileIndex, pageSize, offset),
                settings.ApiKey);
            using var response = await client.SendAsync(request, cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken);
            var rows = await response.Content.ReadFromJsonAsync<List<LibraryRow>>(JsonOptions, cancellationToken)
                       ?? throw new InvalidOperationException("Nuvio returned an empty library response.");

            foreach (var row in rows)
            {
                if (!string.Equals(row.ContentType, "movie", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(row.Id) || string.IsNullOrWhiteSpace(row.ContentId) || row.AddedAt is null)
                {
                    throw new InvalidOperationException("A Nuvio movie record is missing its stable ID or saved timestamp.");
                }

                movies.Add(new SavedMovie(
                    row.Id,
                    row.ContentId,
                    string.IsNullOrWhiteSpace(row.Name) ? row.ContentId : row.Name,
                    row.ReleaseInfo ?? string.Empty,
                    DateTimeOffset.FromUnixTimeMilliseconds(row.AddedAt.Value),
                    row.Poster,
                    row.Description));
            }

            if (rows.Count < pageSize)
            {
                return movies;
            }

            offset = checked(offset + rows.Count);
            if (offset > 50_000)
            {
                throw new InvalidOperationException("Nuvio library pagination exceeded the safety limit.");
            }
        }
    }

    private static async Task<string> SignInAsync(HttpClient client, NuvioOptions settings, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "auth/v1/token?grant_type=password")
        {
            Content = JsonContent.Create(new { email = settings.Email, password = settings.Password })
        };
        request.Headers.Add("apikey", settings.ApiKey);
        using var response = await client.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var auth = await response.Content.ReadFromJsonAsync<AuthResponse>(JsonOptions, cancellationToken);
        return !string.IsNullOrWhiteSpace(auth?.AccessToken)
            ? auth.AccessToken
            : throw new InvalidOperationException("Nuvio authentication response did not contain an access token.");
    }

    private static async Task<int> GetSingleProfileIndexAsync(
        HttpClient client,
        NuvioOptions settings,
        string token,
        CancellationToken cancellationToken)
    {
        using var request = CreateRpcRequest("rest/v1/rpc/sync_pull_profiles", token, new { }, settings.ApiKey);
        using var response = await client.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var profiles = await response.Content.ReadFromJsonAsync<List<ProfileRow>>(JsonOptions, cancellationToken) ?? [];
        return profiles.Count == 1
            ? profiles[0].ProfileIndex
            : throw new InvalidOperationException("Set NUVIO_PROFILE_ID because this account has multiple profiles.");
    }

    private static HttpRequestMessage CreateRpcRequest(string path, string token, object body, string apiKey)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("apikey", apiKey);
        return request;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Nuvio request failed with HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        }
        await Task.CompletedTask;
    }

    private static void Validate(NuvioOptions settings)
    {
        if (!Uri.TryCreate(settings.ApiBaseUrl, UriKind.Absolute, out var apiUri) || apiUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("NUVIO_API_BASE_URL must be an absolute HTTPS URL.");
        }

        if (string.IsNullOrWhiteSpace(settings.ApiKey) || string.IsNullOrWhiteSpace(settings.Email) || string.IsNullOrWhiteSpace(settings.Password))
        {
            throw new InvalidOperationException("Configure NUVIO_API_KEY, NUVIO_EMAIL, and NUVIO_PASSWORD in .env.");
        }
    }

    private sealed record AuthResponse([property: JsonPropertyName("access_token")] string AccessToken);
    private sealed record ProfileRow([property: JsonPropertyName("profile_index")] int ProfileIndex);
    private sealed record LibraryRequest(
        [property: JsonPropertyName("p_profile_id")] int ProfileId,
        [property: JsonPropertyName("p_limit")] int Limit,
        [property: JsonPropertyName("p_offset")] int Offset);
    private sealed record LibraryRow(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("content_id")] string? ContentId,
        [property: JsonPropertyName("content_type")] string? ContentType,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("release_info")] string? ReleaseInfo,
        [property: JsonPropertyName("added_at")] long? AddedAt,
        [property: JsonPropertyName("poster")] string? Poster,
        [property: JsonPropertyName("description")] string? Description);
}
