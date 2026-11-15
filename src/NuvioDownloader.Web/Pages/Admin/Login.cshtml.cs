using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Collections.Concurrent;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.RateLimiting;
using NuvioDownloader.Web.Configuration;

namespace NuvioDownloader.Web.Pages.Admin;

[AllowAnonymous]
[IgnoreAntiforgeryToken]
[RequestSizeLimit(8192)]
public sealed class LoginModel(IConfiguration configuration, IAntiforgery antiforgery) : PageModel
{
    private static readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> Attempts = new(StringComparer.Ordinal);
    [BindProperty] public string Username { get; set; } = string.Empty;
    [BindProperty] public string Password { get; set; } = string.Empty;
    [BindProperty] public string ReturnUrl { get; set; } = "/";
    [BindProperty(SupportsGet = true, Name = "invalid")] public string? InvalidQuery { get; set; }
    public bool Invalid => InvalidQuery == "1";

    public IActionResult OnGet(string? returnUrl)
    {
        Response.Headers.CacheControl = "no-store";
        if (!Request.IsHttps) return StatusCode(StatusCodes.Status426UpgradeRequired);
        ReturnUrl = AdminLoginSecurity.GetSafeReturnUrl(returnUrl);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!Request.IsHttps) return StatusCode(StatusCodes.Status426UpgradeRequired);
        if (!TryAcquireLoginAttempt(HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"))
            return StatusCode(StatusCodes.Status429TooManyRequests);
        try { await antiforgery.ValidateRequestAsync(HttpContext); }
        catch (AntiforgeryValidationException) { return BadRequest(); }
        var expectedUsername = configuration["ADMIN_USERNAME"] ?? string.Empty;
        var expectedPassword = configuration["ADMIN_PASSWORD"] ?? string.Empty;
        if (string.IsNullOrWhiteSpace(expectedUsername) || string.IsNullOrEmpty(expectedPassword)
            || !FixedTimeEquals(Username, expectedUsername) || !FixedTimeEquals(Password, expectedPassword))
        {
            return Redirect("/admin/login?invalid=1");
        }

        var expiry = DateTimeOffset.UtcNow.AddHours(8);
        var identity = new ClaimsIdentity([
            new Claim(ClaimTypes.Name, "Administrator"),
            new Claim(ClaimTypes.Role, "Administrator"),
            new Claim(CookieRevalidatingAuthenticationStateProvider.SessionExpiryClaim,
                expiry.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture))
        ], CookieAuthenticationDefaults.AuthenticationScheme);
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity), new AuthenticationProperties
        { IsPersistent = false, AllowRefresh = false });
        return LocalRedirect(AdminLoginSecurity.GetSafeReturnUrl(ReturnUrl));
    }

    private static bool FixedTimeEquals(string candidate, string configured) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(candidate)), SHA256.HashData(Encoding.UTF8.GetBytes(configured)));

    private static bool TryAcquireLoginAttempt(string address)
    {
        var attempts = Attempts.GetOrAdd(address, _ => new Queue<DateTimeOffset>());
        lock (attempts)
        {
            var cutoff = DateTimeOffset.UtcNow.AddMinutes(-1);
            while (attempts.TryPeek(out var time) && time <= cutoff) attempts.Dequeue();
            if (attempts.Count >= 5) return false;
            attempts.Enqueue(DateTimeOffset.UtcNow);
            return true;
        }
    }
}
