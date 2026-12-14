using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Reading playlists finds each song's source identity by its id or by its hashed source id. Only the id had an index,
// so the "id or hash" lookup read every stored identity (about 25 ms on a real library) for every playlist read. With
// an index on the hash SQLite answers both halves from indexes.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261214030000_ProviderIdentityHashIndex")]
public class ProviderIdentityHashIndex : StoredDocumentKindIndex
{
    public const string HashIndexName = "IX_provider_track_identities_ExternalIdHash";

    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql($"""CREATE INDEX "{HashIndexName}" ON "provider_track_identities" ("ExternalIdHash");""");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql($"""DROP INDEX IF EXISTS "{HashIndexName}";""");
}
