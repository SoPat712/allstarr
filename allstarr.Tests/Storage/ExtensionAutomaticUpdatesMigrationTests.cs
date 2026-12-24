using allstarr.Core.Jobs;
using allstarr.Core.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Tests;

public sealed class ExtensionAutomaticUpdatesMigrationTests
{
    private const string Before = "20261224210000_ExtensionGoingBack";
    private const string Added = "20261224220000_ExtensionAutomaticUpdates";

    [Fact]
    public async Task InstalledExtensionsDoNotUpdateThemselvesAndTheDailyCheckNeedsNoListener()
    {
        await using var database = await SqliteTestDatabase.CreateAsync(useTemplate: false);
        await using var db = new AllstarrDbContext(database.Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Before);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO extension_packages ("Id","ExtensionId","DisplayName","Version","SdkVersion","Sha256","ContentSha256",
                "PackagePath","ManifestJson","State","HeldVersion","StagedAt","Revision")
            VALUES ({Guid.CreateVersion7()},'fixture','Fixture','1.0.0','1',{new string('a', 64)},{new string('b', 64)},
                'extensions/fixture',{"{}"},'Active','2.0.0',1,3);
            """);
        await Assert.ThrowsAsync<SqliteException>(() => AddScheduleAsync(db));

        await migrator.MigrateAsync(Added);

        // Read as text, not through today's model: later versions may add columns to this table.
        Assert.Equal("0 0 2.0.0 3", await db.Database.SqlQueryRaw<string>("""
            SELECT "UpdatesItself" || ' ' || "HeldVersionFailed" || ' ' || "HeldVersion" || ' ' || "Revision" AS Value FROM extension_packages
            """).SingleAsync());
        await AddScheduleAsync(db);
        await Assert.ThrowsAsync<SqliteException>(() => AddScheduleAsync(db, "playlist.sync"));

        await migrator.MigrateAsync(Before);

        var columns = await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('extension_packages')").ToArrayAsync();
        Assert.DoesNotContain("UpdatesItself", columns);
        Assert.DoesNotContain("HeldVersionFailed", columns);
        Assert.Contains("HeldVersion", columns);
        Assert.Equal(0, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM job_schedules").SingleAsync());
        await Assert.ThrowsAsync<SqliteException>(() => AddScheduleAsync(db));
    }

    private static Task AddScheduleAsync(AllstarrDbContext db, string type = UpkeepSchedules.ExtensionUpdatesJobType) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO job_schedules ("Id","JobType","CronExpression","TimeZoneId","OverlapPolicy","MisfirePolicy",
                "RetryPolicyJson","PayloadTemplateJson","Enabled","CreatedAt","UpdatedAt","Revision","ConsecutiveFailures")
            VALUES ({Guid.CreateVersion7()},{type},'40 5 * * *','UTC','Skip','RunOnce',{"{}"},{"{}"},1,0,0,1,0);
            """);
}
