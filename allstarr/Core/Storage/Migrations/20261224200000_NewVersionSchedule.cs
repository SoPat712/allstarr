using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// The daily check for a new version of Allstarr is a household schedule, so the schedule guard lets its job type in
// without a listener.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261224200000_NewVersionSchedule")]
public class NewVersionSchedule : LibraryTrackLyrics
{
    private const string Before =
        "'storage.backup','lyrics.refresh','recording.musicbrainz.discover','wanted.keep-queued','library.better-copies.weekly'";
    private const string Daily = "'app.new-version.check'";

    protected override void Up(MigrationBuilder migrationBuilder) => ReplaceGuards(migrationBuilder, $"{Before},{Daily}");

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql($"""DELETE FROM job_schedules WHERE "JobType" IN ({Daily});""");
        ReplaceGuards(migrationBuilder, Before);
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
}
