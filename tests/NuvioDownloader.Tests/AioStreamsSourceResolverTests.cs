using System.Net;
using System.Text;
using Microsoft.Extensions.Options;
using NuvioDownloader.Core.Movies;
using NuvioDownloader.Infrastructure.Configuration;
using NuvioDownloader.Infrastructure.Sources;

namespace NuvioDownloader.Tests;

public sealed class AioStreamsSourceResolverTests
{
    [Fact]
    public async Task SearchAsync_OnlyReturnsCachedHttpsNonLocalCandidates()
    {
        const string payload = """
            {
              "success": true,
              "data": {
                "results": [
                  { "url": "https://media.example/movie", "filename": "movie.mkv", "size": 1200, "addon": "Torrentio", "cached": true, "library": false, "requestHeaders": {} },
                  { "url": "https://media.example/uncached", "filename": "uncached.mkv", "size": 1200, "addon": "Torrentio", "cached": false, "library": false, "requestHeaders": {} },
                  { "url": "http://media.example/plain", "filename": "plain.mkv", "size": 1200, "addon": "Torrentio", "cached": true, "library": false, "requestHeaders": {} },
                  { "url": "https://media.example/local", "filename": "local.mkv", "size": 1200, "addon": "Jellyfin", "cached": true, "library": false, "requestHeaders": {} }
                ],
                "errors": []
              }
            }
            """;
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        });
        using var client = new HttpClient(handler);
        var resolver = new AioStreamsSourceResolver(
            new FakeHttpClientFactory(client),
            Options.Create(new AioStreamsOptions
            {
                ManifestUrl = "https://aio.example/stremio/user/password/manifest.json",
                UserUuid = "user",
                UserPassword = "password"
            }));

        var result = await resolver.SearchAsync(new SavedMovie("row", "tt1234567", "Test Movie", "2026", DateTimeOffset.UtcNow, null, null));

        var candidate = Assert.Single(result.Candidates);
        Assert.Equal("https://media.example/movie", candidate.Url.AbsoluteUri);
        Assert.Equal(1200, candidate.SizeBytes);
        Assert.Equal("Torrentio", candidate.SourceName);
        Assert.Equal(0, result.SourceErrorCount);
    }

    private sealed class FakeHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responseFactory(request));
    }
}
