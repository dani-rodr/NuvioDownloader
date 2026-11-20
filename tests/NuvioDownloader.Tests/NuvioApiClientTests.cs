using System.Net;
using System.Net.Http.Json;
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

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class QueueHandler(params string[] responses) : HttpMessageHandler
    {
        private int _index;
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var index = Interlocked.Increment(ref _index) - 1;
            var body = responses[index];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }
}
