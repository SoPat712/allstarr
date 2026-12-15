using allstarr.Core.Jobs;
using allstarr.Core.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Tests;

public sealed class HouseholdUpkeepSchedulesMigrationTests
{
    private const string Previous = "20261214030000_ProviderIdentityHashIndex";

    [Fact]
    public async Task HousekeepingSchedulesNeedNoListenerAfterTheUpgradeAndEveryOtherScheduleStillDoes()
    {
        await using var database = await SqliteTestDatabase.CreateAsync(useTemplate: false);
        await using var db = new AllstarrDbContext(database.Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Previous);
        await db.Database.OpenConnectionAsync();
        var listener = Guid.CreateVersion7();
        db.Users.Add(new() { Id = listener, BackendType = "jellyfin", BackendInstanceId = "fixture", BackendPrincipalId = "listener", Enabled = true });
        await db.SaveChangesAsync();
        Assert.Equal("schedule_owner_invalid", (await Assert.ThrowsAsync<SqliteException>(() =>
            InsertAsync(UpkeepSchedules.RecordingDiscoveryJobType, null))).Message.Split('\'')[1]);

        await migrator.MigrateAsync();

        // The guard names the same job types the code schedules without a listener.
        foreach (var definition in UpkeepSchedules.All) await InsertAsync(definition.JobType, null);
        Assert.Contains("schedule_owner_invalid", (await Assert.ThrowsAsync<SqliteException>(() =>
            InsertAsync(UpkeepSchedules.WantedSongsJobType, listener))).Message);
        Assert.Contains("schedule_owner_invalid", (await Assert.ThrowsAsync<SqliteException>(() =>
            InsertAsync("playlist.materialize", null))).Message);
        await InsertAsync("playlist.materialize", listener);

        await migrator.MigrateAsync(Previous);

        Assert.Equal(["playlist.materialize"], await db.JobSchedules.AsNoTracking().Select(item => item.JobType).ToArrayAsync());
        Assert.Contains("schedule_owner_invalid", (await Assert.ThrowsAsync<SqliteException>(() =>
            InsertAsync(UpkeepSchedules.RecordingDiscoveryJobType, null))).Message);

        async Task InsertAsync(string jobType, Guid? owner)
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = """
                INSERT INTO job_schedules ("Id","OwnerUserId","JobType","CronExpression","TimeZoneId","OverlapPolicy","MisfirePolicy",
                    "RetryPolicyJson","PayloadTemplateJson","Enabled","CreatedAt","UpdatedAt","Revision","ConsecutiveFailures")
                VALUES ($id,$owner,$type,'0 * * * *','UTC','Skip','RunOnce','{}','{}',1,0,0,1,0)
                """;
            command.Parameters.Add(new SqliteParameter("$id", Guid.CreateVersion7().ToString().ToUpperInvariant()));
            command.Parameters.Add(new SqliteParameter("$owner", (object?)owner?.ToString().ToUpperInvariant() ?? DBNull.Value));
            command.Parameters.Add(new SqliteParameter("$type", jobType));
            await command.ExecuteNonQueryAsync();
        }
    }
}
