using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// A library song a lyrics source calls an instrumental is remembered as one, so it leaves the list of songs without
// lyrics. Songs start without it and get it when somebody looks for their lyrics.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261231010000_LibraryInstrumentals")]
public class LibraryInstrumentals : RemoveBetterCopies
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<bool>("IsInstrumental", "library_tracks", type: "INTEGER", nullable: false, defaultValue: false);

    // SQLite drops plain columns in place; EF's DropColumn would rebuild the table and lose indexes made in SQL.
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""ALTER TABLE library_tracks DROP COLUMN "IsInstrumental";""");

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        modelBuilder.Entity("allstarr.Core.Storage.LibraryTrackRecord", b => b.Property<bool>("IsInstrumental").HasColumnType("INTEGER"));
    }
}
