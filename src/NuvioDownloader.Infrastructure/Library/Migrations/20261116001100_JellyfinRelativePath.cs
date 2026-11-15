using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NuvioDownloader.Infrastructure.Library.Migrations;

[DbContext(typeof(LibraryDbContext))]
[Migration("20261116001100_JellyfinRelativePath")]
public sealed class JellyfinRelativePath : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("ALTER TABLE JellyfinMovies ADD COLUMN RelativePath TEXT NULL;");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Jellyfin item paths are retained only as paths relative to the configured movie root.");
}
