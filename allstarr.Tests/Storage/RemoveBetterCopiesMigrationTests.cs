using allstarr.Core.Jobs;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

[Trait("Lane", "ReleaseCritical")]
public sealed class RemoveBetterCopiesMigrationTests
{
    private const string Before = "20261230220000_RemoveSharedProviderHearts";
    private const string Scan = "library.better-copies.scan", Replace = "library.better-copies.replace", Weekly = "library.better-copies.weekly";

    [Fact]
    public async Task WaitingScansAndSwapsEndAndWhatPeopleDecidedStays()
    {
        await using var database = await SqliteTestDatabase.CreateAtAsync(Before);
        await using var db = new AllstarrDbContext(database.Options);
        var administrator = Guid.NewGuid();
        await SqliteTestDatabase.InsertHistoricalUserAsync(db, TestRows.User(administrator, "administrator", "Administrator"));
        db.JobSchedules.AddRange(Schedule(Weekly), Schedule(UpkeepSchedules.WantedSongsJobType));
        db.Jobs.AddRange(Job(null, Weekly, DurableJobState.Pending), Job(administrator, Scan, DurableJobState.Running),
            Job(administrator, Replace, DurableJobState.RetryScheduled), Job(administrator, "fixture.other", DurableJobState.Pending),
            Job(administrator, Replace, DurableJobState.Succeeded));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO library_better_copies ("Id","Protocol","BackendInstanceId","LibraryTrackId","BackendItemId","BackendLibraryId","Title","Artist","FilePath","CurrentFormat","ProposedProviderId","ProposedExternalId","ProposedCodec","QualityRank","Reason","EvidenceJson","Replaceable","State","QuarantineId","CreatedAt","UpdatedAt","Revision")
            VALUES ({Guid.NewGuid()},'jellyfin','home',{Guid.NewGuid()},'song','music','Song','Artist','/music/song.mp3','mp3','deezer','42','flac',1,'lossless','[]',1,'replaced',{Guid.NewGuid()},1,1,1);
            """);

        await db.Database.MigrateAsync();

        Assert.Equal(UpkeepSchedules.WantedSongsJobType, (await db.JobSchedules.SingleAsync()).JobType);
        var jobs = await db.Jobs.ToDictionaryAsync(job => job.IdempotencyKey);
        foreach (var ended in new[] { $"{Weekly}:Pending", $"{Scan}:Running", $"{Replace}:RetryScheduled" })
        {
            Assert.Equal(DurableJobState.Cancelled, jobs[ended].State);
            Assert.NotNull(jobs[ended].CompletedAt);
        }
        Assert.Equal(DurableJobState.Succeeded, jobs[$"{Replace}:Succeeded"].State);
        Assert.Equal(DurableJobState.Pending, jobs["fixture.other:Pending"].State);
        Assert.Equal(1, await db.Database.SqlQueryRaw<int>("SELECT count(*) AS Value FROM library_better_copies").SingleAsync());
    }

    private static JobScheduleRecord Schedule(string type) => new()
    {
        Id = Guid.NewGuid(),
        JobType = type,
        CronExpression = "15 6 * * 0",
        TimeZoneId = "UTC",
        Enabled = true
    };

    private static DurableJobRecord Job(Guid? owner, string type, DurableJobState state) => new()
    {
        Id = Guid.NewGuid(),
        OwnerUserId = owner,
        ScopeKey = "fixture",
        Type = type,
        IdempotencyKey = $"{type}:{state}",
        State = state
    };
}
