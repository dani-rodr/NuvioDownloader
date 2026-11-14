using Microsoft.EntityFrameworkCore;
using NuvioDownloader.Core.Settings;
using NuvioDownloader.Infrastructure.Library;
using NuvioDownloader.Infrastructure.Storage;

namespace NuvioDownloader.Infrastructure.Configuration;

public sealed class SqliteApplicationSettingsStore(
    IDbContextFactory<LibraryDbContext> contexts,
    JsonFileApplicationSettingsStore legacyProjection) : IApplicationSettingsStore
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<ApplicationSettingsReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var projection = await legacyProjection.ReadAsync(cancellationToken);
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            var row = await db.ApplicationSettings.SingleOrDefaultAsync(item => item.Id == 1, cancellationToken);

            if (row is null)
            {
                if (projection.IsCorrupt)
                    return new ApplicationSettingsReadResult(new ApplicationSettings(AutomaticUpdatesEnabled: false), IsCorrupt: true);

                var initial = projection.Settings with { ProjectionRevision = Math.Max(1, projection.Settings.ProjectionRevision) };
                if (projection.Settings.ProjectionRevision != initial.ProjectionRevision)
                    await legacyProjection.SaveAsync(initial, cancellationToken);
                row = ToRow(initial);
                db.ApplicationSettings.Add(row);
                await db.SaveChangesAsync(cancellationToken);
                return new ApplicationSettingsReadResult(initial, IsCorrupt: false);
            }

            var databaseSettings = FromRow(row);
            if (projection.IsCorrupt || projection.IsMissing)
            {
                await WriteProjectionAsync(databaseSettings, cancellationToken);
                return new ApplicationSettingsReadResult(databaseSettings, IsCorrupt: false);
            }

            if (projection.Settings.ProjectionRevision > row.ProjectionRevision)
            {
                row.SchemaVersion = projection.Settings.SchemaVersion;
                row.AutomaticUpdatesEnabled = projection.Settings.AutomaticUpdatesEnabled;
                row.UpdateFrequency = projection.Settings.UpdateFrequency.ToString();
                row.ProjectionRevision = projection.Settings.ProjectionRevision;
                row.ProjectionDirty = false;
                await db.SaveChangesAsync(cancellationToken);
                return new ApplicationSettingsReadResult(projection.Settings, IsCorrupt: false);
            }

            // An older binary writes the legacy JSON shape without ProjectionRevision.
            // Treat that file as a deliberate rollback-era settings update and import it.
            if (projection.Settings.ProjectionRevision == 0 && row.ProjectionRevision > 0)
            {
                var imported = projection.Settings with { ProjectionRevision = checked(row.ProjectionRevision + 1) };
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                row.SchemaVersion = imported.SchemaVersion;
                row.AutomaticUpdatesEnabled = imported.AutomaticUpdatesEnabled;
                row.UpdateFrequency = imported.UpdateFrequency.ToString();
                row.ProjectionRevision = imported.ProjectionRevision;
                row.ProjectionDirty = false;
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                await WriteProjectionAsync(imported, cancellationToken);
                return new ApplicationSettingsReadResult(imported, IsCorrupt: false);
            }

            if (projection.Settings.ProjectionRevision != row.ProjectionRevision
                || !SamePreferences(projection.Settings, databaseSettings))
            {
                await WriteProjectionAsync(databaseSettings, cancellationToken);
            }

            return new ApplicationSettingsReadResult(databaseSettings, IsCorrupt: false);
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
            var currentRevision = row?.ProjectionRevision ?? settings.ProjectionRevision;
            var revision = checked(Math.Max(currentRevision, settings.ProjectionRevision) + 1);
            var next = settings with { ProjectionRevision = revision };

            // Publish the rollback-readable projection first. If the DB commit is interrupted,
            // its higher revision lets the next versioned reader import this exact preference set.
            await legacyProjection.SaveAsync(next, cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            row ??= new ApplicationSettingsRow { Id = 1 };
            row.SchemaVersion = next.SchemaVersion;
            row.AutomaticUpdatesEnabled = next.AutomaticUpdatesEnabled;
            row.UpdateFrequency = next.UpdateFrequency.ToString();
            row.ProjectionRevision = revision;
            row.ProjectionDirty = false;
            if (db.Entry(row).State == EntityState.Detached) db.ApplicationSettings.Add(row);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task WriteProjectionAsync(ApplicationSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            await legacyProjection.SaveAsync(settings, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // The old updater helper reads this projection. Do not claim settings are available
            // when a rollback-readable copy cannot be repaired.
            throw new InvalidOperationException("The rollback-compatible application settings projection could not be synchronized.");
        }
    }

    private static bool SamePreferences(ApplicationSettings left, ApplicationSettings right) =>
        left.SchemaVersion == right.SchemaVersion
        && left.AutomaticUpdatesEnabled == right.AutomaticUpdatesEnabled
        && left.UpdateFrequency == right.UpdateFrequency;

    private static ApplicationSettingsRow ToRow(ApplicationSettings settings) => new()
    {
        Id = 1,
        SchemaVersion = settings.SchemaVersion,
        AutomaticUpdatesEnabled = settings.AutomaticUpdatesEnabled,
        UpdateFrequency = settings.UpdateFrequency.ToString(),
        ProjectionRevision = settings.ProjectionRevision,
        ProjectionDirty = false
    };

    private static ApplicationSettings FromRow(ApplicationSettingsRow row)
    {
        if (row.SchemaVersion != 1 || row.ProjectionRevision < 0
            || !Enum.TryParse<UpdateCheckFrequency>(row.UpdateFrequency, ignoreCase: false, out var frequency)
            || !Enum.IsDefined(frequency))
            throw new InvalidDataException("The SQLite application settings row is corrupt or unsupported.");
        return new ApplicationSettings(row.SchemaVersion, row.AutomaticUpdatesEnabled, frequency, row.ProjectionRevision);
    }

    private static void Validate(ApplicationSettings settings)
    {
        if (settings.SchemaVersion != 1 || !Enum.IsDefined(settings.UpdateFrequency) || settings.ProjectionRevision < 0)
            throw new ArgumentException("Application settings contain an unsupported value.", nameof(settings));
    }
}

public sealed class ApplicationSettingsProjectionInitializer(IApplicationSettingsStore settingsStore,
    SqliteManagedMovieRegistry managedMovieRegistry) : Microsoft.Extensions.Hosting.IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _ = await settingsStore.ReadAsync(cancellationToken);
        _ = await managedMovieRegistry.ReadAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
