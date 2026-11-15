using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace NuvioDownloader.Infrastructure.Library;

public sealed class LibraryDbContext(DbContextOptions<LibraryDbContext> options, CacheGenerationStore generations) : DbContext(options)
{
    private static readonly ValueConverter<DateTimeOffset, long> UtcTicksConverter = new(
        value => value.UtcTicks,
        value => new DateTimeOffset(value, TimeSpan.Zero));
    private static readonly ValueConverter<DateTimeOffset?, long?> NullableUtcTicksConverter = new(
        value => value.HasValue ? value.Value.UtcTicks : null,
        value => value.HasValue ? new DateTimeOffset(value.Value, TimeSpan.Zero) : null);
    private static readonly ValueConverter<DateTime, long> UtcDateTimeTicksConverter = new(
        value => value.ToUniversalTime().Ticks,
        value => new DateTime(value, DateTimeKind.Utc));
    internal DbSet<LibraryMovieRow> Movies => Set<LibraryMovieRow>();
    internal DbSet<LibraryCheckRow> Checks => Set<LibraryCheckRow>();
    internal DbSet<LibraryChangeRow> Changes => Set<LibraryChangeRow>();
    internal DbSet<SourceSizeEstimateRow> Estimates => Set<SourceSizeEstimateRow>();
    internal DbSet<LibraryProfileRow> Profiles => Set<LibraryProfileRow>();
    internal DbSet<LibraryPreferenceRow> Preferences => Set<LibraryPreferenceRow>();
    internal DbSet<InitialSourceCheckRow> InitialSourceChecks => Set<InitialSourceCheckRow>();
    internal DbSet<ApplicationSettingsRow> ApplicationSettings => Set<ApplicationSettingsRow>();
    internal DbSet<ManagedMovieRegistryRow> ManagedMovieRegistry => Set<ManagedMovieRegistryRow>();
    internal DbSet<DownloadRecoveryRow> DownloadRecovery => Set<DownloadRecoveryRow>();
    internal DbSet<ApplicationEventRow> ApplicationEvents => Set<ApplicationEventRow>();
    internal DbSet<UpdateOperationRow> UpdateOperations => Set<UpdateOperationRow>();
    internal DbSet<LegacyStateImportRow> LegacyStateImports => Set<LegacyStateImportRow>();
    internal DbSet<JellyfinMovieRow> JellyfinMovies => Set<JellyfinMovieRow>();
    internal DbSet<JellyfinSyncStateRow> JellyfinSyncState => Set<JellyfinSyncStateRow>();
    internal DbSet<JellyfinConfigurationRow> JellyfinConfiguration => Set<JellyfinConfigurationRow>();
    internal DbSet<JellyfinConfigurationStateRow> JellyfinConfigurationState => Set<JellyfinConfigurationStateRow>();
    internal DbSet<JellyfinLocalDeletionRow> JellyfinLocalDeletions => Set<JellyfinLocalDeletionRow>();
    internal DbSet<AutoManageSuppressionRow> AutoManageSuppressions => Set<AutoManageSuppressionRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<LibraryMovieRow>(entity =>
        {
            entity.ToTable("LibraryMovies");
            entity.HasKey(movie => new { movie.ContentId, movie.ProfileGeneration });
            entity.Property(movie => movie.ContentId).HasMaxLength(512).UseCollation("NOCASE");
            entity.Property(movie => movie.ProfileGeneration).HasMaxLength(128);
            entity.Property(movie => movie.Id).HasMaxLength(512).IsRequired();
            entity.Property(movie => movie.Title).HasMaxLength(2048).IsRequired();
            entity.Property(movie => movie.ReleaseInfo).HasMaxLength(256).IsRequired();
            entity.Property(movie => movie.PosterUrl).HasMaxLength(4096);
            entity.Property(movie => movie.Description).HasMaxLength(8192);
            entity.Property(movie => movie.AddedAt).HasConversion(UtcTicksConverter);
            entity.Property(movie => movie.FirstSeenAt).HasConversion(UtcTicksConverter);
            entity.Property(movie => movie.LastSeenAt).HasConversion(UtcTicksConverter);
            entity.Property(movie => movie.RemovedAt).HasConversion(NullableUtcTicksConverter);
            entity.HasIndex(movie => movie.IsSaved);
        });
        modelBuilder.Entity<LibraryCheckRow>(entity =>
        {
            entity.ToTable("LibraryChecks");
            entity.HasKey(check => check.Id);
            entity.Property(check => check.ProfileGeneration).HasMaxLength(128);
            entity.Property(check => check.Trigger).HasMaxLength(32).IsRequired();
            entity.Property(check => check.Outcome).HasMaxLength(24).IsRequired();
            entity.Property(check => check.SafeError).HasMaxLength(64);
            entity.Property(check => check.StartedAt).HasConversion(UtcTicksConverter);
            entity.Property(check => check.CompletedAt).HasConversion(NullableUtcTicksConverter);
        });
        modelBuilder.Entity<LibraryChangeRow>(entity =>
        {
            entity.ToTable("LibraryChanges");
            entity.HasKey(change => change.Id);
            entity.Property(change => change.ContentId).HasMaxLength(512).UseCollation("NOCASE");
            entity.Property(change => change.ProfileGeneration).HasMaxLength(128);
            entity.Property(change => change.ChangeType).HasMaxLength(16).IsRequired();
            entity.Property(change => change.Title).HasMaxLength(2048).IsRequired();
            entity.Property(change => change.DetectedAt).HasConversion(UtcTicksConverter);
            entity.HasIndex(change => change.DetectedAt);
        });
        modelBuilder.Entity<SourceSizeEstimateRow>(entity =>
        {
            entity.ToTable("SourceSizeEstimates");
            entity.HasKey(estimate => new { estimate.ContentId, estimate.ProfileGeneration, estimate.SourceGeneration, estimate.PolicyVersion });
            entity.Property(estimate => estimate.ContentId).HasMaxLength(512).UseCollation("NOCASE");
            entity.Property(estimate => estimate.ProfileGeneration).HasMaxLength(128);
            entity.Property(estimate => estimate.SourceGeneration).HasMaxLength(128);
            entity.Property(estimate => estimate.Status).HasMaxLength(16);
            entity.Property(estimate => estimate.CheckedAt).HasConversion(UtcTicksConverter);
            entity.Property(estimate => estimate.ExpiresAt).HasConversion(UtcTicksConverter);
        });
        modelBuilder.Entity<LibraryProfileRow>(entity =>
        {
            entity.ToTable("LibraryProfiles");
            entity.HasKey(profile => profile.ProfileGeneration);
            entity.Property(profile => profile.ProfileGeneration).HasMaxLength(128);
            entity.Property(profile => profile.LastSucceededAt).HasConversion(NullableUtcTicksConverter);
        });
        modelBuilder.Entity<LibraryPreferenceRow>(entity =>
        {
            entity.ToTable("CachePreferences");
            entity.HasKey(preference => preference.Id);
            entity.Property(preference => preference.Id).ValueGeneratedNever();
        });
        modelBuilder.Entity<InitialSourceCheckRow>(entity =>
        {
            entity.ToTable("InitialSourceChecks");
            entity.HasKey(check => new { check.ContentId, check.ProfileGeneration, check.SourceGeneration, check.PolicyVersion });
            entity.Property(check => check.ContentId).HasMaxLength(512).UseCollation("NOCASE");
            entity.Property(check => check.ProfileGeneration).HasMaxLength(128);
            entity.Property(check => check.SourceGeneration).HasMaxLength(128);
            entity.Property(check => check.Status).HasMaxLength(24).IsRequired();
            entity.Property(check => check.CheckedAt).HasConversion(UtcTicksConverter);
            entity.Property(check => check.NextRetryAt).HasConversion(NullableUtcTicksConverter);
        });
        modelBuilder.Entity<ApplicationSettingsRow>(entity =>
        {
            entity.ToTable("ApplicationSettings");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.Property(row => row.UpdateFrequency).HasMaxLength(32).IsRequired();
            entity.Property(row => row.AutoManageSavedMovies).IsRequired();
            entity.Property(row => row.AutoManageEnabledAt).HasConversion(NullableUtcTicksConverter);
            entity.Property(row => row.AutoManageProfileGeneration).HasMaxLength(128);
        });
        modelBuilder.Entity<ManagedMovieRegistryRow>(entity =>
        {
            entity.ToTable("ManagedMovieRegistry");
            entity.HasKey(row => row.ContentId);
            entity.Property(row => row.ContentId).HasMaxLength(512).UseCollation("NOCASE");
            entity.Property(row => row.Title).HasMaxLength(2048).IsRequired();
            entity.Property(row => row.FileName).HasMaxLength(512).IsRequired();
            entity.Property(row => row.FullPath).HasMaxLength(4096).IsRequired();
            entity.Property(row => row.DownloadedAt).HasConversion(UtcTicksConverter);
            entity.Property(row => row.LastWriteTimeUtc).HasConversion(UtcDateTimeTicksConverter);
            entity.Property(row => row.SortOrder).IsRequired();
            entity.Property(row => row.IsAutomaticallyManaged).IsRequired();
            entity.Property(row => row.NuvioAddedAt).HasConversion(NullableUtcTicksConverter);
            entity.Property(row => row.AutoManageMissingPolls).IsRequired();
            entity.HasIndex(row => row.SortOrder);
        });
        modelBuilder.Entity<DownloadRecoveryRow>(entity =>
        {
            entity.ToTable("DownloadRecovery");
            entity.HasKey(row => row.ContentId);
            entity.Property(row => row.ContentId).HasMaxLength(512).UseCollation("NOCASE");
            entity.Property(row => row.MovieId).HasMaxLength(512).IsRequired();
            entity.Property(row => row.Title).HasMaxLength(2048).IsRequired();
            entity.Property(row => row.ReleaseInfo).HasMaxLength(256).IsRequired();
            entity.Property(row => row.AddedAt).HasConversion(UtcTicksConverter);
            entity.Property(row => row.StagingFileName).HasMaxLength(512);
            entity.Property(row => row.AutomaticallyManaged).IsRequired();
        });
        modelBuilder.Entity<ApplicationEventRow>(entity =>
        {
            entity.ToTable("ApplicationEvents");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Severity).HasMaxLength(16).IsRequired();
            entity.Property(row => row.Code).HasMaxLength(128).IsRequired();
            entity.Property(row => row.Message).HasMaxLength(2048).IsRequired();
            entity.Property(row => row.ContentId).HasMaxLength(512);
            entity.Property(row => row.MovieTitle).HasMaxLength(2048);
            entity.Property(row => row.CorrelationId).HasMaxLength(128);
            entity.Property(row => row.Timestamp).HasConversion(UtcTicksConverter);
            entity.HasIndex(row => row.Timestamp);
        });
        modelBuilder.Entity<UpdateOperationRow>(entity =>
        {
            entity.ToTable("UpdateOperations");
            entity.HasKey(row => row.RequestId);
            entity.Property(row => row.RequestId).HasMaxLength(32);
            entity.Property(row => row.Action).HasMaxLength(16).IsRequired();
            entity.Property(row => row.TargetDigest).HasMaxLength(71);
            entity.Property(row => row.Status).HasMaxLength(32).IsRequired();
            entity.Property(row => row.CreatedAt).HasConversion(UtcTicksConverter);
            entity.Property(row => row.UpdatedAt).HasConversion(UtcTicksConverter);
        });
        modelBuilder.Entity<LegacyStateImportRow>(entity =>
        {
            entity.ToTable("LegacyStateImports");
            entity.HasKey(row => row.Component);
            entity.Property(row => row.Component).HasMaxLength(32);
            entity.Property(row => row.SourceSha256).HasMaxLength(64).IsRequired();
            entity.Property(row => row.ImportedAt).HasConversion(UtcTicksConverter);
        });
        modelBuilder.Entity<JellyfinMovieRow>(entity =>
        {
            entity.ToTable("JellyfinMovies");
            entity.HasKey(row => row.ContentId);
            entity.Property(row => row.ContentId).HasMaxLength(512).UseCollation("NOCASE");
            entity.Property(row => row.Generation).HasMaxLength(128).IsRequired();
            entity.Property(row => row.ItemId).HasMaxLength(64).IsRequired();
            entity.Property(row => row.Title).HasMaxLength(2048).IsRequired();
            entity.Property(row => row.ReleaseInfo).HasMaxLength(256).IsRequired();
            entity.Property(row => row.PosterTag).HasMaxLength(256);
            entity.Property(row => row.Description).HasMaxLength(8192);
            entity.Property(row => row.RelativePath).HasMaxLength(4096);
            entity.Property(row => row.AddedAt).HasConversion(UtcTicksConverter);
            entity.Property(row => row.SyncedAt).HasConversion(UtcTicksConverter);
        });
        modelBuilder.Entity<JellyfinSyncStateRow>(entity =>
        {
            entity.ToTable("JellyfinSyncState");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.Property(row => row.Generation).HasMaxLength(128).IsRequired();
            entity.Property(row => row.LastAttemptAt).HasConversion(NullableUtcTicksConverter);
            entity.Property(row => row.LastSucceededAt).HasConversion(NullableUtcTicksConverter);
            entity.Property(row => row.SafeError).HasMaxLength(64);
        });
        modelBuilder.Entity<JellyfinConfigurationRow>(entity =>
        {
            entity.ToTable("JellyfinConfiguration");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.Property(row => row.EncryptedPayload).IsRequired();
            entity.Property(row => row.UpdatedAt).HasConversion(UtcTicksConverter);
        });
        modelBuilder.Entity<JellyfinConfigurationStateRow>(entity =>
        {
            entity.ToTable("JellyfinConfigurationState");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.Property(row => row.Generation).HasMaxLength(128).IsRequired();
            entity.Property(row => row.LegacyImportCompletedAt).HasConversion(NullableUtcTicksConverter);
        });
        modelBuilder.Entity<JellyfinLocalDeletionRow>(entity =>
        {
            entity.ToTable("JellyfinLocalDeletions");
            entity.HasKey(row => new { row.Generation, row.ItemId });
            entity.Property(row => row.Generation).HasMaxLength(128).IsRequired();
            entity.Property(row => row.ItemId).HasMaxLength(64).IsRequired();
            entity.Property(row => row.DeletedAt).HasConversion(UtcTicksConverter);
        });
        modelBuilder.Entity<AutoManageSuppressionRow>(entity =>
        {
            entity.ToTable("AutoManageSuppressions");
            entity.HasKey(row => new { row.ProfileGeneration, row.ContentId });
            entity.Property(row => row.ProfileGeneration).HasMaxLength(128).IsRequired();
            entity.Property(row => row.ContentId).HasMaxLength(512).UseCollation("NOCASE");
            entity.Property(row => row.Reason).HasMaxLength(24).IsRequired();
            entity.Property(row => row.SuppressedAt).HasConversion(UtcTicksConverter);
        });
    }

    internal string ProfileGeneration => generations.Current.ProfileGeneration;
}

internal sealed class LibraryProfileRow
{
    public string ProfileGeneration { get; set; } = "default";
    public bool HasSuccessfulSnapshot { get; set; }
    public long? LastSuccessfulRunId { get; set; }
    public DateTimeOffset? LastSucceededAt { get; set; }
    public int? MovieCount { get; set; }
}

internal sealed class LibraryPreferenceRow
{
    public int Id { get; set; } = 1;
    public int SchemaVersion { get; set; } = 1;
    public int CheckIntervalMinutes { get; set; } = 15;
    public int HistoryRetentionDays { get; set; } = 90;
}

internal sealed class LibraryMovieRow
{
    public string ContentId { get; set; } = string.Empty;
    public string ProfileGeneration { get; set; } = "default";
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string ReleaseInfo { get; set; } = string.Empty;
    public DateTimeOffset AddedAt { get; set; }
    public string? PosterUrl { get; set; }
    public string? Description { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset? RemovedAt { get; set; }
    public bool IsSaved { get; set; }
}

internal sealed class LibraryCheckRow
{
    public long Id { get; set; }
    public string Trigger { get; set; } = string.Empty;
    public string ProfileGeneration { get; set; } = "default";
    public string Outcome { get; set; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public int? MovieCount { get; set; }
    public string? SafeError { get; set; }
    public bool IsBaseline { get; set; }
}

internal sealed class LibraryChangeRow
{
    public long Id { get; set; }
    public string ContentId { get; set; } = string.Empty;
    public string ProfileGeneration { get; set; } = "default";
    public string ChangeType { get; set; } = string.Empty;
    public DateTimeOffset DetectedAt { get; set; }
    public string Title { get; set; } = string.Empty;
    public long RunId { get; set; }
}

internal sealed class SourceSizeEstimateRow
{
    public string ContentId { get; set; } = string.Empty;
    public string ProfileGeneration { get; set; } = "default";
    public string SourceGeneration { get; set; } = "default";
    public int PolicyVersion { get; set; }
    public string Status { get; set; } = string.Empty;
    public long? SizeBytes { get; set; }
    public DateTimeOffset CheckedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}

internal sealed class InitialSourceCheckRow
{
    public string ContentId { get; set; } = string.Empty;
    public string ProfileGeneration { get; set; } = "default";
    public string SourceGeneration { get; set; } = "default";
    public int PolicyVersion { get; set; }
    public string Status { get; set; } = string.Empty;
    public long? SizeBytes { get; set; }
    public DateTimeOffset CheckedAt { get; set; }
    public int RetryCount { get; set; }
    public DateTimeOffset? NextRetryAt { get; set; }
}

internal sealed class ApplicationSettingsRow
{
    public int Id { get; set; } = 1;
    public int SchemaVersion { get; set; } = 1;
    public bool AutomaticUpdatesEnabled { get; set; }
    public string UpdateFrequency { get; set; } = "FifteenMinutes";
    public bool AutoManageSavedMovies { get; set; }
    public DateTimeOffset? AutoManageEnabledAt { get; set; }
    public string? AutoManageProfileGeneration { get; set; }
}

internal sealed class ManagedMovieRegistryRow
{
    public string ContentId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public DateTimeOffset DownloadedAt { get; set; }
    public DateTime LastWriteTimeUtc { get; set; }
    public long SortOrder { get; set; }
    public bool IsAutomaticallyManaged { get; set; }
    public DateTimeOffset? NuvioAddedAt { get; set; }
    public int AutoManageMissingPolls { get; set; }
}

internal sealed class DownloadRecoveryRow
{
    public string ContentId { get; set; } = string.Empty;
    public string MovieId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string ReleaseInfo { get; set; } = string.Empty;
    public DateTimeOffset AddedAt { get; set; }
    public string? StagingFileName { get; set; }
    public long BytesReceived { get; set; }
    public bool Cancelled { get; set; }
    public bool AutomaticallyManaged { get; set; }
}

internal sealed class ApplicationEventRow
{
    public long Id { get; set; }
    public DateTimeOffset Timestamp { get; set; }
    public string Severity { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? ContentId { get; set; }
    public string? MovieTitle { get; set; }
    public string? CorrelationId { get; set; }
}

internal sealed class UpdateOperationRow
{
    public string RequestId { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string? TargetDigest { get; set; }
    public string Status { get; set; } = "Pending";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class LegacyStateImportRow
{
    public string Component { get; set; } = string.Empty;
    public string SourceSha256 { get; set; } = string.Empty;
    public int ImportedRecords { get; set; }
    public DateTimeOffset ImportedAt { get; set; }
}

internal sealed class JellyfinMovieRow
{
    public string ContentId { get; set; } = string.Empty;
    public string Generation { get; set; } = string.Empty;
    public string ItemId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string ReleaseInfo { get; set; } = string.Empty;
    public DateTimeOffset AddedAt { get; set; }
    public string? PosterTag { get; set; }
    public string? Description { get; set; }
    public string? RelativePath { get; set; }
    public DateTimeOffset SyncedAt { get; set; }
}

internal sealed class JellyfinSyncStateRow
{
    public int Id { get; set; } = 1;
    public string Generation { get; set; } = string.Empty;
    public DateTimeOffset? LastAttemptAt { get; set; }
    public DateTimeOffset? LastSucceededAt { get; set; }
    public string? SafeError { get; set; }
    public int MovieCount { get; set; }
}

internal sealed class JellyfinConfigurationRow
{
    public int Id { get; set; } = 1;
    public byte[] EncryptedPayload { get; set; } = [];
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class JellyfinConfigurationStateRow
{
    public int Id { get; set; } = 1;
    public string Generation { get; set; } = string.Empty;
    public DateTimeOffset? LegacyImportCompletedAt { get; set; }
}

internal sealed class JellyfinLocalDeletionRow
{
    public string Generation { get; set; } = string.Empty;
    public string ItemId { get; set; } = string.Empty;
    public DateTimeOffset DeletedAt { get; set; }
}

internal sealed class AutoManageSuppressionRow
{
    public string ProfileGeneration { get; set; } = string.Empty;
    public string ContentId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public DateTimeOffset SuppressedAt { get; set; }
}
