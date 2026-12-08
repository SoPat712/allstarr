using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Only the health check's own listener is synthetic, and a synthetic listener has no history, mixes or stats. Earlier
// versions left the mark on a listener the check stopped using (every Jellyfin check moved to the server API key), so
// that listener's history disappeared. A listener whose finished check left nothing to clean up gets its mark back off.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261208010000_ReleaseFormerHealthListeners")]
public class ReleaseFormerHealthListeners : LibraryQuarantine
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            UPDATE users SET "IsSynthetic" = 0
            WHERE "IsSynthetic" = 1
              AND NOT EXISTS (SELECT 1 FROM job_schedules s WHERE s."JobType" = 'health.smoke' AND s."OwnerUserId" = users."Id")
              AND NOT EXISTS (SELECT 1 FROM health_smoke_runs r WHERE r."OwnerUserId" = users."Id" AND (r."CompletedJson" IS NULL OR
                  r."ArtifactsJson" NOT IN ('{}', '{"itemId":null,"originalHeart":null,"playlistId":null,"playlistName":null,"playing":false}')));
            """);
    }

    // Nothing to undo: an ordinary listener is valid for every earlier version.
    protected override void Down(MigrationBuilder migrationBuilder)
    {
    }
}
