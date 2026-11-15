using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NuvioDownloader.Infrastructure.Library.Migrations;

[DbContext(typeof(LibraryDbContext))]
[Migration("20261115000900_RemoveJellyfinItemPath")]
public sealed class RemoveJellyfinItemPath : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("ALTER TABLE JellyfinMovies DROP COLUMN ItemPath;");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Jellyfin absolute paths must not be stored in the application database.");
}
