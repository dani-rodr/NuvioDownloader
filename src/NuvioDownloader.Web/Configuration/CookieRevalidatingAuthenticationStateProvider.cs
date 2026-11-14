using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;

namespace NuvioDownloader.Web.Configuration;

public sealed class CookieRevalidatingAuthenticationStateProvider(ILoggerFactory loggerFactory)
    : RevalidatingServerAuthenticationStateProvider(loggerFactory)
{
    public const string SessionExpiryClaim = "nuvio:session-expires";

    protected override TimeSpan RevalidationInterval => TimeSpan.FromMinutes(1);

    protected override Task<bool> ValidateAuthenticationStateAsync(
        AuthenticationState authenticationState,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(IsSessionValid(authenticationState.User, DateTimeOffset.UtcNow));
    }

    public static bool IsSessionValid(ClaimsPrincipal principal, DateTimeOffset now)
    {
        var claimValue = principal.FindFirstValue(SessionExpiryClaim);
        return principal.Identity?.IsAuthenticated == true
            && principal.IsInRole("Administrator")
            && long.TryParse(claimValue, NumberStyles.None, CultureInfo.InvariantCulture, out var expiresAt)
            && DateTimeOffset.FromUnixTimeSeconds(expiresAt) > now;
    }
}
