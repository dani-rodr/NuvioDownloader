using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NuvioDownloader.Infrastructure.Library.Migrations;

[DbContext(typeof(LibraryDbContext))]
[Migration("20261115000500_ApplicationStateTables")]
public sealed class ApplicationStateTables : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE ApplicationSettings (
                Id INTEGER NOT NULL PRIMARY KEY CHECK (Id = 1),
                SchemaVersion INTEGER NOT NULL CHECK (SchemaVersion = 1),
                AutomaticUpdatesEnabled INTEGER NOT NULL CHECK (AutomaticUpdatesEnabled IN (0, 1)),
                UpdateFrequency TEXT NOT NULL CHECK (UpdateFrequency IN ('FifteenMinutes', 'Hourly', 'EverySixHours', 'Daily')),
                ProjectionRevision INTEGER NOT NULL DEFAULT 0 CHECK (ProjectionRevision >= 0),
                ProjectionDirty INTEGER NOT NULL DEFAULT 0 CHECK (ProjectionDirty IN (0, 1))
            );

            CREATE TABLE ManagedMovieRegistry (
                ContentId TEXT NOT NULL PRIMARY KEY COLLATE NOCASE,
                Title TEXT NOT NULL,
                FileName TEXT NOT NULL,
                FullPath TEXT NOT NULL,
                SizeBytes INTEGER NOT NULL CHECK (SizeBytes >= 0),
                DownloadedAt INTEGER NOT NULL,
                LastWriteTimeUtc INTEGER NOT NULL,
                SortOrder INTEGER NOT NULL CHECK (SortOrder >= 0)
            );
            CREATE INDEX IX_ManagedMovieRegistry_SortOrder ON ManagedMovieRegistry(SortOrder);

            CREATE TABLE DownloadRecovery (
                ContentId TEXT NOT NULL PRIMARY KEY COLLATE NOCASE,
                MovieId TEXT NOT NULL,
                Title TEXT NOT NULL,
                ReleaseInfo TEXT NOT NULL,
                AddedAt INTEGER NOT NULL,
                StagingFileName TEXT NULL,
                BytesReceived INTEGER NOT NULL CHECK (BytesReceived >= 0),
                Cancelled INTEGER NOT NULL CHECK (Cancelled IN (0, 1))
            );

            CREATE TABLE ApplicationEvents (
                Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                Timestamp INTEGER NOT NULL,
                Severity TEXT NOT NULL,
                Code TEXT NOT NULL,
                Message TEXT NOT NULL,
                ContentId TEXT NULL,
                MovieTitle TEXT NULL,
                CorrelationId TEXT NULL
            );
            CREATE INDEX IX_ApplicationEvents_Timestamp ON ApplicationEvents(Timestamp DESC);

            CREATE TABLE UpdateOperations (
                RequestId TEXT NOT NULL PRIMARY KEY,
                Action TEXT NOT NULL CHECK (Action IN ('CheckOnly', 'Apply')),
                TargetDigest TEXT NULL,
                Status TEXT NOT NULL,
                CreatedAt INTEGER NOT NULL,
                UpdatedAt INTEGER NOT NULL,
                CHECK (TargetDigest IS NULL OR length(TargetDigest) = 71)
            );

            CREATE TABLE LegacyStateImports (
                Component TEXT NOT NULL PRIMARY KEY,
                SourceSha256 TEXT NOT NULL CHECK (length(SourceSha256) = 64),
                ImportedRecords INTEGER NOT NULL CHECK (ImportedRecords >= 0),
                ImportedAt INTEGER NOT NULL
            );
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Application state tables are rollback-sensitive and must not be dropped by an automatic migration.");
}
