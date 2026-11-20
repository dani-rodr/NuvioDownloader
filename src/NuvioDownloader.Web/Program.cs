using NuvioDownloader.Web.Components;
using NuvioDownloader.Web.Configuration;
using NuvioDownloader.Application.Movies;
using NuvioDownloader.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using System.Threading.RateLimiting;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Web.Api;

LocalDotEnv.Load();

var builder = WebApplication.CreateBuilder(args);

// HttpClient's built-in request logging can include signed AIOStreams URLs.
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);

// Add services to the container.
builder.Services.AddRazorPages();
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
        options.ExpireTimeSpan = TimeSpan.FromDays(400);
        options.SlidingExpiration = true;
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
var keyDirectoryInfo = new DirectoryInfo(dataProtectionKeys);
if (keyDirectoryInfo.LinkTarget is not null || (keyDirectoryInfo.Attributes & FileAttributes.ReparsePoint) != 0)
    throw new InvalidOperationException("The application key-storage directory is unsafe.");
if (OperatingSystem.IsLinux())
{
    File.SetUnixFileMode(dataProtectionKeys, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    foreach (var keyFile in Directory.EnumerateFiles(dataProtectionKeys))
    {
        var info = new FileInfo(keyFile);
        if (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("The application key-storage directory contains an unsafe entry.");
        File.SetUnixFileMode(keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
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
app.MapRazorPages();
app.MapGet("/", () => Results.Redirect("/movies")).RequireAuthorization();
app.MapControllers();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .RequireAuthorization();

app.Run();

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
