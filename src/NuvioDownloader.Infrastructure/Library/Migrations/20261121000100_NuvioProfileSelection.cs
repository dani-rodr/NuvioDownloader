using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NuvioDownloader.Infrastructure.Library.Migrations;

[DbContext(typeof(LibraryDbContext))]
[Migration("20261121000100_NuvioProfileSelection")]
public sealed class NuvioProfileSelection : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("ALTER TABLE ApplicationSettings ADD COLUMN SelectedNuvioProfileIndex INTEGER NULL CHECK (SelectedNuvioProfileIndex IS NULL OR SelectedNuvioProfileIndex > 0);");
        migrationBuilder.Sql("PRAGMA user_version = 3;");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("ALTER TABLE ApplicationSettings DROP COLUMN SelectedNuvioProfileIndex;");
        migrationBuilder.Sql("PRAGMA user_version = 2;");
    }
}
