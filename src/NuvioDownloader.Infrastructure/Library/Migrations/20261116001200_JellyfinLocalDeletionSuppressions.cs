using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NuvioDownloader.Infrastructure.Library.Migrations;

[DbContext(typeof(LibraryDbContext))]
[Migration("20261116001200_JellyfinLocalDeletionSuppressions")]
public sealed class JellyfinLocalDeletionSuppressions : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("CREATE TABLE JellyfinLocalDeletions (Generation TEXT NOT NULL, ItemId TEXT NOT NULL COLLATE NOCASE, DeletedAt INTEGER NOT NULL, PRIMARY KEY (Generation, ItemId));");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE JellyfinLocalDeletions;");
}
