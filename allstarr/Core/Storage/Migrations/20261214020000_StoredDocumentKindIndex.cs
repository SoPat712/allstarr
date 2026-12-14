using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Allstarr's own stored documents (shared playlist membership, removed playlists' library history and the like) share a
// table with every stored song. Working out when saved songs were added looks them up by kind, and without an index on
// it SQLite read the whole table (about 90 ms on a real library) on every request that asked for those dates.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261214020000_StoredDocumentKindIndex")]
public class StoredDocumentKindIndex : LibraryTrackFacts
{
    public const string KindIndexName = "IX_external_metadata_snapshots_ResourceKind_ProviderId";

    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql($"""CREATE INDEX "{KindIndexName}" ON "external_metadata_snapshots" ("ResourceKind", "ProviderId");""");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql($"""DROP INDEX IF EXISTS "{KindIndexName}";""");
}
