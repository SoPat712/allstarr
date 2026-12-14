using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Library songs keep their genres, release year and the time the media server added them, so smart playlist rules can
// ask for them without asking the media server about each song. The columns are added in place. A song's added time
// starts as the time the scan already stored for it, which the media server reports as its creation date; genres and
// year arrive with the next library scan.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261214010000_LibraryTrackFacts")]
public class LibraryTrackFacts : ScheduleFailures
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>("Genres", "library_tracks", type: "TEXT", maxLength: 1000, nullable: true);
        migrationBuilder.AddColumn<int>("Year", "library_tracks", type: "INTEGER", nullable: true);
        migrationBuilder.AddColumn<long>("AddedAt", "library_tracks", type: "INTEGER", nullable: true);
        migrationBuilder.Sql("UPDATE \"library_tracks\" SET \"AddedAt\" = \"SourceModifiedAt\";");
    }

    // SQLite drops plain columns in place; EF's DropColumn would rebuild the table and lose indexes made in SQL.
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""ALTER TABLE library_tracks DROP COLUMN "AddedAt";""");
        migrationBuilder.Sql("""ALTER TABLE library_tracks DROP COLUMN "Year";""");
        migrationBuilder.Sql("""ALTER TABLE library_tracks DROP COLUMN "Genres";""");
    }

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        modelBuilder.Entity("allstarr.Core.Storage.LibraryTrackRecord", b =>
        {
            b.Property<string>("Genres").HasMaxLength(1000).HasColumnType("TEXT");
            b.Property<int?>("Year").HasColumnType("INTEGER");
            b.Property<long?>("AddedAt").HasColumnType("INTEGER");
        });
    }
}
