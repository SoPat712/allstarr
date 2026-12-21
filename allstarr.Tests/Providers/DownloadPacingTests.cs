using allstarr.Core.Downloads;
using allstarr.Core.Operations;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed class DownloadPacingTests : IAsyncLifetime
{
    private static readonly Guid Account = Guid.Parse("0f0c3c8e-49a1-4f52-9a7e-1d2f5b6c7a01");
    private static readonly Guid OtherAccount = Guid.Parse("0f0c3c8e-49a1-4f52-9a7e-1d2f5b6c7a02");
    private SqliteTestDatabase database = null!;
    private Factory factory = null!;
    private readonly Clock clock = new(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));

    public async Task InitializeAsync()
    {
        database = await SqliteTestDatabase.CreateAsync();
        factory = new Factory(database.Options);
    }

    public async Task DisposeAsync() => await database.DisposeAsync();

    [Fact]
    public async Task ASecondDownloadOnTheSameAccountWaitsForTheGapAndKeepsItsTurnAcrossARestart()
    {
        var pacing = Pacing("""{"qobuz":{"gapSeconds":30,"dailyLimit":0}}""");
        var first = await pacing.ClaimAsync("qobuz", Account, Guid.NewGuid(), default);
        var waitingJob = Guid.NewGuid();
        var second = await pacing.ClaimAsync("qobuz", Account, waitingJob, default);

        Assert.True(first.Admitted);
        Assert.Equal(clock.UtcNow.AddSeconds(30), second.WaitUntil);

        // A new process reads the same turn from storage.
        var restarted = Pacing("""{"qobuz":{"gapSeconds":30,"dailyLimit":0}}""");
        clock.UtcNow = clock.UtcNow.AddSeconds(10);
        Assert.Equal(second.WaitUntil, (await restarted.ClaimAsync("qobuz", Account, waitingJob, default)).WaitUntil);
        clock.UtcNow = clock.UtcNow.AddSeconds(20);
        Assert.True((await restarted.ClaimAsync("qobuz", Account, waitingJob, default)).Admitted);
    }

    [Fact]
    public async Task WaitingDownloadsTakeTurnsInTheOrderTheyAsked()
    {
        var pacing = Pacing("""{"deezer":{"gapSeconds":60,"dailyLimit":0}}""");
        await pacing.ClaimAsync("deezer", Account, Guid.NewGuid(), default);
        var early = Guid.NewGuid();
        var late = Guid.NewGuid();
        var earlyTurn = await pacing.ClaimAsync("deezer", Account, early, default);
        var lateTurn = await pacing.ClaimAsync("deezer", Account, late, default);

        Assert.Equal(clock.UtcNow.AddSeconds(60), earlyTurn.WaitUntil);
        Assert.Equal(clock.UtcNow.AddSeconds(120), lateTurn.WaitUntil);
        clock.UtcNow = clock.UtcNow.AddSeconds(60);
        // The later download cannot jump the queue while the earlier one's turn is due.
        Assert.False((await pacing.ClaimAsync("deezer", Account, late, default)).Admitted);
        Assert.True((await pacing.ClaimAsync("deezer", Account, early, default)).Admitted);
    }

    [Fact]
    public async Task TheDailyCeilingHoldsTheNextStartUntilTheOldestStartOfTheDayIsADayOld()
    {
        var pacing = Pacing("""{"qobuz":{"gapSeconds":0,"dailyLimit":2}}""");
        var started = clock.UtcNow;
        Assert.True((await pacing.ClaimAsync("qobuz", Account, Guid.NewGuid(), default)).Admitted);
        clock.UtcNow = clock.UtcNow.AddHours(1);
        Assert.True((await pacing.ClaimAsync("qobuz", Account, Guid.NewGuid(), default)).Admitted);

        var third = await pacing.ClaimAsync("qobuz", Account, Guid.NewGuid(), default);

        Assert.Equal(started.AddDays(1), third.WaitUntil);
    }

    [Fact]
    public async Task AnotherAccountOfTheSameServiceIsNotHeldUp()
    {
        var pacing = Pacing("""{"qobuz":{"gapSeconds":300,"dailyLimit":0}}""");
        await pacing.ClaimAsync("qobuz", Account, Guid.NewGuid(), default);

        Assert.True((await pacing.ClaimAsync("qobuz", OtherAccount, Guid.NewGuid(), default)).Admitted);
    }

    [Fact]
    public async Task AStartGivenBackFreesTheTurnForTheNextDownload()
    {
        var pacing = Pacing("""{"qobuz":{"gapSeconds":300,"dailyLimit":0}}""");
        var start = await pacing.ClaimAsync("qobuz", Account, Guid.NewGuid(), default);
        await pacing.ReleaseAsync(start, default);

        Assert.True((await pacing.ClaimAsync("qobuz", Account, Guid.NewGuid(), default)).Admitted);
    }

    [Fact]
    public async Task BuiltInServicesArePacedByDefaultAndOthersOnlyWhenTheOwnerSetsIt()
    {
        var pacing = Pacing(null);
        await pacing.ClaimAsync("qobuz", Account, Guid.NewGuid(), default);
        await pacing.ClaimAsync("extension-example", null, Guid.NewGuid(), default);

        Assert.Equal(clock.UtcNow.AddSeconds(30), (await pacing.ClaimAsync("qobuz", Account, Guid.NewGuid(), default)).WaitUntil);
        Assert.True((await pacing.ClaimAsync("extension-example", null, Guid.NewGuid(), default)).Admitted);
        var off = Pacing("""{"qobuz":{"gapSeconds":0,"dailyLimit":0}}""");
        Assert.True((await off.ClaimAsync("qobuz", Account, Guid.NewGuid(), default)).Admitted);
    }

    [Fact]
    public async Task StatusShowsTheNextTurnTheWaitingCountAndTodaysStarts()
    {
        var pacing = Pacing("""{"deezer":{"gapSeconds":60,"dailyLimit":100}}""");
        await pacing.ClaimAsync("deezer", Account, Guid.NewGuid(), default);
        await pacing.ClaimAsync("deezer", Account, Guid.NewGuid(), default);

        var status = Assert.Single(await pacing.StatusAsync(default));

        Assert.Equal(Account, status.ProviderAccountId);
        Assert.Equal(1, status.StartsToday);
        Assert.Equal(1, status.Waiting);
        Assert.Equal(clock.UtcNow.AddSeconds(60), status.NextStartAt);
        Assert.Equal(new DownloadPacingRule(60, 100), status.Rule);
    }

    [Fact]
    public async Task ACancelledDownloadGivesItsWaitingTurnBackAtOnce()
    {
        var pacing = Pacing("""{"deezer":{"gapSeconds":60,"dailyLimit":0}}""");
        await pacing.ClaimAsync("deezer", Account, Guid.NewGuid(), default);
        var cancelled = Guid.NewGuid();
        var later = Guid.NewGuid();
        await pacing.ClaimAsync("deezer", Account, cancelled, default);
        Assert.Equal(clock.UtcNow.AddSeconds(120), (await pacing.ClaimAsync("deezer", Account, later, default)).WaitUntil);
        await AddJobAsync(cancelled, DurableJobState.Cancelled);
        await AddJobAsync(later, DurableJobState.RetryScheduled);

        var status = Assert.Single(await pacing.StatusAsync(default));
        Assert.Equal(1, status.Waiting);
        Assert.Equal(clock.UtcNow.AddSeconds(120), status.NextStartAt);
        clock.UtcNow = clock.UtcNow.AddSeconds(60);
        // The cancelled download's turn no longer stands in the way of the one queued after it.
        Assert.True((await pacing.ClaimAsync("deezer", Account, later, default)).Admitted);
    }

    [Fact]
    public async Task DownloadsBehindACancelledOneMoveUpInOrderAndTheirJobsWakeForTheNewTurns()
    {
        var pacing = Pacing("""{"deezer":{"gapSeconds":60,"dailyLimit":0}}""");
        await pacing.ClaimAsync("deezer", Account, Guid.NewGuid(), default);
        var listener = await AddListenerAsync("first");
        var otherListener = await AddListenerAsync("second");
        var (cancelled, second, third) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await WaitAsync(pacing, cancelled, listener);
        await WaitAsync(pacing, second, listener);
        await WaitAsync(pacing, third, listener);
        // The addition sleeps until its earliest download starts; another listener's addition waits for its own.
        var (addition, stranger, failing) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var far = clock.UtcNow.AddSeconds(180);
        await AddJobAsync(addition, DurableJobState.RetryScheduled, listener, far, "promotion_download_waiting_turn");
        await AddJobAsync(stranger, DurableJobState.RetryScheduled, otherListener, far, "promotion_download_waiting_turn");
        await AddJobAsync(failing, DurableJobState.RetryScheduled, listener, far, "managed_download_temporary_failure");
        await SetStateAsync(cancelled, DurableJobState.Cancelled);

        await pacing.MoveUpAsync(default);

        Assert.Equal(clock.UtcNow.AddSeconds(60), await AvailableAtAsync(second));
        Assert.Equal(clock.UtcNow.AddSeconds(120), await AvailableAtAsync(third));
        Assert.Equal(clock.UtcNow.AddSeconds(60), await AvailableAtAsync(addition));
        Assert.Equal(far, await AvailableAtAsync(stranger));
        Assert.Equal(far, await AvailableAtAsync(failing));
        clock.UtcNow = clock.UtcNow.AddSeconds(60);
        Assert.False((await pacing.ClaimAsync("deezer", Account, third, default)).Admitted);
        Assert.True((await pacing.ClaimAsync("deezer", Account, second, default)).Admitted);
    }

    [Fact]
    public async Task ARunningDownloadBeingStoppedNoLongerHoldsATurn()
    {
        var pacing = Pacing("""{"deezer":{"gapSeconds":60,"dailyLimit":0}}""");
        await pacing.ClaimAsync("deezer", Account, Guid.NewGuid(), default);
        var (stopping, later) = (Guid.NewGuid(), Guid.NewGuid());
        await WaitAsync(pacing, stopping, null);
        await WaitAsync(pacing, later, null);
        await SetStateAsync(stopping, DurableJobState.Running, clock.UtcNow);

        await pacing.MoveUpAsync(default);

        Assert.Equal(clock.UtcNow.AddSeconds(60), await AvailableAtAsync(later));
    }

    [Fact]
    public async Task ALooserLimitWakesWaitingDownloadsAndATighterOneNeverMovesATurnBack()
    {
        const string daily = """{"qobuz":{"gapSeconds":0,"dailyLimit":1}}""";
        var pacing = Pacing(daily);
        await pacing.ClaimAsync("qobuz", Account, Guid.NewGuid(), default);
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        await WaitAsync(pacing, first, null);
        await WaitAsync(pacing, second, null);
        Assert.Equal(clock.UtcNow.AddDays(1), await AvailableAtAsync(first));
        Assert.Equal(clock.UtcNow.AddDays(2), await AvailableAtAsync(second));

        await pacing.MoveUpAsync(default);
        Assert.Equal(clock.UtcNow.AddDays(1), await AvailableAtAsync(first));
        Assert.Equal(clock.UtcNow.AddDays(2), await AvailableAtAsync(second));

        // Two a day: one more may start now, and the next once the first start is a day old.
        await Pacing("""{"qobuz":{"gapSeconds":0,"dailyLimit":2}}""").MoveUpAsync(default);
        Assert.Equal(clock.UtcNow, await AvailableAtAsync(first));
        Assert.Equal(clock.UtcNow.AddDays(1), await AvailableAtAsync(second));

        await Pacing(daily).MoveUpAsync(default);
        Assert.Equal(clock.UtcNow.AddDays(1), await AvailableAtAsync(second));

        var off = Pacing("""{"qobuz":{"gapSeconds":0,"dailyLimit":0}}""");
        await off.MoveUpAsync(default);
        Assert.Equal(clock.UtcNow, await AvailableAtAsync(second));
        Assert.True((await off.ClaimAsync("qobuz", Account, second, default)).Admitted);
    }

    private async Task WaitAsync(DownloadPacing pacing, Guid job, Guid? owner)
    {
        var until = (await pacing.ClaimAsync(await ServiceAsync(), Account, job, default)).WaitUntil;
        Assert.NotNull(until);
        await AddJobAsync(job, DurableJobState.RetryScheduled, owner, until, "managed_download_waiting_turn");
    }

    // The service the test's first download started on.
    private async Task<string> ServiceAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Set<DownloadPacingSlotRecord>().Select(item => item.ProviderId).FirstAsync();
    }

    private async Task<Guid> AddListenerAsync(string name)
    {
        var id = Guid.NewGuid();
        await using var db = await factory.CreateDbContextAsync();
        db.Users.Add(new()
        {
            Id = id,
            BackendType = "jellyfin",
            BackendInstanceId = "backend",
            BackendPrincipalId = name,
            DisplayName = name,
            Enabled = true,
            CreatedAt = clock.UtcNow,
            UpdatedAt = clock.UtcNow,
            LastSeenAt = clock.UtcNow
        });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task SetStateAsync(Guid id, DurableJobState state, DateTimeOffset? cancellationRequestedAt = null)
    {
        await using var db = await factory.CreateDbContextAsync();
        var job = await db.Jobs.SingleAsync(item => item.Id == id);
        job.State = state;
        job.CancellationRequestedAt = cancellationRequestedAt;
        await db.SaveChangesAsync();
    }

    private async Task<DateTimeOffset> AvailableAtAsync(Guid id)
    {
        await using var db = await factory.CreateDbContextAsync();
        return (await db.Jobs.SingleAsync(item => item.Id == id)).AvailableAt;
    }

    [Fact]
    public void UnreadableOrOutOfRangeRulesFallBackToTheDefaults()
    {
        var rules = DownloadPacingSettings.Parse("""{"qobuz":{"gapSeconds":-5,"dailyLimit":10},"Deezer":{"gapSeconds":5,"dailyLimit":1},"deezer":{"gapSeconds":5,"dailyLimit":1}}""");

        Assert.Equal(new DownloadPacingRule(30, 400), DownloadPacingSettings.Effective(rules, "qobuz"));
        Assert.Equal(new DownloadPacingRule(5, 1), DownloadPacingSettings.Effective(rules, "deezer"));
        Assert.Empty(DownloadPacingSettings.Parse("not json"));
    }

    private async Task AddJobAsync(Guid id, DurableJobState state, Guid? owner = null, DateTimeOffset? availableAt = null, string? error = null)
    {
        await using var db = await factory.CreateDbContextAsync();
        db.Jobs.Add(new DurableJobRecord
        {
            Id = id,
            ScopeKey = "library",
            Type = "library.promote.acquire",
            IdempotencyKey = id.ToString("N"),
            RequestFingerprint = id.ToString("N"),
            CorrelationId = id.ToString("N"),
            State = state,
            OwnerUserId = owner,
            LastErrorCode = error,
            AvailableAt = availableAt ?? clock.UtcNow,
            CreatedAt = clock.UtcNow,
            UpdatedAt = clock.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private DownloadPacing Pacing(string? saved)
    {
        var settings = new Mock<IDurableRuntimeSettings>();
        settings.Setup(item => item.GetAsync(DownloadPacingSettings.SettingKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EffectiveRuntimeSetting(DownloadPacingSettings.SettingKey, RuntimeSettingValueType.String, saved ?? "{}",
                saved ?? "{}", RuntimeSettingOrigin.Durable, saved == null ? null : 1, null, null, null));
        return new DownloadPacing(factory, clock, settings.Object);
    }

    private sealed class Clock(DateTimeOffset now) : IPlatformClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }

    private sealed class Factory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }
}
