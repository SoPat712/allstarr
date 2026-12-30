using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Sharing hearts between a Jellyfin and a Subsonic profile is gone. Its tables stay until a later version drops them:
// favorite_events refers to them, so that means rebuilding the table with everyone's hearts.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261230220000_RemoveSharedProviderHearts")]
public class RemoveSharedProviderHearts : ImportedPlaylistsDropSongs
{
    // Nothing runs a merge of two profiles any more, so one still waiting would wait forever.
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        UPDATE durable_jobs SET "State" = 'Cancelled', "CompletedAt" = "UpdatedAt", "CancellationRequestedAt" = "UpdatedAt",
            "Revision" = "Revision" + 1
        WHERE "Type" = 'favorite.link-union' AND "State" IN ('Pending', 'Running', 'RetryScheduled');
        """);

    protected override void Down(MigrationBuilder migrationBuilder) { }

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        modelBuilder.Entity("allstarr.Core.Favorites.FavoriteEventRecord", b =>
        {
            b.Metadata.RemoveCheckConstraint("CK_favorite_event_shared_scope");
            b.Ignore("SharedLinkId");
            b.Ignore("SharedLifecycleVersion");
        });
        modelBuilder.Ignore("allstarr.Core.Favorites.LinkedProviderFavoriteStateRecord");
        modelBuilder.Ignore("allstarr.Core.Favorites.ProviderFavoriteLinkRequestRecord");
        modelBuilder.Ignore("allstarr.Core.Favorites.ProviderFavoriteLinkMemberRecord");
        modelBuilder.Ignore("allstarr.Core.Favorites.ProviderFavoriteLinkRecord");
    }
}
