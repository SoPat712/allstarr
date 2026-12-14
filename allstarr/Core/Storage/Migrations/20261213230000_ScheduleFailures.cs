using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// A schedule whose occurrence can't start records why and backs off, instead of stopping every other schedule.
// Nullable and zero-default columns are added in place; existing schedules start with no failure.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261213230000_ScheduleFailures")]
public class ScheduleFailures : ReleaseFormerHealthListeners
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>("LastFailureCode", "job_schedules", type: "TEXT", maxLength: 64, nullable: true);
        migrationBuilder.AddColumn<long>("LastFailureAt", "job_schedules", type: "INTEGER", nullable: true);
        migrationBuilder.AddColumn<int>("ConsecutiveFailures", "job_schedules", type: "INTEGER", nullable: false, defaultValue: 0);
    }

    // SQLite drops plain columns in place. EF's DropColumn rebuilds the table instead, which would lose the indexes earlier
    // migrations created in SQL (the lyrics schedule's, for one).
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""ALTER TABLE job_schedules DROP COLUMN "ConsecutiveFailures";""");
        migrationBuilder.Sql("""ALTER TABLE job_schedules DROP COLUMN "LastFailureAt";""");
        migrationBuilder.Sql("""ALTER TABLE job_schedules DROP COLUMN "LastFailureCode";""");
    }

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        modelBuilder.Entity("allstarr.Core.Storage.JobScheduleRecord", b =>
        {
            b.Property<int>("ConsecutiveFailures").HasColumnType("INTEGER");
            b.Property<long?>("LastFailureAt").HasColumnType("INTEGER");
            b.Property<string>("LastFailureCode").HasMaxLength(64).HasColumnType("TEXT");
        });
    }
}
