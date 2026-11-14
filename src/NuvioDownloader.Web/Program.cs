using NuvioDownloader.Web.Components;
using NuvioDownloader.Web.Configuration;
using NuvioDownloader.Application.Movies;
using NuvioDownloader.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using NuvioDownloader.Core.Abstractions;

LocalDotEnv.Load();

var builder = WebApplication.CreateBuilder(args);

// HttpClient's built-in request logging can include signed AIOStreams URLs.
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddNuvioDownloaderInfrastructure(builder.Configuration);
builder.Services.AddScoped<MovieLibraryService>();

var stateRoot = Path.GetFullPath(builder.Configuration["APP_STATE_DIR"] ?? "./data/state");
var dataProtectionKeys = Path.Combine(stateRoot, "keys");
Directory.CreateDirectory(dataProtectionKeys);
builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeys));

var app = builder.Build();

app.MapGet("/health/live", () => Results.Ok(new { status = "Healthy" }));
app.MapGet("/health/ready", async (IManagedMovieStorage storage, CancellationToken cancellationToken) =>
{
    try
    {
        await storage.GetSnapshotAsync(cancellationToken);
        return Results.Ok(new { status = "Ready" });
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
        throw;
    }
    catch
    {
        return Results.Json(new { status = "StorageUnavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
