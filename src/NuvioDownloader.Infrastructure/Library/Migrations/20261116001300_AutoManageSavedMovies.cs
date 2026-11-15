using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NuvioDownloader.Infrastructure.Library.Migrations;

[DbContext(typeof(LibraryDbContext))]
[Migration("20261116001300_AutoManageSavedMovies")]
public sealed class AutoManageSavedMovies : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("ALTER TABLE ApplicationSettings ADD COLUMN AutoManageSavedMovies INTEGER NOT NULL DEFAULT 0 CHECK (AutoManageSavedMovies IN (0, 1));");
        migrationBuilder.Sql("ALTER TABLE ApplicationSettings ADD COLUMN AutoManageEnabledAt INTEGER NULL;");
        migrationBuilder.Sql("ALTER TABLE ApplicationSettings ADD COLUMN AutoManageProfileGeneration TEXT NULL;");
        migrationBuilder.Sql("ALTER TABLE ManagedMovieRegistry ADD COLUMN IsAutomaticallyManaged INTEGER NOT NULL DEFAULT 0 CHECK (IsAutomaticallyManaged IN (0, 1));");
        migrationBuilder.Sql("ALTER TABLE ManagedMovieRegistry ADD COLUMN NuvioAddedAt INTEGER NULL;");
        migrationBuilder.Sql("ALTER TABLE ManagedMovieRegistry ADD COLUMN AutoManageMissingPolls INTEGER NOT NULL DEFAULT 0 CHECK (AutoManageMissingPolls BETWEEN 0 AND 2);");
        migrationBuilder.Sql("ALTER TABLE DownloadRecovery ADD COLUMN AutomaticallyManaged INTEGER NOT NULL DEFAULT 0 CHECK (AutomaticallyManaged IN (0, 1));");
        migrationBuilder.Sql("UPDATE CachePreferences SET CheckIntervalMinutes = 1 WHERE Id = 1 AND CheckIntervalMinutes = 15;");
        migrationBuilder.Sql("CREATE TABLE AutoManageSuppressions (ProfileGeneration TEXT NOT NULL CHECK (length(ProfileGeneration) BETWEEN 1 AND 128), ContentId TEXT NOT NULL COLLATE NOCASE CHECK (length(ContentId) BETWEEN 1 AND 512), Reason TEXT NOT NULL CHECK (Reason IN ('NoSources', 'Evicted')), SuppressedAt INTEGER NOT NULL, PRIMARY KEY (ProfileGeneration, ContentId));");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("ALTER TABLE ManagedMovieRegistry DROP COLUMN NuvioAddedAt;");
        migrationBuilder.Sql("ALTER TABLE ManagedMovieRegistry DROP COLUMN AutoManageMissingPolls;");
        migrationBuilder.Sql("ALTER TABLE ManagedMovieRegistry DROP COLUMN IsAutomaticallyManaged;");
        migrationBuilder.Sql("ALTER TABLE ApplicationSettings DROP COLUMN AutoManageSavedMovies;");
        migrationBuilder.Sql("ALTER TABLE ApplicationSettings DROP COLUMN AutoManageEnabledAt;");
        migrationBuilder.Sql("ALTER TABLE ApplicationSettings DROP COLUMN AutoManageProfileGeneration;");
        migrationBuilder.Sql("ALTER TABLE DownloadRecovery DROP COLUMN AutomaticallyManaged;");
        migrationBuilder.Sql("DROP TABLE AutoManageSuppressions;");
    }
}
