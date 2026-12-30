using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Core.Storage.Migrations;

// Proposing better copies of library songs is gone. The table of proposals stays: it says which held originals belong to a
// swap somebody approved.
[DbContext(typeof(AllstarrDbContext))]
[Migration("20261231000000_RemoveBetterCopies")]
public class RemoveBetterCopies : RemoveSharedProviderHearts
{
    // Nothing runs these jobs any more, so one still waiting would wait forever.
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DELETE FROM job_schedules WHERE "JobType" = 'library.better-copies.weekly';
        UPDATE durable_jobs SET "State" = 'Cancelled', "CompletedAt" = "UpdatedAt", "CancellationRequestedAt" = "UpdatedAt",
            "Revision" = "Revision" + 1
        WHERE "Type" IN ('library.better-copies.weekly', 'library.better-copies.scan', 'library.better-copies.replace')
            AND "State" IN ('Pending', 'Running', 'RetryScheduled');
        """);

    protected override void Down(MigrationBuilder migrationBuilder) { }

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        base.BuildTargetModel(modelBuilder);
        modelBuilder.Ignore("allstarr.Core.Storage.LibraryBetterCopyRecord");
    }
}
