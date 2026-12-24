using allstarr.Core.Jobs;
using allstarr.Core.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Tests;

public sealed class NewVersionScheduleMigrationTests
{
    private const string Previous = "20261221210000_LibraryFileChecks";
    private const string Migration = "20261224200000_NewVersionSchedule";

    [Fact]
    public async Task TheDailyCheckNeedsNoListenerAfterTheUpgradeAndGoingBackRemovesItsSchedule()
    {
        await using var database = await SqliteTestDatabase.CreateAsync(useTemplate: false);
        await using var db = new AllstarrDbContext(database.Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Previous);
        await db.Database.OpenConnectionAsync();
        await InsertAsync(UpkeepSchedules.WantedSongsJobType);
        await RefusedAsync(UpkeepSchedules.NewVersionJobType);

        await migrator.MigrateAsync(Migration);

        await InsertAsync(UpkeepSchedules.NewVersionJobType);
        await RefusedAsync("playlist.materialize");
        Assert.Equal(2, await db.JobSchedules.CountAsync());

        await migrator.MigrateAsync(Previous);

        Assert.Equal([UpkeepSchedules.WantedSongsJobType], await db.JobSchedules.Select(item => item.JobType).ToArrayAsync());
        await RefusedAsync(UpkeepSchedules.NewVersionJobType);

        async Task RefusedAsync(string jobType) =>
            Assert.Contains("schedule_owner_invalid", (await Assert.ThrowsAsync<SqliteException>(() => InsertAsync(jobType))).Message);

        async Task InsertAsync(string jobType)
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = """
                INSERT INTO job_schedules ("Id","OwnerUserId","JobType","CronExpression","TimeZoneId","OverlapPolicy","MisfirePolicy",
                    "RetryPolicyJson","PayloadTemplateJson","Enabled","CreatedAt","UpdatedAt","Revision","ConsecutiveFailures")
                VALUES ($id,NULL,$type,'0 * * * *','UTC','Skip','RunOnce','{}','{}',1,0,0,1,0)
                """;
            command.Parameters.Add(new SqliteParameter("$id", Guid.CreateVersion7().ToString().ToUpperInvariant()));
            command.Parameters.Add(new SqliteParameter("$type", jobType));
            await command.ExecuteNonQueryAsync();
        }
    }
}
