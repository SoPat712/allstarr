using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// The package an update replaced can be kept to go back to, and a version somebody went back from is held. Packages that
// were already replaced stay as they are: their files are gone.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261224210000_ExtensionGoingBack")]
public class ExtensionGoingBack : NewVersionSchedule
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>("KeptAt", "extension_packages", type: "INTEGER", nullable: true);
        migrationBuilder.AddColumn<string>("HeldVersion", "extension_packages", type: "TEXT", maxLength: 100, nullable: true);
    }

    // SQLite drops plain columns in place; EF's DropColumn would rebuild the table.
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""ALTER TABLE extension_packages DROP COLUMN "HeldVersion";""");
        migrationBuilder.Sql("""ALTER TABLE extension_packages DROP COLUMN "KeptAt";""");
    }

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        modelBuilder.Entity("allstarr.Core.Storage.ExtensionPackageRecord", b =>
        {
            b.Property<string>("HeldVersion").HasMaxLength(100).HasColumnType("TEXT");
            b.Property<long?>("KeptAt").HasColumnType("INTEGER");
        });
    }
}
