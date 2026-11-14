using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NuvioDownloader.Infrastructure.Library.Migrations;

[DbContext(typeof(LibraryDbContext))]
[Migration("20261115000100_InitialCacheSchema")]
public sealed class InitialCacheSchema : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE LibraryMovies (
                ContentId TEXT NOT NULL COLLATE NOCASE,
                ProfileGeneration TEXT NOT NULL,
                Id TEXT NOT NULL, Title TEXT NOT NULL, ReleaseInfo TEXT NOT NULL,
                AddedAt INTEGER NOT NULL, PosterUrl TEXT NULL, Description TEXT NULL,
                FirstSeenAt INTEGER NOT NULL, LastSeenAt INTEGER NOT NULL, RemovedAt INTEGER NULL,
                IsSaved INTEGER NOT NULL,
                PRIMARY KEY(ContentId, ProfileGeneration)
            );
            CREATE INDEX IX_LibraryMovies_ProfileGeneration_IsSaved_AddedAt ON LibraryMovies(ProfileGeneration, IsSaved, AddedAt DESC);
            CREATE TABLE LibraryChecks (
                Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                Trigger TEXT NOT NULL, ProfileGeneration TEXT NOT NULL, Outcome TEXT NOT NULL, StartedAt INTEGER NOT NULL,
                CompletedAt INTEGER NULL, MovieCount INTEGER NULL, SafeError TEXT NULL,
                IsBaseline INTEGER NOT NULL
            );
            CREATE TABLE LibraryChanges (
                Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                ContentId TEXT NOT NULL COLLATE NOCASE, ProfileGeneration TEXT NOT NULL,
                ChangeType TEXT NOT NULL, DetectedAt INTEGER NOT NULL,
                Title TEXT NOT NULL, RunId INTEGER NOT NULL,
                UNIQUE(ContentId, ProfileGeneration, ChangeType, RunId)
            );
            CREATE INDEX IX_LibraryChanges_ProfileGeneration_DetectedAt ON LibraryChanges(ProfileGeneration, DetectedAt DESC);
            CREATE TABLE SourceSizeEstimates (
                ContentId TEXT NOT NULL COLLATE NOCASE,
                ProfileGeneration TEXT NOT NULL, SourceGeneration TEXT NOT NULL,
                PolicyVersion INTEGER NOT NULL, Status TEXT NOT NULL,
                SizeBytes INTEGER NULL, CheckedAt INTEGER NOT NULL, ExpiresAt INTEGER NOT NULL,
                PRIMARY KEY(ContentId, ProfileGeneration, SourceGeneration, PolicyVersion)
            );
            CREATE TABLE CachePreferences (
                Id INTEGER NOT NULL PRIMARY KEY CHECK (Id = 1),
                SchemaVersion INTEGER NOT NULL, CheckIntervalMinutes INTEGER NOT NULL,
                HistoryRetentionDays INTEGER NOT NULL
            );
            PRAGMA user_version = 1;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TABLE IF EXISTS CachePreferences;
            DROP TABLE IF EXISTS SourceSizeEstimates;
            DROP TABLE IF EXISTS LibraryChanges;
            DROP TABLE IF EXISTS LibraryChecks;
            DROP TABLE IF EXISTS LibraryMovies;
            PRAGMA user_version = 0;
            """);
    }
}
