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
using NuvioDownloader.Infrastructure.Library;
using Microsoft.EntityFrameworkCore;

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
            options.RequireStorageMarkers = ParseOptionalBool(configuration["REQUIRE_MEDIA_STORAGE_MARKERS"], "REQUIRE_MEDIA_STORAGE_MARKERS") ?? false;
            options.StorageId = configuration["MEDIA_STORAGE_ID"] ?? string.Empty;
        });
        var libraryCheckMinutes = ParseLong(configuration["LIBRARY_CHECK_INTERVAL_MINUTES"], "LIBRARY_CHECK_INTERVAL_MINUTES", 1);
        if (libraryCheckMinutes is < 1 or > 1440)
        {
            throw new InvalidOperationException("LIBRARY_CHECK_INTERVAL_MINUTES must be between 1 and 1440.");
        }
        services.Configure<LibraryCheckOptions>(options => options.IntervalMinutes = (int)libraryCheckMinutes);
        var profileGeneration = configuration["NUVIO_LIBRARY_PROFILE_GENERATION"] ?? "default";
        var sourceGeneration = configuration["AIOSTREAMS_SOURCE_GENERATION"] ?? "default";
        var jellyfinGeneration = configuration["JELLYFIN_LIBRARY_GENERATION"] ?? "default";
        ValidateGeneration(profileGeneration, "NUVIO_LIBRARY_PROFILE_GENERATION");
        ValidateGeneration(sourceGeneration, "AIOSTREAMS_SOURCE_GENERATION");
        ValidateGeneration(jellyfinGeneration, "JELLYFIN_LIBRARY_GENERATION");
        var stateRoot = Path.GetFullPath(configuration["APP_STATE_DIR"] ?? "./data/state");
        services.AddSingleton(new CacheGenerationStore(stateRoot, profileGeneration, sourceGeneration, jellyfinGeneration));
        services.Configure<JellyfinOptions>(options =>
        {
            options.BaseUrl = configuration["JELLYFIN_BASE_URL"] ?? string.Empty;
            options.ApiKey = configuration["JELLYFIN_API_KEY"] ?? string.Empty;
            options.MediaRoot = configuration["MEDIA_ROOT"] ?? "./data/media/movies";
            options.JellyfinMediaRoot = configuration["JELLYFIN_MEDIA_ROOT"] ?? "/media/movies";
        });
        services.AddSingleton<NuvioDownloader.Core.Jellyfin.IJellyfinConfigurationStore, SqliteJellyfinConfigurationStore>();
        services.Configure<MaintenanceControlOptions>(options =>
        {
            options.RequestPath = configuration["APP_MAINTENANCE_REQUEST_PATH"]
                ?? Path.Combine(stateRoot, "control", "maintenance-request.json");
            options.AcknowledgmentPath = configuration["APP_MAINTENANCE_ACK_PATH"]
                ?? Path.Combine(stateRoot, "control", "maintenance-ack.json");
            options.InboxPath = configuration["APP_CONTROL_INBOX"] ?? Path.Combine(stateRoot, "control", "inbox");
            options.StatusPath = configuration["APP_UPDATE_STATUS_PATH"] ?? Path.Combine(stateRoot, "control", "status", "update-status.json");
            options.CredentialCacheAcknowledgmentPath = configuration["APP_CREDENTIAL_CACHE_ACK_PATH"]
                ?? Path.Combine(Path.GetDirectoryName(options.StatusPath)!, "credential-cache-ack.json");
        });

        services.AddHttpClient(NuvioApiClient.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(45);
        });
        services.AddHttpClient(AioStreamsSourceResolver.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromMinutes(2);
        });
        services.AddHttpClient(SafeDownloadTransport.HttpClientName, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddSingleton<SafeDownloadTransport>();
        services.AddHttpClient("jellyfin", client => client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

        services.AddSingleton<LibraryProfileSelectionGate>();
        services.AddSingleton<INuvioProfileSelectionStore, SqliteNuvioProfileSelectionStore>();
        services.AddSingleton<NuvioApiClient>();
        services.AddSingleton<INuvioLibraryClient>(provider => provider.GetRequiredService<NuvioApiClient>());
        services.AddSingleton<INuvioProfileClient>(provider => provider.GetRequiredService<NuvioApiClient>());
        services.AddSingleton<IMovieSourceResolver, AioStreamsSourceResolver>();
        services.AddSingleton<IMovieSourcePreviewService, MovieSourcePreviewService>();
        services.AddSingleton<SqliteManagedMovieRegistry>();
        services.AddSingleton<IManagedMovieStorage, ManagedMediaStorage>();
        services.AddSingleton<IMaintenanceGate>(_ => new MaintenanceGate(startClosed: true));
        services.AddSingleton<IApplicationEventLog>(provider => new SqliteApplicationEventLog(
            configuration["APP_STATE_DIR"] ?? "./data/state",
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SqliteApplicationEventLog>>()));
        services.AddSingleton<LegacyApplicationSettingsImporter>();
        services.AddSingleton<IApplicationSettingsStore, SqliteApplicationSettingsStore>();
        services.AddSingleton<IUpdateControlClient, FileUpdateControlClient>();
        services.AddSingleton<IIntegrationCredentialClient, FileIntegrationCredentialClient>();
        var databasePath = Path.Combine(stateRoot, "nuvio.db");
        var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            DefaultTimeout = 5
        }.ToString();
        services.AddDbContextFactory<LibraryDbContext>(options => options.UseSqlite(connectionString, sqlite => sqlite.CommandTimeout(10)));
        services.AddSingleton<ILibrarySnapshotStore, SqliteLibrarySnapshotStore>();
        services.AddSingleton<IAutoManageSuppressionStore, SqliteAutoManageSuppressionStore>();
        services.AddSingleton<NuvioDownloader.Core.Jellyfin.IJellyfinLibrary, JellyfinLibraryClient>();
        services.AddSingleton<ISourceSizeEstimateStore, SqliteSourceSizeEstimateStore>();
        services.AddSingleton<ILibraryCheckPreferencesStore, SqliteLibraryCheckPreferencesStore>();
        services.AddSingleton(TimeProvider.System);
        services.AddHostedService<LibraryDatabaseInitializer>();
        services.AddHostedService<ApplicationStateInitializer>();
        services.AddHostedService<CredentialCacheAcknowledgmentWorker>();
        services.AddHostedService<JellyfinSyncWorker>();
        services.AddHostedService<LibraryCheckWorker>();
        services.AddHostedService<AutoManageSavedMoviesWorker>();
        services.AddSingleton<InitialSourceEstimateScanner>();
        services.AddHostedService<InitialSourceEstimateWorker>();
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

    private static void ValidateGeneration(string value, string name)
    {
        if (value.Length is 0 or > 128 || value.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
        {
            throw new InvalidOperationException($"{name} must be a non-secret opaque identifier containing only letters, numbers, hyphens, or underscores.");
        }
    }
}
