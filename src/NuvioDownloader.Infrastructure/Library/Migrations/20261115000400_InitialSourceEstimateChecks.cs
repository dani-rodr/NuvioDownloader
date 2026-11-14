using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NuvioDownloader.Infrastructure.Library.Migrations;

[DbContext(typeof(LibraryDbContext))]
[Migration("20261115000400_InitialSourceEstimateChecks")]
public sealed class InitialSourceEstimateChecks : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE InitialSourceChecks (
                ContentId TEXT NOT NULL COLLATE NOCASE,
                ProfileGeneration TEXT NOT NULL,
                SourceGeneration TEXT NOT NULL,
                PolicyVersion INTEGER NOT NULL,
                Status TEXT NOT NULL,
                SizeBytes INTEGER NULL,
                CheckedAt INTEGER NOT NULL,
                PRIMARY KEY(ContentId, ProfileGeneration, SourceGeneration, PolicyVersion)
            );
            CREATE INDEX IX_InitialSourceChecks_ProfileGeneration_SourceGeneration
                ON InitialSourceChecks(ProfileGeneration, SourceGeneration);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP TABLE IF EXISTS InitialSourceChecks;");
    }
}
