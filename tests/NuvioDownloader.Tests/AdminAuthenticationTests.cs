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
    public void IsSessionValid_RequiresAuthenticatedAdministratorRole()
    {
        var administrator = Principal("Administrator");
        var otherRole = Principal("User");
        var unauthenticated = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Role, "Administrator")]));

        Assert.True(CookieRevalidatingAuthenticationStateProvider.IsSessionValid(administrator));
        Assert.False(CookieRevalidatingAuthenticationStateProvider.IsSessionValid(otherRole));
        Assert.False(CookieRevalidatingAuthenticationStateProvider.IsSessionValid(unauthenticated));

    }

    private static ClaimsPrincipal Principal(string role) =>
        new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, "test-admin"),
            new Claim(ClaimTypes.Role, role)
        ], "test"));
}
