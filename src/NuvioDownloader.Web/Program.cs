using NuvioDownloader.Web.Components;
using NuvioDownloader.Web.Configuration;
using NuvioDownloader.Application.Movies;
using NuvioDownloader.Infrastructure;

LocalDotEnv.Load();

var builder = WebApplication.CreateBuilder(args);

// HttpClient's built-in request logging can include signed AIOStreams URLs.
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddNuvioDownloaderInfrastructure(builder.Configuration);
builder.Services.AddScoped<MovieLibraryService>();

var app = builder.Build();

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
