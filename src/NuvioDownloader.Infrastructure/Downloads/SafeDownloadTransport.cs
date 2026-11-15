using System.Net;
using System.Net.Http.Headers;
using NuvioDownloader.Core.Downloads;

namespace NuvioDownloader.Infrastructure.Downloads;

public sealed class SafeDownloadTransport(IHttpClientFactory clients)
{
    public const string HttpClientName = "download";

    public Task<HttpResponseMessage> SendAsync(DownloadCandidate candidate, CancellationToken cancellationToken) =>
        SendFollowingSafeRedirectsAsync(clients.CreateClient(HttpClientName), candidate, cancellationToken);

    private static async Task<HttpResponseMessage> SendFollowingSafeRedirectsAsync(HttpClient client, DownloadCandidate candidate, CancellationToken cancellationToken)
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
                    if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("Referer", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("Origin", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("Accept", StringComparison.OrdinalIgnoreCase))
                        request.Headers.TryAddWithoutValidation(name, value);
            }

            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!IsRedirect(response.StatusCode)) return response;
            var location = response.Headers.Location;
            response.Dispose();
            if (location is null || redirectCount == 5)
                throw new HttpRequestException("The source returned an invalid or excessive redirect response.");
            currentUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
            if (currentUri.Scheme != Uri.UriSchemeHttps)
                throw new HttpRequestException("The source redirected to a non-HTTPS address; the download was stopped.");
        }
        throw new HttpRequestException("The source returned too many redirects.");
    }

    private static bool SameOrigin(Uri left, Uri right) => left.Scheme.Equals(right.Scheme, StringComparison.OrdinalIgnoreCase)
        && left.Host.Equals(right.Host, StringComparison.OrdinalIgnoreCase) && left.Port == right.Port;

    private static bool IsRedirect(HttpStatusCode statusCode) => statusCode is HttpStatusCode.MovedPermanently
        or HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;
}
