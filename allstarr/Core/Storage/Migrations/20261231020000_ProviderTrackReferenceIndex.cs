using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Kept songs show when they were last played, looked up by recording, item id or service song. SQLite only uses the
// indexes when all three have one; without this it read a listener's whole history each time.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261231020000_ProviderTrackReferenceIndex")]
public class ProviderTrackReferenceIndex : LibraryInstrumentals
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""CREATE INDEX "IX_listening_events_ProviderTrackReference" ON "listening_events" ("ProviderTrackReference");""");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_listening_events_ProviderTrackReference";""");
}
