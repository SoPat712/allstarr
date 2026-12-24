using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Library songs keep whether the media server holds lyrics for them, so the songs without any can be listed without
// asking the media server about each song. The column starts empty and fills with the next library scan.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261224190000_LibraryTrackLyrics")]
public class LibraryTrackLyrics : LibraryFileCodes
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<bool>("HasLyrics", "library_tracks", type: "INTEGER", nullable: true);

    // SQLite drops plain columns in place; EF's DropColumn would rebuild the table and lose indexes made in SQL.
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""ALTER TABLE library_tracks DROP COLUMN "HasLyrics";""");

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        modelBuilder.Entity("allstarr.Core.Storage.LibraryTrackRecord", b => b.Property<bool?>("HasLyrics").HasColumnType("INTEGER"));
    }
}
