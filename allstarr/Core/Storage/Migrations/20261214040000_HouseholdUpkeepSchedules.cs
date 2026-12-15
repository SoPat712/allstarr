using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// A schedule without a listener is allowed only for the household job types named here. The hourly MusicBrainz lookup
// discovery and the hourly wanted-song retry check moved from background loops to schedules of that kind, so the guard
// lets their two job types in; every other schedule still needs its listener.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261214040000_HouseholdUpkeepSchedules")]
public class HouseholdUpkeepSchedules : ProviderIdentityHashIndex
{
    private const string Before = "'storage.backup','lyrics.refresh'";
    private const string Upkeep = "'recording.musicbrainz.discover','wanted.keep-queued'";

    protected override void Up(MigrationBuilder migrationBuilder) => ReplaceGuards(migrationBuilder, $"{Before},{Upkeep}");

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql($"""DELETE FROM job_schedules WHERE "JobType" IN ({Upkeep});""");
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
