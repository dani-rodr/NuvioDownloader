using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NuvioDownloader.Infrastructure.Library.Migrations;

[DbContext(typeof(LibraryDbContext))]
[Migration("20261115000700_JellyfinLibraryCache")]
public sealed class JellyfinLibraryCache : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE JellyfinMovies (
            ContentId TEXT NOT NULL COLLATE NOCASE PRIMARY KEY,
            Generation TEXT NOT NULL,
            ItemId TEXT NOT NULL,
            Title TEXT NOT NULL,
            ReleaseInfo TEXT NOT NULL,
            AddedAt INTEGER NOT NULL,
            PosterTag TEXT NULL,
            Description TEXT NULL,
            ItemPath TEXT NULL,
            SyncedAt INTEGER NOT NULL
        );
        CREATE TABLE JellyfinSyncState (
            Id INTEGER NOT NULL PRIMARY KEY CHECK (Id = 1),
            Generation TEXT NOT NULL,
            LastAttemptAt INTEGER NULL,
            LastSucceededAt INTEGER NULL,
            SafeError TEXT NULL,
            MovieCount INTEGER NOT NULL DEFAULT 0
        );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Jellyfin cache data must not be dropped by an automatic migration.");
}
