using System.Security.Claims;
using NuvioDownloader.Web.Configuration;

namespace NuvioDownloader.Tests;

public sealed class AdminAuthenticationTests
{
    [Theory]
    [InlineData("/logs", "/logs")]
    [InlineData("/settings?tab=updates", "/settings?tab=updates")]
    [InlineData(null, "/")]
    [InlineData("", "/")]
    [InlineData("https://example.invalid/", "/")]
    [InlineData("//example.invalid/", "/")]
    [InlineData("/\\example.invalid/", "/")]
    [InlineData("/%2f%2fexample.invalid/", "/")]
    [InlineData("/%5C%5Cexample.invalid/", "/")]
    [InlineData("/path\r\nLocation: https://example.invalid", "/")]
    public void GetSafeReturnUrl_OnlyReturnsLocalPaths(string? candidate, string expected)
    {
        Assert.Equal(expected, AdminLoginSecurity.GetSafeReturnUrl(candidate));
    }

    [Fact]
    public void IsSessionValid_RequiresAdministratorRoleAndFutureExpiry()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var administrator = Principal("Administrator", now.AddMinutes(1));
        var expired = Principal("Administrator", now.AddSeconds(-1));
        var otherRole = Principal("User", now.AddMinutes(1));
        var missingExpiry = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Role, "Administrator")], "test"));

        Assert.True(CookieRevalidatingAuthenticationStateProvider.IsSessionValid(administrator, now));
        Assert.False(CookieRevalidatingAuthenticationStateProvider.IsSessionValid(expired, now));
        Assert.False(CookieRevalidatingAuthenticationStateProvider.IsSessionValid(otherRole, now));
        Assert.False(CookieRevalidatingAuthenticationStateProvider.IsSessionValid(missingExpiry, now));

    }

    private static ClaimsPrincipal Principal(string role, DateTimeOffset expiresAt) =>
        new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, "test-admin"),
            new Claim(ClaimTypes.Role, role),
            new Claim(CookieRevalidatingAuthenticationStateProvider.SessionExpiryClaim,
                expiresAt.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture))
        ], "test"));
}
