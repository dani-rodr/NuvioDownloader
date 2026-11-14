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
    internal DbSet<LibraryMovieRow> Movies => Set<LibraryMovieRow>();
    internal DbSet<LibraryCheckRow> Checks => Set<LibraryCheckRow>();
    internal DbSet<LibraryChangeRow> Changes => Set<LibraryChangeRow>();
    internal DbSet<SourceSizeEstimateRow> Estimates => Set<SourceSizeEstimateRow>();
    internal DbSet<LibraryProfileRow> Profiles => Set<LibraryProfileRow>();
    internal DbSet<LibraryPreferenceRow> Preferences => Set<LibraryPreferenceRow>();
    internal DbSet<InitialSourceCheckRow> InitialSourceChecks => Set<InitialSourceCheckRow>();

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
}
