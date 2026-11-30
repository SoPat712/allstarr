using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Each synced playlist entry remembers when the service says it joined the playlist, so apps can order by it.
// A nullable column is added in place; existing entries stay unknown until their playlist syncs again.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261130010000_PlaylistEntryAddedAt")]
public class PlaylistEntryAddedAt : MatchReviewRevisionIndexes
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<long>("SourceAddedAt", "playlist_source_entries", type: "INTEGER", nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn("SourceAddedAt", "playlist_source_entries");

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        modelBuilder.Entity("allstarr.Core.Storage.PlaylistSourceEntryRecord", b =>
            b.Property<long?>("SourceAddedAt").HasColumnType("INTEGER"));
    }
}
