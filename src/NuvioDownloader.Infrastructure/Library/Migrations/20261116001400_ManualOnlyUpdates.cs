using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NuvioDownloader.Infrastructure.Library.Migrations;

[DbContext(typeof(LibraryDbContext))]
[Migration("20261116001400_ManualOnlyUpdates")]
public sealed class ManualOnlyUpdates : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("ALTER TABLE ApplicationSettings DROP COLUMN AutomaticUpdatesEnabled;");
        migrationBuilder.Sql("ALTER TABLE ApplicationSettings DROP COLUMN UpdateFrequency;");
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Automatic updater preferences are permanently removed.");
}
