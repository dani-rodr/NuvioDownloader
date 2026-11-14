using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Logging;
using NuvioDownloader.Core.Settings;
using NuvioDownloader.Infrastructure.Configuration;
using NuvioDownloader.Infrastructure.Downloads;
using NuvioDownloader.Infrastructure.Logging;
using NuvioDownloader.Infrastructure.Maintenance;
using NuvioDownloader.Infrastructure.Nuvio;
using NuvioDownloader.Infrastructure.Storage;
using NuvioDownloader.Infrastructure.Sources;

namespace NuvioDownloader.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddNuvioDownloaderInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<NuvioOptions>(options =>
        {
            options.ApiBaseUrl = configuration["NUVIO_API_BASE_URL"] ?? "https://api.nuvio.tv";
            options.ApiKey = configuration["NUVIO_API_KEY"] ?? string.Empty;
            options.Email = configuration["NUVIO_EMAIL"] ?? string.Empty;
            options.Password = configuration["NUVIO_PASSWORD"] ?? string.Empty;
            options.ProfileIndex = ParseOptionalInt(configuration["NUVIO_PROFILE_ID"], "NUVIO_PROFILE_ID");
            if (options.ProfileIndex is <= 0)
            {
                throw new InvalidOperationException("NUVIO_PROFILE_ID must be a positive profile index.");
            }
        });
        services.Configure<AioStreamsOptions>(options =>
        {
            options.ManifestUrl = configuration["AIOSTREAMS_MANIFEST_URL"] ?? string.Empty;
            options.UserUuid = configuration["AIOSTREAMS_USER_UUID"] ?? string.Empty;
            options.UserPassword = configuration["AIOSTREAMS_USER_PASSWORD"] ?? string.Empty;
        });
        services.Configure<MediaOptions>(options =>
        {
            options.MediaRoot = configuration["MEDIA_ROOT"] ?? "./data/media/movies";
            options.StagingRoot = configuration["DOWNLOAD_STAGING_ROOT"] ?? "./data/staging";
            options.StateRoot = configuration["APP_STATE_DIR"] ?? "./data/state";
            options.MinimumFreeSpaceBytes = ParseLong(configuration["MIN_FREE_SPACE_BYTES"], "MIN_FREE_SPACE_BYTES", 2L * 1024 * 1024 * 1024);
            options.MaximumDownloadBytes = ParseLong(configuration["MAX_DOWNLOAD_BYTES"], "MAX_DOWNLOAD_BYTES", 100L * 1024 * 1024 * 1024);
            if (options.MinimumFreeSpaceBytes < 0 || options.MaximumDownloadBytes <= 0)
            {
                throw new InvalidOperationException("MIN_FREE_SPACE_BYTES must not be negative and MAX_DOWNLOAD_BYTES must be positive.");
            }
            options.FfprobePath = configuration["FFPROBE_PATH"] ?? "ffprobe";
            options.RequireStorageMarkers = ParseOptionalBool(configuration["REQUIRE_MEDIA_STORAGE_MARKERS"], "REQUIRE_MEDIA_STORAGE_MARKERS") ?? false;
            options.StorageId = configuration["MEDIA_STORAGE_ID"] ?? string.Empty;
        });
        var stateRoot = Path.GetFullPath(configuration["APP_STATE_DIR"] ?? "./data/state");
        services.Configure<MaintenanceControlOptions>(options =>
        {
            options.RequestPath = configuration["APP_MAINTENANCE_REQUEST_PATH"]
                ?? Path.Combine(stateRoot, "control", "maintenance-request.json");
            options.AcknowledgmentPath = configuration["APP_MAINTENANCE_ACK_PATH"]
                ?? Path.Combine(stateRoot, "control", "maintenance-ack.json");
            options.InboxPath = configuration["APP_CONTROL_INBOX"] ?? Path.Combine(stateRoot, "control", "inbox");
            options.StatusPath = configuration["APP_UPDATE_STATUS_PATH"] ?? Path.Combine(stateRoot, "control", "update-status.json");
        });

        services.AddHttpClient(NuvioApiClient.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(45);
        });
        services.AddHttpClient(AioStreamsSourceResolver.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromMinutes(2);
        });
        services.AddHttpClient(DownloadCoordinator.HttpClientName, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

        services.AddSingleton<INuvioLibraryClient, NuvioApiClient>();
        services.AddSingleton<IMovieSourceResolver, AioStreamsSourceResolver>();
        services.AddSingleton<IMovieSourcePreviewService, MovieSourcePreviewService>();
        services.AddSingleton<IManagedMovieStorage, ManagedMediaStorage>();
        services.AddSingleton<IVideoFileValidator, FfprobeVideoFileValidator>();
        services.AddSingleton<IMaintenanceGate>(_ => new MaintenanceGate(startClosed: true));
        services.AddSingleton<IApplicationEventLog>(provider => new JsonlApplicationEventLog(
            configuration["APP_STATE_DIR"] ?? "./data/state",
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<JsonlApplicationEventLog>>()));
        services.AddSingleton<IApplicationSettingsStore, JsonFileApplicationSettingsStore>();
        services.AddSingleton<IUpdateControlClient, FileUpdateControlClient>();
        services.AddSingleton<IIntegrationCredentialClient, FileIntegrationCredentialClient>();
        services.AddSingleton<DownloadCoordinator>();
        services.AddSingleton<IDownloadCoordinator>(provider => provider.GetRequiredService<DownloadCoordinator>());
        services.AddHostedService(provider => provider.GetRequiredService<DownloadCoordinator>());
        services.AddHostedService<MaintenanceControlService>();

        return services;
    }

    private static int? ParseOptionalInt(string? value, string name) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : int.TryParse(value, out var parsed)
                ? parsed
                : throw new InvalidOperationException($"{name} must be a whole number.");

    private static long ParseLong(string? value, string name, long defaultValue) =>
        string.IsNullOrWhiteSpace(value)
            ? defaultValue
            : long.TryParse(value, out var parsed)
                ? parsed
                : throw new InvalidOperationException($"{name} must be a whole number.");

    private static bool? ParseOptionalBool(string? value, string name) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : bool.TryParse(value, out var parsed)
                ? parsed
                : throw new InvalidOperationException($"{name} must be true or false.");
}
