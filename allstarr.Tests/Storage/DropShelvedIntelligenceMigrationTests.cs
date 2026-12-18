using allstarr.Core.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Tests;

public sealed class DropShelvedIntelligenceMigrationTests
{
    private const string Previous = "20261214070000_LibraryBetterCopies";
    private const string Target = "20261217020000_DropShelvedIntelligence";

    private static readonly string[] Dropped =
    [
        "generated_set_entries", "generated_sets", "listening_profiles", "listening_signals",
        "recommendation_candidates", "recommendation_feedback", "recommendation_runs"
    ];

    [Fact]
    public async Task UpgradeDropsTheShelvedTablesAndRecommendationSchedulesButKeepsOtherSchedules()
    {
        await using var database = await SqliteTestDatabase.CreateAsync(useTemplate: false);
        await using var db = new AllstarrDbContext(database.Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Previous);
        await db.Database.OpenConnectionAsync();
        var listener = Guid.CreateVersion7();
        db.Users.Add(new() { Id = listener, BackendType = "jellyfin", BackendInstanceId = "fixture", BackendPrincipalId = "listener", Enabled = true });
        await db.SaveChangesAsync();
        await InsertScheduleAsync("recommendation.generate", listener);
        await InsertScheduleAsync("playlist.materialize", listener);
        await ExecuteAsync($"""
            INSERT INTO listening_profiles ("Id","OwnerUserId","Protocol","BackendInstanceId","ProfileJson","WindowStart","WindowEnd","CreatedAt")
            VALUES ('{Guid.CreateVersion7().ToString().ToUpperInvariant()}','{listener.ToString().ToUpperInvariant()}','jellyfin','fixture','[]',0,0,0)
            """);
        Assert.Equal(Dropped, await TablesAsync());

        await migrator.MigrateAsync(Target);

        Assert.Empty(await TablesAsync());
        Assert.Equal(["playlist.materialize"], await db.JobSchedules.AsNoTracking().Select(item => item.JobType).ToArrayAsync());

        await migrator.MigrateAsync(Previous);

        Assert.Equal(Dropped, await TablesAsync());

        async Task<string[]> TablesAsync()
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = $"SELECT name FROM sqlite_master WHERE type = 'table' AND name IN ({string.Join(',', Dropped.Select(name => $"'{name}'"))}) ORDER BY name";
            var names = new List<string>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) names.Add(reader.GetString(0));
            return names.ToArray();
        }

        async Task ExecuteAsync(string sql)
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }

        async Task InsertScheduleAsync(string jobType, Guid owner)
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = """
                INSERT INTO job_schedules ("Id","OwnerUserId","JobType","CronExpression","TimeZoneId","OverlapPolicy","MisfirePolicy",
                    "RetryPolicyJson","PayloadTemplateJson","Enabled","CreatedAt","UpdatedAt","Revision","ConsecutiveFailures")
                VALUES ($id,$owner,$type,'0 * * * *','UTC','Skip','RunOnce','{}','{}',1,0,0,1,0)
                """;
            command.Parameters.Add(new SqliteParameter("$id", Guid.CreateVersion7().ToString().ToUpperInvariant()));
            command.Parameters.Add(new SqliteParameter("$owner", owner.ToString().ToUpperInvariant()));
            command.Parameters.Add(new SqliteParameter("$type", jobType));
            await command.ExecuteNonQueryAsync();
        }
    }
}
