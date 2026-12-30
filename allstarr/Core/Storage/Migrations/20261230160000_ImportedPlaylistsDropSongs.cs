using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Playlists brought over from version 2 kept every song their source ever had, so On Repeat grew with each sync. They
// now drop what the source drops, like any other linked playlist. Before the first beta the import didn't mark its
// playlists, and every other new playlist already dropped songs, so the date (2026-12-01) finds those.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261230160000_ImportedPlaylistsDropSongs")]
public class ImportedPlaylistsDropSongs : SongReplacements
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        UPDATE playlist_links SET "MirrorStaleEntries" = 1, "Revision" = "Revision" + 1
        WHERE "MirrorStaleEntries" = 0 AND "ImportMode" = 'Linked'
            AND ("RuleVersion" LIKE 'legacy-env-import-%' OR "CreatedAt" < 639316800000000000);
        """);

    protected override void Down(MigrationBuilder migrationBuilder) { }
}
