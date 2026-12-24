using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Extensions can update themselves; the ones already installed start with it off. Their daily check is a household
// schedule, so the schedule guard lets its job type in without a listener.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261224220000_ExtensionAutomaticUpdates")]
public class ExtensionAutomaticUpdates : ExtensionGoingBack
{
    // The check for new versions of Allstarr is named here too, so the guard is right whichever of the two came first.
    private const string Before = "'storage.backup','lyrics.refresh','recording.musicbrainz.discover','wanted.keep-queued'," +
        "'library.better-copies.weekly','app.new-version.check'";
    private const string Daily = "'extension.update.check'";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>("UpdatesItself", "extension_packages", type: "INTEGER", nullable: false, defaultValue: false);
        migrationBuilder.AddColumn<bool>("HeldVersionFailed", "extension_packages", type: "INTEGER", nullable: false, defaultValue: false);
        ReplaceGuards(migrationBuilder, $"{Before},{Daily}");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql($"""DELETE FROM job_schedules WHERE "JobType" IN ({Daily});""");
        ReplaceGuards(migrationBuilder, Before);
        migrationBuilder.Sql("""ALTER TABLE extension_packages DROP COLUMN "HeldVersionFailed";""");
        migrationBuilder.Sql("""ALTER TABLE extension_packages DROP COLUMN "UpdatesItself";""");
    }

    private static void ReplaceGuards(MigrationBuilder migrationBuilder, string types) => migrationBuilder.Sql($"""
        DROP TRIGGER TR_backup_schedule_owner_insert;
        DROP TRIGGER TR_backup_schedule_owner_update;
        CREATE TRIGGER TR_backup_schedule_owner_insert BEFORE INSERT ON job_schedules
        WHEN (NEW."JobType" IN ({types}) AND NEW."OwnerUserId" IS NOT NULL)
            OR (NEW."JobType" NOT IN ({types}) AND NEW."OwnerUserId" IS NULL)
        BEGIN SELECT RAISE(ABORT,'schedule_owner_invalid'); END;
        CREATE TRIGGER TR_backup_schedule_owner_update BEFORE UPDATE OF "OwnerUserId","JobType" ON job_schedules
        WHEN (NEW."JobType" IN ({types}) AND NEW."OwnerUserId" IS NOT NULL)
            OR (NEW."JobType" NOT IN ({types}) AND NEW."OwnerUserId" IS NULL)
        BEGIN SELECT RAISE(ABORT,'schedule_owner_invalid'); END;
        """);

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        modelBuilder.Entity("allstarr.Core.Storage.ExtensionPackageRecord", b =>
        {
            b.Property<bool>("HeldVersionFailed").HasColumnType("INTEGER");
            b.Property<bool>("UpdatesItself").HasColumnType("INTEGER");
        });
    }
}
