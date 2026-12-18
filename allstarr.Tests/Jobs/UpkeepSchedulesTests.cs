using allstarr.Core.Configuration;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace allstarr.Tests;

public sealed class UpkeepSchedulesTests : IAsyncLifetime
{
    private SqliteTestDatabase _database = null!;
    private Factory _factory = null!;
    private readonly TestClock _clock = new() { UtcNow = new(2026, 11, 6, 2, 10, 0, TimeSpan.Zero) };

    public async Task InitializeAsync()
    {
        _database = await SqliteTestDatabase.CreateAsync();
        _factory = new(_database.Options);
    }

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [Fact]
    public async Task EnsureCreatesAnHourlyHouseholdScheduleForEachRegisteredTaskOnly()
    {
        var schedules = new UpkeepSchedules([new FakeTask(UpkeepSchedules.RecordingDiscoveryJobType)], _factory, _clock);

        await schedules.EnsureAsync();
        await schedules.EnsureAsync();

        await using var db = await _factory.CreateDbContextAsync();
        var schedule = await db.JobSchedules.SingleAsync();
        var definition = UpkeepSchedules.Describe(UpkeepSchedules.RecordingDiscoveryJobType)!;
        Assert.Equal(definition.ScheduleId, schedule.Id);
        Assert.Equal(UpkeepSchedules.RecordingDiscoveryJobType, schedule.JobType);
        Assert.Null(schedule.OwnerUserId);
        Assert.True(schedule.Enabled);
        Assert.Equal("0 * * * *", schedule.CronExpression);
        Assert.Equal("UTC", schedule.TimeZoneId);
        Assert.Equal(ScheduleOverlapPolicy.Skip, schedule.OverlapPolicy);
        Assert.Equal(ScheduleMisfirePolicy.RunOnce, schedule.MisfirePolicy);
        // The first run is due at once; the unchanged row isn't rewritten by later checks.
        Assert.Equal(_clock.UtcNow, schedule.NextRunAt);
        Assert.Equal(1, schedule.Revision);
        Assert.True(schedules.Owns(schedule));
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task EnsureTurnsAPausedOrEditedScheduleBackToItsBuiltInCadence()
    {
        var schedules = new UpkeepSchedules([new FakeTask(UpkeepSchedules.WantedSongsJobType)], _factory, _clock);
        await schedules.EnsureAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var row = await db.JobSchedules.SingleAsync();
            row.Enabled = false;
            row.CronExpression = "0 0 1 1 *";
            await db.SaveChangesAsync();
        }

        await schedules.EnsureAsync();

        await using var verify = await _factory.CreateDbContextAsync();
        var schedule = await verify.JobSchedules.SingleAsync();
        Assert.True(schedule.Enabled);
        Assert.Equal("30 * * * *", schedule.CronExpression);
        Assert.Equal(new DateTimeOffset(2026, 11, 6, 2, 30, 0, TimeSpan.Zero), schedule.NextRunAt);
    }

    [Fact]
    public async Task EnsurePausesTheBuiltInScheduleOfATaskNoLongerRegisteredAndResumesItWhenItIs()
    {
        var both = new UpkeepSchedules([new FakeTask(UpkeepSchedules.WantedSongsJobType),
            new FakeTask(UpkeepSchedules.BetterCopiesJobType)], _factory, _clock);
        await both.EnsureAsync();
        var frozen = UpkeepSchedules.Describe(UpkeepSchedules.BetterCopiesJobType)!.ScheduleId;

        await new UpkeepSchedules([new FakeTask(UpkeepSchedules.WantedSongsJobType)], _factory, _clock).EnsureAsync();

        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.False((await db.JobSchedules.SingleAsync(item => item.Id == frozen)).Enabled);
            Assert.True((await db.JobSchedules.SingleAsync(item => item.JobType == UpkeepSchedules.WantedSongsJobType)).Enabled);
        }

        await both.EnsureAsync();

        await using var verify = await _factory.CreateDbContextAsync();
        var resumed = await verify.JobSchedules.SingleAsync(item => item.Id == frozen);
        Assert.True(resumed.Enabled);
        Assert.Equal(new DateTimeOffset(2026, 11, 8, 6, 15, 0, TimeSpan.Zero), resumed.NextRunAt);
    }

    [Fact]
    public async Task ADueScheduleQueuesAHouseholdJobAndItsHandlerRunsTheWorkHourly()
    {
        var task = new FakeTask(UpkeepSchedules.RecordingDiscoveryJobType);
        var queue = Queue();
        var engine = Engine(queue, task);

        Assert.Equal(1, (await engine.TickAsync()).Enqueued);
        Assert.Equal(0, (await engine.TickAsync()).Enqueued);

        var claim = await queue.ClaimNextAsync("upkeep-test", [task.JobType]);
        Assert.NotNull(claim);
        Assert.Null(claim!.OwnerUserId);
        Assert.Null(claim.ProviderAccountId);
        Assert.True((await queue.ReauthorizeAsync(claim)).Authorized);
        var completion = await Handler(task).ExecuteAsync(new(claim, Mock.Of<IServiceProvider>()), default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, completion.Kind);
        Assert.Equal(1, task.Runs);
        await queue.CompleteAsync(claim, completion);

        await using (var db = await _factory.CreateDbContextAsync())
            Assert.Equal(new DateTimeOffset(2026, 11, 6, 3, 0, 0, TimeSpan.Zero), (await db.JobSchedules.SingleAsync()).NextRunAt);
        _clock.UtcNow = new(2026, 11, 6, 2, 59, 0, TimeSpan.Zero);
        Assert.Equal(0, (await engine.TickAsync()).Enqueued);
        _clock.UtcNow = new(2026, 11, 6, 3, 0, 0, TimeSpan.Zero);
        Assert.Equal(1, (await engine.TickAsync()).Enqueued);
    }

    [Fact]
    public async Task AFailedRunIsRecordedOnItsJobAndNeitherStopsTheOtherScheduleNorItsOwnNextRun()
    {
        var failing = new FakeTask(UpkeepSchedules.RecordingDiscoveryJobType) { Error = new InvalidOperationException("fixture-private-detail") };
        var healthy = new FakeTask(UpkeepSchedules.WantedSongsJobType);
        var queue = Queue();
        var engine = Engine(queue, failing, healthy);
        Assert.Equal(2, (await engine.TickAsync()).Enqueued);

        var failedClaim = await queue.ClaimNextAsync("upkeep-test", [failing.JobType]);
        var failure = await Handler(failing).ExecuteAsync(new(failedClaim!, Mock.Of<IServiceProvider>()), default);
        Assert.Equal(DurableJobCompletionKind.Failed, failure.Kind);
        Assert.Equal("upkeep_failed", failure.ErrorCode);
        await queue.CompleteAsync(failedClaim!, failure);
        var healthyClaim = await queue.ClaimNextAsync("upkeep-test", [healthy.JobType]);
        await queue.CompleteAsync(healthyClaim!, await Handler(healthy).ExecuteAsync(new(healthyClaim!, Mock.Of<IServiceProvider>()), default));
        Assert.Equal(1, healthy.Runs);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var job = await db.Jobs.SingleAsync(item => item.Type == failing.JobType);
            Assert.Equal(DurableJobState.Failed, job.State);
            Assert.Equal("upkeep_failed", job.LastErrorCode);
            Assert.Equal("Recording identity backfill could not run (InvalidOperationException). It runs again at its next scheduled time.",
                job.LastErrorMessage);
            Assert.DoesNotContain("fixture-private-detail", job.LastErrorMessage);
            Assert.Equal(DurableJobState.Succeeded, (await db.Jobs.SingleAsync(item => item.Type == healthy.JobType)).State);
        }

        // The failed run doesn't hold its schedule back: both are queued again at their next times.
        _clock.UtcNow = new(2026, 11, 6, 3, 30, 0, TimeSpan.Zero);
        Assert.Equal(2, (await engine.TickAsync()).Enqueued);
    }

    [Fact]
    public async Task AScheduleRowForATaskThisDeploymentDoesNotRunFailsAloneWithAReason()
    {
        var task = new FakeTask(UpkeepSchedules.RecordingDiscoveryJobType);
        var stray = Guid.CreateVersion7();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.JobSchedules.Add(new()
            {
                Id = stray,
                JobType = UpkeepSchedules.WantedSongsJobType,
                CronExpression = "30 * * * *",
                TimeZoneId = "UTC",
                NextRunAt = _clock.UtcNow,
                Enabled = true,
                CreatedAt = _clock.UtcNow,
                UpdatedAt = _clock.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var result = await Engine(Queue(), task).TickAsync();

        Assert.Equal((1, 1), (result.Enqueued, result.Failed));
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(ScheduleFailureCodes.Invalid, (await verify.JobSchedules.SingleAsync(item => item.Id == stray)).LastFailureCode);
        Assert.Equal(task.JobType, (await verify.Jobs.SingleAsync()).Type);
    }

    private DurableScheduleEngine Engine(DurableJobQueue queue, params IUpkeepTask[] tasks) =>
        new(_factory, queue, _clock, upkeep: new UpkeepSchedules(tasks, _factory, _clock));

    private static UpkeepJobHandler Handler(IUpkeepTask task) => new(task, NullLogger<UpkeepJobHandler>.Instance);

    private DurableJobQueue Queue()
    {
        var options = new DurableJobOptions();
        return new(_factory, options, new JobPayloadPolicy(options), _clock, new DurableJobContextAuthorizer(_factory));
    }

    private sealed class FakeTask(string jobType) : IUpkeepTask
    {
        public string JobType => jobType;
        public int Runs { get; private set; }
        public Exception? Error { get; init; }

        public Task RunAsync(CancellationToken cancellationToken)
        {
            Runs++;
            return Error == null ? Task.CompletedTask : Task.FromException(Error);
        }
    }

    private sealed class Factory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new AllstarrDbContext(options));
    }

    private sealed class TestClock : IPlatformClock
    {
        public DateTimeOffset UtcNow { get; set; }
    }
}
