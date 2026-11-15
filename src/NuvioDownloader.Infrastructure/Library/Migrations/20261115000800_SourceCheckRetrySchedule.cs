using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NuvioDownloader.Infrastructure.Library.Migrations;

[DbContext(typeof(LibraryDbContext))]
[Migration("20261115000800_SourceCheckRetrySchedule")]
public sealed class SourceCheckRetrySchedule : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE InitialSourceChecks ADD COLUMN RetryCount INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE InitialSourceChecks ADD COLUMN NextRetryAt INTEGER NULL;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Source retry state must not be dropped by an automatic migration.");
}
