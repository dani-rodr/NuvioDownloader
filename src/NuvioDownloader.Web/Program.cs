using NuvioDownloader.Web.Components;
using NuvioDownloader.Web.Configuration;
using NuvioDownloader.Application.Movies;
using NuvioDownloader.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading.RateLimiting;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Web.Api;

LocalDotEnv.Load();

var builder = WebApplication.CreateBuilder(args);

// HttpClient's built-in request logging can include signed AIOStreams URLs.
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddControllers(options => options.Filters.Add<ApiSafetyFilter>());
builder.Services.AddScoped<ApiSafetyFilter>();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider, CookieRevalidatingAuthenticationStateProvider>();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
     .AddCookie(options =>
     {
        options.Cookie.Name = "NuvioDownloader.Admin.v2";
        options.Cookie.Path = "/";
        options.Cookie.HttpOnly = true;
        options.Cookie.IsEssential = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = false;
        options.LoginPath = "/admin/login";
        options.AccessDeniedPath = "/admin/login";
        options.Events.OnRedirectToLogin = context =>
        {
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            }
            context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            }
            context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        };
    });
var administratorPolicy = new AuthorizationPolicyBuilder()
    .RequireAuthenticatedUser()
    .RequireRole("Administrator")
    .Build();
builder.Services.AddAuthorization(options =>
{
    options.DefaultPolicy = administratorPolicy;
    options.FallbackPolicy = administratorPolicy;
});
builder.Services.AddAntiforgery();
var trustedProxyAddresses = ParseTrustedProxyAddresses(builder.Configuration["TRUSTED_PROXY_IPS"]);
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;
    options.KnownProxies.Clear();
    options.KnownIPNetworks.Clear();
    foreach (var address in trustedProxyAddresses)
    {
        options.KnownProxies.Add(address);
    }
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddFixedWindowLimiter("admin-login", limiter =>
    {
        limiter.PermitLimit = 5;
        limiter.Window = TimeSpan.FromMinutes(1);
        limiter.QueueLimit = 0;
        limiter.AutoReplenishment = true;
    });
});
builder.Services.AddNuvioDownloaderInfrastructure(builder.Configuration);
builder.Services.AddScoped<MovieLibraryService>();

var stateRoot = Path.GetFullPath(builder.Configuration["APP_STATE_DIR"] ?? "./data/state");
var dataProtectionKeys = Path.Combine(stateRoot, "keys");
Directory.CreateDirectory(dataProtectionKeys);
builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeys));

var app = builder.Build();

app.UseForwardedHeaders();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapGet("/health/live", () => Results.Ok(new { status = "Healthy" })).AllowAnonymous();
app.MapGet("/health/ready", async (IManagedMovieStorage storage, ILibrarySnapshotStore library, CancellationToken cancellationToken) =>
{
    try
    {
        await storage.GetSnapshotAsync(cancellationToken);
        await library.GetStatusAsync(cancellationToken);
        return Results.Ok(new { status = "Ready" });
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
        throw;
    }
    catch
    {
        return Results.Json(new { status = "DependencyUnavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}).AllowAnonymous();

app.MapGet("/admin/login", (HttpContext context, IAntiforgery antiforgery) =>
{
    context.Response.Headers.CacheControl = "no-store";
    if (!context.Request.IsHttps)
    {
        return Results.StatusCode(StatusCodes.Status426UpgradeRequired);
    }

    var returnUrl = AdminLoginSecurity.GetSafeReturnUrl(context.Request.Query["ReturnUrl"].ToString());
    var tokens = antiforgery.GetAndStoreTokens(context);
    var encodedToken = HtmlEncoder.Default.Encode(tokens.RequestToken ?? string.Empty);
    var encodedReturnUrl = HtmlEncoder.Default.Encode(returnUrl);
    const string error = "<p class=\"error\" role=\"alert\">Sign-in failed. Check the configured credentials and try again.</p>";
    var errorMessage = context.Request.Query.ContainsKey("invalid") ? error : string.Empty;
    var html = $$"""
        <!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <meta name="color-scheme" content="dark"><title>Sign in · Nuvio Downloader</title>
        <style>
        *{box-sizing:border-box}body{margin:0;min-height:100vh;background:#0b0d10;color:#f2f4f7;font:16px 'Segoe UI',Arial,sans-serif;display:grid;place-items:center;padding:1rem}
        main{background:#12161b;border:1px solid #292f37;border-radius:16px;max-width:420px;padding:2rem;width:100%;box-shadow:0 24px 80px #0006}
        .eyebrow{color:#9aa4b2;font-size:.72rem;font-weight:700;letter-spacing:.14em}h1{font-size:1.75rem;letter-spacing:-.04em;margin:.4rem 0 1.5rem}
        label{color:#cbd1d9;display:block;font-size:.88rem;margin:1rem 0 .35rem}input{background:#0e1216;border:1px solid #39414b;border-radius:8px;color:#f2f4f7;font:inherit;padding:.75rem;width:100%}
        input:focus{border-color:#6ea4f5;outline:2px solid #6ea4f555}button{background:#4d81ca;border:0;border-radius:8px;color:white;cursor:pointer;font:inherit;font-weight:650;margin-top:1.25rem;padding:.75rem;width:100%}
        .error{background:#3a2325;border:1px solid #60383a;border-radius:8px;color:#ffbaba;padding:.75rem}.muted{color:#9aa4b2;font-size:.82rem;margin-bottom:0}
        </style><body><main><p class="eyebrow">NUVIO DOWNLOADER</p><h1>Administrator sign-in</h1>{{errorMessage}}
        <form method="post" action="/admin/login">
        <input type="hidden" name="__RequestVerificationToken" value="{{encodedToken}}">
        <input type="hidden" name="returnUrl" value="{{encodedReturnUrl}}">
        <label for="username">Username</label><input id="username" name="username" autocomplete="username" required>
        <label for="password">Password</label><input id="password" type="password" name="password" autocomplete="current-password" required>
        <button type="submit">Sign in</button></form><p class="muted">Administrator access only. Credentials are accepted over trusted HTTPS.</p></main></body></html>
        """;
    return Results.Content(html, "text/html; charset=utf-8");
}).AllowAnonymous();

app.MapPost("/admin/login", async (
    HttpContext context,
    IConfiguration configuration,
    IAntiforgery antiforgery,
    CancellationToken cancellationToken) =>
{
    context.Response.Headers.CacheControl = "no-store";
    if (!context.Request.IsHttps)
    {
        return Results.StatusCode(StatusCodes.Status426UpgradeRequired);
    }
    if (!context.Request.HasFormContentType || context.Request.ContentLength is > 8192)
    {
        return Results.BadRequest();
    }

    try
    {
        await antiforgery.ValidateRequestAsync(context);
    }
    catch (AntiforgeryValidationException)
    {
        return Results.BadRequest();
    }

    var form = await context.Request.ReadFormAsync(cancellationToken);
    var expectedUsername = configuration["ADMIN_USERNAME"] ?? string.Empty;
    var expectedPassword = configuration["ADMIN_PASSWORD"] ?? string.Empty;
    if (string.IsNullOrWhiteSpace(expectedUsername)
        || string.IsNullOrEmpty(expectedPassword)
        || !FixedTimeEquals(form["username"].ToString(), expectedUsername)
        || !FixedTimeEquals(form["password"].ToString(), expectedPassword))
    {
        return Results.Redirect("/admin/login?invalid=1");
    }

    var sessionExpiresAt = DateTimeOffset.UtcNow.AddHours(8);
    var identity = new ClaimsIdentity([
        new Claim(ClaimTypes.Name, "Administrator"),
        new Claim(ClaimTypes.Role, "Administrator"),
        new Claim(CookieRevalidatingAuthenticationStateProvider.SessionExpiryClaim,
            sessionExpiresAt.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture))
    ], CookieAuthenticationDefaults.AuthenticationScheme);
    await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity), new AuthenticationProperties
    {
        IsPersistent = false,
        AllowRefresh = false
    });
    var returnUrl = AdminLoginSecurity.GetSafeReturnUrl(form["returnUrl"].ToString());
    return Results.Redirect(returnUrl);
}).AllowAnonymous()
    .RequireRateLimiting("admin-login")
    .WithMetadata(new RequestSizeLimitAttribute(8192));

app.MapGet("/admin/logout", (HttpContext context, IAntiforgery antiforgery) =>
{
    context.Response.Headers.CacheControl = "no-store";
    if (!context.Request.IsHttps)
    {
        return Results.StatusCode(StatusCodes.Status426UpgradeRequired);
    }
    var tokens = antiforgery.GetAndStoreTokens(context);
    var encodedToken = HtmlEncoder.Default.Encode(tokens.RequestToken ?? string.Empty);
    var html = $$"""
        <!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <meta name="color-scheme" content="dark"><title>Sign out · Nuvio Downloader</title><style>
        *{box-sizing:border-box}body{margin:0;min-height:100vh;background:#0b0d10;color:#f2f4f7;font:16px 'Segoe UI',Arial,sans-serif;display:grid;place-items:center;padding:1rem}
        main{background:#12161b;border:1px solid #292f37;border-radius:16px;max-width:420px;padding:2rem;width:100%}button{background:#4d81ca;border:0;border-radius:8px;color:white;font:inherit;padding:.7rem 1rem}
        </style><body><main><h1>Sign out</h1><p>End this administrator session?</p>
        <form method="post" action="/admin/logout">
        <input type="hidden" name="__RequestVerificationToken" value="{{encodedToken}}">
        <button type="submit">Confirm sign out</button></form></main></body></html>
        """;
    return Results.Content(html, "text/html; charset=utf-8");
}).RequireAuthorization();

app.MapPost("/admin/logout", async (HttpContext context, IAntiforgery antiforgery) =>
{
    context.Response.Headers.CacheControl = "no-store";
    if (!context.Request.IsHttps)
    {
        return Results.StatusCode(StatusCodes.Status426UpgradeRequired);
    }
    if (!context.Request.HasFormContentType || context.Request.ContentLength is > 8192)
    {
        return Results.BadRequest();
    }

    try
    {
        await antiforgery.ValidateRequestAsync(context);
    }
    catch (AntiforgeryValidationException)
    {
        return Results.BadRequest();
    }

    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Redirect("/admin/login");
}).RequireAuthorization()
    .WithMetadata(new RequestSizeLimitAttribute(8192));

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();

app.MapStaticAssets().AllowAnonymous();
app.MapGet("/", () => Results.Redirect("/movies")).RequireAuthorization();
app.MapControllers();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .RequireAuthorization();

app.Run();

static bool FixedTimeEquals(string candidate, string configured)
{
    var candidateHash = SHA256.HashData(Encoding.UTF8.GetBytes(candidate));
    var configuredHash = SHA256.HashData(Encoding.UTF8.GetBytes(configured));
    return CryptographicOperations.FixedTimeEquals(candidateHash, configuredHash);
}

static IReadOnlyList<System.Net.IPAddress> ParseTrustedProxyAddresses(string? configuration)
{
    if (string.IsNullOrWhiteSpace(configuration))
    {
        return [];
    }

    var addresses = new List<System.Net.IPAddress>();
    foreach (var item in configuration.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
    {
        if (!System.Net.IPAddress.TryParse(item, out var address))
        {
            throw new InvalidOperationException("TRUSTED_PROXY_IPS must contain comma-separated IP addresses.");
        }

        addresses.Add(address);
    }

    return addresses.Distinct().ToArray();
}
