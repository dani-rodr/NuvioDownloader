using Microsoft.EntityFrameworkCore;
using NuvioDownloader.Core.Settings;
using NuvioDownloader.Infrastructure.Library;
using NuvioDownloader.Infrastructure.Storage;

namespace NuvioDownloader.Infrastructure.Configuration;

public sealed class SqliteApplicationSettingsStore(
    IDbContextFactory<LibraryDbContext> contexts,
    LegacyApplicationSettingsImporter legacyImporter,
    CacheGenerationStore? generations = null) : IApplicationSettingsStore
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<ApplicationSettingsReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            var row = await db.ApplicationSettings.SingleOrDefaultAsync(item => item.Id == 1, cancellationToken);

            if (row is null)
            {
                var projection = await legacyImporter.ReadAsync(cancellationToken);
                if (projection.IsCorrupt)
                    return new ApplicationSettingsReadResult(new ApplicationSettings(AutomaticUpdatesEnabled: false), IsCorrupt: true);

                var initial = projection.Settings with
                {
                    AutoManageSavedMovies = false,
                    AutoManageEnabledAt = null,
                    AutoManageProfileGeneration = null
                };
                row = ToRow(initial);
                db.ApplicationSettings.Add(row);
                await db.SaveChangesAsync(cancellationToken);
                legacyImporter.DeleteLegacyFile();
                return new ApplicationSettingsReadResult(initial, IsCorrupt: false);
            }

            var settings = FromRow(row);
            legacyImporter.DeleteLegacyFile();
            return new ApplicationSettingsReadResult(settings, IsCorrupt: false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(ApplicationSettings settings, CancellationToken cancellationToken = default)
    {
        Validate(settings);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            var row = await db.ApplicationSettings.SingleOrDefaultAsync(item => item.Id == 1, cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var wasAutoManaging = row?.AutoManageSavedMovies == true;
            row ??= new ApplicationSettingsRow { Id = 1 };
            row.SchemaVersion = settings.SchemaVersion;
            row.AutomaticUpdatesEnabled = settings.AutomaticUpdatesEnabled;
            row.UpdateFrequency = settings.UpdateFrequency.ToString();
            row.AutoManageSavedMovies = settings.AutoManageSavedMovies;
            if (settings.AutoManageSavedMovies)
            {
                if (!wasAutoManaging || row.AutoManageEnabledAt is null)
                {
                    row.AutoManageEnabledAt = DateTimeOffset.UtcNow;
                    row.AutoManageProfileGeneration = generations?.Current.ProfileGeneration;
                }
            }
            else
            {
                row.AutoManageEnabledAt = null;
                row.AutoManageProfileGeneration = null;
            }
            if (db.Entry(row).State == EntityState.Detached) db.ApplicationSettings.Add(row);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static ApplicationSettingsRow ToRow(ApplicationSettings settings) => new()
    {
        Id = 1,
        SchemaVersion = settings.SchemaVersion,
        AutomaticUpdatesEnabled = settings.AutomaticUpdatesEnabled,
        UpdateFrequency = settings.UpdateFrequency.ToString(),
        AutoManageSavedMovies = settings.AutoManageSavedMovies,
        AutoManageEnabledAt = settings.AutoManageEnabledAt,
        AutoManageProfileGeneration = settings.AutoManageProfileGeneration,
    };

    private static ApplicationSettings FromRow(ApplicationSettingsRow row)
    {
        if (row.SchemaVersion != 1
            || !Enum.TryParse<UpdateCheckFrequency>(row.UpdateFrequency, ignoreCase: false, out var frequency)
            || !Enum.IsDefined(frequency)
            || (row.AutoManageSavedMovies && row.AutoManageEnabledAt is null)
            || (!row.AutoManageSavedMovies && (row.AutoManageEnabledAt is not null || row.AutoManageProfileGeneration is not null))
            || (row.AutoManageEnabledAt is { Offset: var offset } && offset != TimeSpan.Zero)
            || row.AutoManageProfileGeneration is { } generation && (generation.Length is 0 or > 128
                || generation.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_')))
            throw new InvalidDataException("The SQLite application settings row is corrupt or unsupported.");
        return new ApplicationSettings(row.SchemaVersion, row.AutomaticUpdatesEnabled, frequency, row.AutoManageSavedMovies,
            row.AutoManageEnabledAt, row.AutoManageProfileGeneration);
    }

    private static void Validate(ApplicationSettings settings)
    {
        if (settings.SchemaVersion != 1 || !Enum.IsDefined(settings.UpdateFrequency))
            throw new ArgumentException("Application settings contain an unsupported value.", nameof(settings));
    }
}

public sealed class ApplicationStateInitializer(IApplicationSettingsStore settingsStore,
    SqliteManagedMovieRegistry managedMovieRegistry) : Microsoft.Extensions.Hosting.IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _ = await settingsStore.ReadAsync(cancellationToken);
        _ = await managedMovieRegistry.ReadAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
