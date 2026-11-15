using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NuvioDownloader.Infrastructure.Library.Migrations;

[DbContext(typeof(LibraryDbContext))]
[Migration("20261115000600_CacheGenerationState")]
public sealed class CacheGenerationState : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE IF NOT EXISTS CacheGenerationState (
            Id INTEGER NOT NULL PRIMARY KEY CHECK (Id = 1),
            StateJson TEXT NOT NULL CHECK (length(StateJson) <= 4096)
        );
        ALTER TABLE ApplicationSettings DROP COLUMN ProjectionRevision;
        ALTER TABLE ApplicationSettings DROP COLUMN ProjectionDirty;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Cache generation state must not be dropped by an automatic migration.");
}
