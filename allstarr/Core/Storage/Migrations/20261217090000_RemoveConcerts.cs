using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Concerts are gone, so what they stored goes too: the household's Concerts settings, each listener's own concert
// place, and the saved Ticketmaster key. The key's encrypted versions are deleted with its reference, so no secret that
// nothing can read stays at rest. Only references made for the Ticketmaster key are touched.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261217090000_RemoveConcerts")]
public class RemoveConcerts : RemoveNotificationExtras
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DELETE FROM runtime_settings WHERE "Key" LIKE 'Concerts:%';
            DELETE FROM external_metadata_snapshots WHERE "ProviderId" = 'allstarr' AND "ResourceKind" = 'concert-place';
            DELETE FROM secret_versions WHERE "SecretReferenceId" IN
                (SELECT "Id" FROM secret_references WHERE "Purpose" = 'ticketmaster-api-key' AND "UserId" IS NULL);
            DELETE FROM secret_references WHERE "Purpose" = 'ticketmaster-api-key' AND "UserId" IS NULL;
            """);
    }

    // Nothing to undo: earlier versions treat missing concert settings as concerts not set up.
    protected override void Down(MigrationBuilder migrationBuilder)
    {
    }
}
