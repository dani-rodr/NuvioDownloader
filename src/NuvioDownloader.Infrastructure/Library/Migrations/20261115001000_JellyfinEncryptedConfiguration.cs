using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NuvioDownloader.Infrastructure.Library.Migrations;

[DbContext(typeof(LibraryDbContext))]
[Migration("20261115001000_JellyfinEncryptedConfiguration")]
public sealed class JellyfinEncryptedConfiguration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE JellyfinConfiguration (
            Id INTEGER NOT NULL PRIMARY KEY CHECK (Id = 1),
            EncryptedPayload BLOB NOT NULL CHECK (length(EncryptedPayload) BETWEEN 1 AND 16384),
            UpdatedAt INTEGER NOT NULL
        );
        CREATE TABLE JellyfinConfigurationState (
            Id INTEGER NOT NULL PRIMARY KEY CHECK (Id = 1),
            Generation TEXT NOT NULL CHECK (length(Generation) BETWEEN 1 AND 128),
            LegacyImportCompletedAt INTEGER NULL
        );
        INSERT INTO JellyfinConfigurationState(Id, Generation, LegacyImportCompletedAt) VALUES (1, 'legacy', NULL);
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Encrypted Jellyfin configuration must not be dropped by an automatic migration.");
}
