using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NuvioDownloader.Infrastructure.Library.Migrations;

[DbContext(typeof(LibraryDbContext))]
[Migration("20261115000200_DurableLibraryProfileState")]
public sealed class DurableLibraryProfileState : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE LibraryProfiles (
                ProfileGeneration TEXT NOT NULL PRIMARY KEY,
                HasSuccessfulSnapshot INTEGER NOT NULL,
                LastSuccessfulRunId INTEGER NULL,
                LastSucceededAt INTEGER NULL,
                MovieCount INTEGER NULL
            );
            INSERT INTO LibraryProfiles(ProfileGeneration, HasSuccessfulSnapshot, LastSuccessfulRunId, LastSucceededAt, MovieCount)
            SELECT checks.ProfileGeneration, 1, checks.Id, checks.CompletedAt, checks.MovieCount
            FROM LibraryChecks AS checks
            WHERE checks.Outcome = 'success'
              AND checks.Id = (
                SELECT MAX(latest.Id) FROM LibraryChecks AS latest
                WHERE latest.ProfileGeneration = checks.ProfileGeneration AND latest.Outcome = 'success'
              );
            PRAGMA user_version = 2;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP TABLE IF EXISTS LibraryProfiles; PRAGMA user_version = 1;");
    }
}
