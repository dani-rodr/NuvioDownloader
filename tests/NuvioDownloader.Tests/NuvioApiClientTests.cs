using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using NuvioDownloader.Infrastructure.Configuration;
using NuvioDownloader.Infrastructure.Nuvio;

namespace NuvioDownloader.Tests;

public sealed class NuvioApiClientTests
{
    [Fact]
    public async Task GetProfilesAsync_ReturnsOnlySafeProfileNamesAndIndices()
    {
        var handler = new QueueHandler(
            """{"access_token":"synthetic-session"}""",
            """[{"profile_index":2,"name":"Family"},{"profile_index":5,"name":""}]""");
        var client = new NuvioApiClient(new SingleClientFactory(new HttpClient(handler)), Options.Create(new NuvioOptions
        {
            ApiBaseUrl = "https://api.example.test",
            ApiKey = "synthetic-api-key",
            Email = "person@example.test",
            Password = "synthetic-password"
        }));

        var profiles = await client.GetProfilesAsync();

        Assert.Collection(profiles,
            profile => Assert.Equal(new NuvioDownloader.Core.Abstractions.NuvioProfile(2, "Family"), profile),
            profile => Assert.Equal(new NuvioDownloader.Core.Abstractions.NuvioProfile(5, "Profile 5"), profile));
        Assert.Equal(2, handler.Requests.Count);
        Assert.EndsWith("auth/v1/token?grant_type=password", handler.Requests[0].RequestUri!.ToString(), StringComparison.Ordinal);
        Assert.EndsWith("rest/v1/rpc/sync_pull_profiles", handler.Requests[1].RequestUri!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetProfilesAsync_DoesNotTreatInvalidProfileListAsEmpty()
    {
        var handler = new QueueHandler("""{"access_token":"synthetic-session"}""", "null");
        var client = new NuvioApiClient(new SingleClientFactory(new HttpClient(handler)), Options.Create(new NuvioOptions
        {
            ApiBaseUrl = "https://api.example.test",
            ApiKey = "synthetic-api-key",
            Email = "person@example.test",
            Password = "synthetic-password"
        }));

        var exception = await Assert.ThrowsAsync<NuvioApiClient.NuvioLibraryException>(() => client.GetProfilesAsync());

        Assert.Equal("profile-list-invalid", exception.SafeCode);
    }

    [Fact]
    public async Task GetSavedMoviesAsync_UsesDatabaseSelectedProfileInsteadOfEnvironmentDefault()
    {
        var handler = new QueueHandler(
            """{"access_token":"synthetic-session"}""",
            "[]");
        var client = new NuvioApiClient(new SingleClientFactory(new HttpClient(handler)), Options.Create(new NuvioOptions
        {
            ApiBaseUrl = "https://api.example.test",
            ApiKey = "synthetic-api-key",
            Email = "person@example.test",
            Password = "synthetic-password",
            ProfileIndex = 1
        }), new FixedProfileSelection(4));

        var movies = await client.GetSavedMoviesAsync();

        Assert.Empty(movies);
        Assert.EndsWith("sync_pull_library", handler.Requests[1].RequestUri!.ToString(), StringComparison.Ordinal);
        using var body = JsonDocument.Parse(handler.RequestBodies[1]);
        Assert.Equal(4, body.RootElement.GetProperty("p_profile_id").GetInt32());
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class FixedProfileSelection(int? profileIndex) : NuvioDownloader.Core.Abstractions.INuvioProfileSelectionStore
    {
        public Task<int?> GetSelectedProfileIndexAsync(CancellationToken cancellationToken = default) => Task.FromResult(profileIndex);
        public Task SetSelectedProfileIndexAsync(int profileIndex, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class QueueHandler(params string[] responses) : HttpMessageHandler
    {
        private int _index;
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            RequestBodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
            var index = Interlocked.Increment(ref _index) - 1;
            var body = responses[index];
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            };
        }
    }
}
