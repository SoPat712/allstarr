using System.Text.Json;
using allstarr.Core.Intelligence;
using allstarr.Core.Configuration;
using allstarr.Core.Health;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed class DurableScheduleEngineTests : IAsyncLifetime
{
    private readonly Guid _user = Guid.CreateVersion7();
    private readonly Guid _account = Guid.CreateVersion7();
    private readonly Guid _schedule = Guid.CreateVersion7();
    private readonly Guid _link = Guid.CreateVersion7();
    private SqliteTestDatabase _database = null!;
    private TestFactory _factory = null!;
    private FakeClock _clock = null!;
    private DurableScheduleEngine _engine = null!;

    public async Task InitializeAsync()
    {
        _database = await SqliteTestDatabase.CreateAsync();
        _factory = new TestFactory(_database.Options);
        await using var db = await _factory.CreateDbContextAsync();
        var now = new DateTimeOffset(2026, 7, 10, 12, 0, 0, TimeSpan.Zero);
        db.Users.Add(new UserRecord
        {
            Id = _user,
            BackendType = "subsonic",
            BackendInstanceId = "navidrome-main",
            BackendPrincipalId = "scheduled-owner",
            DisplayName = "Owner",
            Enabled = true,
            CreatedAt = now,
            UpdatedAt = now,
            LastSeenAt = now
        });
        db.ProviderAccounts.Add(new ProviderAccountRecord { Id = _account, OwnerUserId = _user, ProviderId = "spotify", DisplayName = "Source", Enabled = true, CreatedAt = now, UpdatedAt = now });
        db.JobSchedules.Add(NewSchedule(now));
        db.PlaylistLinks.Add(new PlaylistLinkRecord
        {
            Id = _link,
            OwnerUserId = _user,
            ProviderAccountId = _account,
            ScheduleId = _schedule,
            SourceProviderId = "spotify",
            SourcePlaylistId = "stable-playlist-id",
            SourcePlaylistIdHash = new string('a', 64),
            TargetProtocol = "subsonic",
            TargetBackendInstanceId = "navidrome-main",
            Mode = PlaylistLinkMode.Materialized,
            MaterializationMode = PlaylistMaterializationMode.Reconcile,
            RuleVersion = "rules-v1",
            PolicyVersion = "policy-v1",
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();
        _clock = new FakeClock(now);
        var jobOptions = new DurableJobOptions();
        var queue = new DurableJobQueue(_factory, jobOptions, new JobPayloadPolicy(jobOptions), _clock);
        _engine = new DurableScheduleEngine(_factory, queue, _clock);
    }

    [Fact]
    public void NextOccurrence_IsTimezoneAwareAcrossSpringDstGap()
    {
        var next = DurableScheduleEngine.GetNextOccurrence(
            "30 2 * * *", "America/New_York", new DateTimeOffset(2026, 3, 7, 8, 0, 0, TimeSpan.Zero));
        Assert.Equal(new DateTimeOffset(2026, 3, 8, 7, 0, 0, TimeSpan.Zero), next);
    }

    [Theory]
    [InlineData("not cron", "UTC")]
    [InlineData("0 * * * *", "Mars/Olympus_Mons")]
    public void Validation_RejectsInvalidCronOrTimezone(string cron, string zone) =>
        Assert.Throws<ArgumentException>(() => DurableScheduleEngine.Validate(cron, zone));

    [Fact]
    public async Task DuplicateTicksAndRestart_EnqueueExactlyOnceAndAdvanceAtomically()
    {
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        var first = await _engine.TickAsync();
        var restarted = NewEngine();
        var duplicate = await restarted.TickAsync();

        Assert.Equal(1, first.Enqueued);
        Assert.Equal(0, duplicate.Enqueued);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Single(await db.Jobs.ToListAsync());
        Assert.True((await db.JobSchedules.SingleAsync()).NextRunAt > _clock.UtcNow);
    }

    [Fact]
    public async Task ConcurrentTicks_CreateOneJob()
    {
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        await Task.WhenAll(_engine.TickAsync(), NewEngine().TickAsync());
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Single(await db.Jobs.ToListAsync());
        Assert.Null(db.Model.FindEntityType("allstarr.Core.Storage.OutboxMessageRecord"));
    }

    [Fact]
    public async Task DisabledSchedule_IsIgnored()
    {
        await SetSchedule(item => item.Enabled = false);
        _clock.UtcNow = _clock.UtcNow.AddHours(1);
        Assert.Equal(0, (await _engine.TickAsync()).Claimed);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.Jobs.ToListAsync());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task HealthScheduleVersionsUseTheSavedIntervalAndEnqueueOnlyOnce(int version)
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var schedule = await db.JobSchedules.SingleAsync();
            schedule.JobType = HealthSmokeService.JobType;
            schedule.NextRunAt = _clock.UtcNow;
            schedule.PayloadTemplateJson = JsonSerializer.Serialize(new HealthSmokeSchedule(version, 7, 60,
                "Fixture song", 15, version == 1 ? Guid.CreateVersion7() : Guid.Empty),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var owner = await db.Users.SingleAsync();
            owner.IsAdmin = version == 2;
            owner.IsSynthetic = version == 1;
            await db.SaveChangesAsync();
        }
        var result = await _engine.TickAsync();
        Assert.Equal(1, result.Enqueued);
        Assert.Equal(0, (await NewEngine().TickAsync()).Enqueued);
        await using var after = await _factory.CreateDbContextAsync();
        var job = Assert.Single(await after.Jobs.ToListAsync());
        Assert.Equal(HealthSmokeService.JobType, job.Type);
        Assert.Equal(_user, job.OwnerUserId);
        Assert.Equal(_clock.UtcNow.AddMinutes(60), (await after.JobSchedules.SingleAsync()).NextRunAt);
        var payload = JsonSerializer.Deserialize<HealthSmokeJobPayload>(job.PayloadJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(_schedule, payload!.ScheduleId);
        Assert.Equal(7, payload.ConfigurationRevision);
    }

    [Fact]
    public async Task UnsupportedHealthScheduleVersionCannotEnqueueWork()
    {
        await SetSchedule(schedule =>
        {
            schedule.JobType = HealthSmokeService.JobType;
            schedule.NextRunAt = _clock.UtcNow;
            schedule.PayloadTemplateJson = JsonSerializer.Serialize(new HealthSmokeSchedule(3, 7, 60,
                "Fixture song", 15, Guid.Empty), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        });
        var result = await _engine.TickAsync();

        Assert.Equal(1, result.Failed);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.Jobs.ToListAsync());
        var schedule = await db.JobSchedules.SingleAsync();
        Assert.Equal(ScheduleFailureCodes.Invalid, schedule.LastFailureCode);
        Assert.Equal(_clock.UtcNow.AddMinutes(1), schedule.NextRunAt);
    }

    [Fact]
    public async Task FailingSchedule_BacksOffWhileLaterSchedulesStillRun()
    {
        var broken = Guid.CreateVersion7();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            // Due first, so a failure that stopped the tick would keep the playlist schedule from ever running.
            var schedule = NewSchedule(_clock.UtcNow);
            schedule.Id = broken;
            schedule.JobType = HealthSmokeService.JobType;
            schedule.NextRunAt = _clock.UtcNow;
            schedule.PayloadTemplateJson = JsonSerializer.Serialize(new HealthSmokeSchedule(3, 7, 60,
                "Fixture song", 15, Guid.Empty), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            db.JobSchedules.Add(schedule);
            await db.SaveChangesAsync();
        }
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);

        var first = await _engine.TickAsync();
        var immediately = await _engine.TickAsync();

        Assert.Equal((1, 1), (first.Failed, first.Enqueued));
        Assert.Equal(0, immediately.Failed);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var failing = await db.JobSchedules.SingleAsync(item => item.Id == broken);
            Assert.Equal(ScheduleFailureCodes.Invalid, failing.LastFailureCode);
            Assert.Equal(_clock.UtcNow, failing.LastFailureAt);
            Assert.Equal(1, failing.ConsecutiveFailures);
            Assert.Equal(_clock.UtcNow.AddMinutes(1), failing.NextRunAt);
            Assert.True(failing.Enabled);
            Assert.Null((await db.JobSchedules.SingleAsync(item => item.Id == _schedule)).LastFailureCode);
            Assert.Equal(DurableScheduleEngine.PlaylistSyncJobType, (await db.Jobs.SingleAsync()).Type);
        }

        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        Assert.Equal(1, (await _engine.TickAsync()).Failed);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var failing = await db.JobSchedules.SingleAsync(item => item.Id == broken);
            Assert.Equal(2, failing.ConsecutiveFailures);
            Assert.Equal(_clock.UtcNow.AddMinutes(2), failing.NextRunAt);
        }
        Assert.Equal(TimeSpan.FromHours(6), DurableScheduleEngine.Backoff(40));
    }

    [Fact]
    public async Task DisabledAccount_SkipsPlaylistRunsWithAReasonAndResumesWhenEnabled()
    {
        await SetAccount(item => item.Enabled = false);
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);

        var skipped = await _engine.TickAsync();

        Assert.Equal((0, 0, 1), (skipped.Enqueued, skipped.Failed, skipped.SkippedUnavailable));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Empty(await db.Jobs.ToListAsync());
            var schedule = await db.JobSchedules.SingleAsync();
            Assert.Equal(ScheduleFailureCodes.AccountDisabled, schedule.LastFailureCode);
            Assert.True(schedule.Enabled);
            Assert.Equal(_clock.UtcNow.AddMinutes(1), schedule.NextRunAt);
        }

        await SetAccount(item => item.Enabled = true);
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        Assert.Equal(1, (await _engine.TickAsync()).Enqueued);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var schedule = await db.JobSchedules.SingleAsync();
            Assert.Null(schedule.LastFailureCode);
            Assert.Null(schedule.LastFailureAt);
            Assert.Equal(0, schedule.ConsecutiveFailures);
        }
    }

    [Fact]
    public async Task RefusedAccount_PassesThatOccurrenceInsteadOfRetrying()
    {
        var other = Guid.CreateVersion7();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Users.Add(new UserRecord
            {
                Id = other,
                BackendType = "subsonic",
                BackendInstanceId = "navidrome-main",
                BackendPrincipalId = "someone-else",
                DisplayName = "Other",
                Enabled = true,
                CreatedAt = _clock.UtcNow,
                UpdatedAt = _clock.UtcNow,
                LastSeenAt = _clock.UtcNow
            });
            await db.SaveChangesAsync();
        }
        // Another listener's personal account: enqueueing is refused, which turning the account on won't fix.
        await SetAccount(item => item.OwnerUserId = other);
        await SetSchedule(item => { item.CronExpression = "0 3 * * *"; item.NextRunAt = _clock.UtcNow; });

        var result = await _engine.TickAsync();

        Assert.Equal(1, result.Failed);
        await using var after = await _factory.CreateDbContextAsync();
        Assert.Empty(await after.Jobs.ToListAsync());
        var schedule = await after.JobSchedules.SingleAsync();
        Assert.Equal(ScheduleFailureCodes.AccountUnavailable, schedule.LastFailureCode);
        Assert.Equal(new DateTimeOffset(2026, 7, 11, 3, 0, 0, TimeSpan.Zero), schedule.NextRunAt);
    }

    [Fact]
    public async Task ActivityTasks_ShowWhyAScheduleDidNotRun()
    {
        await SetAccount(item => item.Enabled = false);
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        await _engine.TickAsync();
        var controller = new allstarr.Controllers.ActivityTasksController(_factory)
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
        };
        controller.HttpContext.Items[allstarr.Services.Admin.AdminAuthSessionService.HttpContextSessionItemKey] =
            new allstarr.Services.Admin.AdminAuthSession
            {
                SessionId = "listener",
                UserId = "listener",
                UserName = "Owner",
                IsAdministrator = false,
                JellyfinAccessToken = "protected",
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1),
                LastSeenUtc = DateTime.UtcNow,
                AllstarrUserId = _user
            };

        var response = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(await controller.List());

        var text = JsonSerializer.Serialize(response.Value);
        Assert.Contains("\"state\":\"Skipped\"", text);
        Assert.Contains("service account it uses is turned off", text);
    }

    [Fact]
    public async Task CoreRelease_LeavesDeferredRecommendationScheduleUntouched()
    {
        await ConfigureRecommendationSchedule();
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        DateTimeOffset? nextRun;
        long revision;
        await using (var before = await _factory.CreateDbContextAsync())
        {
            var schedule = await before.JobSchedules.SingleAsync();
            nextRun = schedule.NextRunAt;
            revision = schedule.Revision;
        }
        var options = new DurableJobOptions();
        var queue = new DurableJobQueue(
            _factory,
            options,
            new JobPayloadPolicy(options),
            _clock);
        var core = new DurableScheduleEngine(
            _factory,
            queue,
            _clock,
            ReleaseComposition.Core);

        var result = await core.TickAsync();

        Assert.Equal(new DurableScheduleTickResult(0, 0, 0, 0), result);
        await using var after = await _factory.CreateDbContextAsync();
        var unchanged = await after.JobSchedules.SingleAsync();
        Assert.Equal(nextRun, unchanged.NextRunAt);
        Assert.Equal(revision, unchanged.Revision);
        Assert.Empty(await after.Jobs.ToListAsync());
    }

    [Fact]
    public async Task MisfirePolicies_SkipOrRunOnlyOnce()
    {
        _clock.UtcNow = _clock.UtcNow.AddHours(4);
        Assert.Equal(1, (await _engine.TickAsync()).SkippedMisfire);
        await using (var db = await _factory.CreateDbContextAsync()) Assert.Empty(await db.Jobs.ToListAsync());

        await SetSchedule(item => { item.NextRunAt = _clock.UtcNow.AddHours(-3); item.MisfirePolicy = ScheduleMisfirePolicy.RunOnce; });
        Assert.Equal(1, (await _engine.TickAsync()).Enqueued);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Single(await verify.Jobs.ToListAsync());
    }

    [Fact]
    public async Task SkipOverlap_DoesNotQueueBehindActiveScheduledJob()
    {
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        await _engine.TickAsync();
        await SetSchedule(item => item.NextRunAt = _clock.UtcNow);
        var result = await _engine.TickAsync();
        Assert.Equal(1, result.SkippedOverlap);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Single(await db.Jobs.ToListAsync());
    }

    [Fact]
    public async Task QueueOverlap_EnqueuesDistinctOccurrence()
    {
        await SetSchedule(item => item.OverlapPolicy = ScheduleOverlapPolicy.Queue);
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        await _engine.TickAsync();
        await SetSchedule(item => item.NextRunAt = _clock.UtcNow.AddMinutes(1));
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        await _engine.TickAsync();
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(2, await db.Jobs.CountAsync());
    }

    [Fact]
    public async Task PayloadContainsStableIdsAndPolicyReferencesWithoutSecrets()
    {
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        await _engine.TickAsync();
        await using var db = await _factory.CreateDbContextAsync();
        var job = await db.Jobs.SingleAsync();
        var payload = JsonDocument.Parse(job.PayloadJson).RootElement;
        Assert.Equal(_schedule, payload.GetProperty("ScheduleId").GetGuid());
        Assert.Equal(_link, payload.GetProperty("PlaylistLinkId").GetGuid());
        Assert.Contains("job-schedule:", payload.GetProperty("RetryPolicyReference").GetString());
        Assert.Contains("durable-job:schedule:", payload.GetProperty("CancellationPolicyReference").GetString());
        Assert.DoesNotContain("token", job.PayloadJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", job.PayloadJson, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(_user, job.OwnerUserId);
        Assert.Equal(_account, job.ProviderAccountId);
    }

    [Fact]
    public async Task ScheduledPayload_IsAcceptedByMaterializationHandlerAndUsesScheduledOccurrenceAsGeneration()
    {
        var scheduledFor = _clock.UtcNow.AddMinutes(1);
        _clock.UtcNow = scheduledFor;
        await _engine.TickAsync();
        await using var db = await _factory.CreateDbContextAsync();
        var job = await db.Jobs.AsNoTracking().SingleAsync();
        Assert.Equal("playlist.materialize", job.Type);
        var payload = JsonDocument.Parse(job.PayloadJson).RootElement.Clone();
        var orchestration = new CapturingOrchestration();
        var handler = new PlaylistMaterializationJobHandler(_factory, orchestration, _clock);
        var claim = new DurableJobClaim(job.Id, 1, job.Type, payload,
            job.OwnerUserId, job.ProviderAccountId, job.ProviderCapability,
            JsonDocument.Parse(job.PolicySnapshotJson).RootElement.Clone(),
            job.CorrelationId);
        var progress = new List<DurableJobProgressUpdate>();

        var result = await handler.ExecuteAsync(new DurableJobExecutionContext(claim,
            new EmptyServiceProvider())
        {
            ReportProgressAsync = (update, _) =>
            {
                progress.Add(update);
                return Task.FromResult(true);
            }
        }, CancellationToken.None);

        Assert.Equal(DurableJobCompletionKind.Succeeded, result.Kind);
        Assert.NotNull(orchestration.Request);
        Assert.Equal(_link, orchestration.Request!.PlaylistLinkId);
        Assert.Equal(scheduledFor.UtcTicks, orchestration.Request.Generation);
        Assert.Equal(job.Id, orchestration.Request.JobId);
        Assert.Equal(_schedule, orchestration.Request.ScheduleId);
        Assert.Equal(["playlist.prepare", "playlist.match", "playlist.complete"],
            progress.Select(item => item.Stage));
        Assert.All(progress, item => Assert.NotNull(item.Playlist));
        Assert.Equal("spotify", progress[0].Provider);
        Assert.Equal("subsonic", progress[^1].Provider);
        Assert.Null(progress[^1].Completed);
        Assert.Null(progress[^1].Total);
    }

    [Fact]
    public async Task RecommendationOccurrence_CreatesScopedRunJobAndOutboxAtomically()
    {
        var policyId = await ConfigureRecommendationSchedule();
        var scheduledFor = _clock.UtcNow.AddMinutes(1);
        _clock.UtcNow = scheduledFor;

        var result = await _engine.TickAsync();

        Assert.Equal(1, result.Enqueued);
        await using var db = await _factory.CreateDbContextAsync();
        var job = await db.Jobs.SingleAsync();
        var run = await db.RecommendationRuns.SingleAsync();
        Assert.Equal(DurableScheduleEngine.RecommendationJobType, job.Type);
        Assert.Equal(_schedule, run.ScheduleId);
        Assert.Equal(scheduledFor, run.ScheduledFor);
        Assert.Equal(job.Id, run.JobId);
        Assert.Equal("[]", run.SeedTrackKeysJson);
        Assert.Null(db.Model.FindEntityType("allstarr.Core.Storage.OutboxMessageRecord"));
        var snapshot = JsonSerializer.Deserialize<RecommendationPolicySnapshot>(run.PolicySnapshotJson)!;
        Assert.Equal(policyId, JsonSerializer.Deserialize<RecommendationScheduleTemplate>(
            (await db.JobSchedules.SingleAsync()).PayloadTemplateJson)!.IntelligencePolicyId);
        Assert.Equal(_schedule, snapshot.Automation!.ScheduleId);
        Assert.Equal(scheduledFor, snapshot.Automation.ScheduledFor);
        Assert.Equal("Daily discovery", snapshot.Automation.GeneratedSetName);
        Assert.DoesNotContain("credential", job.PayloadJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RecommendationSkipOverlap_AlsoSeesActiveMaterializationChild()
    {
        await ConfigureRecommendationSchedule();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Jobs.Add(new DurableJobRecord
            {
                Id = Guid.CreateVersion7(),
                ScopeKey = $"user:{_user:N}",
                OwnerUserId = _user,
                Type = "smart-playlist.materialize",
                PayloadJson = "{}",
                PolicySnapshotJson = "{}",
                RequestFingerprint = new string('f', 64),
                IdempotencyKey = $"schedule:{_schedule:N}:materialize:{Guid.CreateVersion7():N}",
                CorrelationId = "active-materialization",
                State = DurableJobState.Running,
                MaxAttempts = 3,
                AvailableAt = _clock.UtcNow,
                CreatedAt = _clock.UtcNow,
                UpdatedAt = _clock.UtcNow
            });
            await db.SaveChangesAsync();
        }
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);

        var result = await _engine.TickAsync();

        Assert.Equal(1, result.SkippedOverlap);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Empty(await verify.RecommendationRuns.ToListAsync());
    }

    private JobScheduleRecord NewSchedule(DateTimeOffset now) => new()
    {
        Id = _schedule,
        OwnerUserId = _user,
        JobType = DurableScheduleEngine.PlaylistSyncJobType,
        CronExpression = "* * * * *",
        TimeZoneId = "UTC",
        OverlapPolicy = ScheduleOverlapPolicy.Skip,
        MisfirePolicy = ScheduleMisfirePolicy.Skip,
        RetryPolicyJson = "{\"policy\":\"standard\"}",
        NextRunAt = now.AddMinutes(1),
        Enabled = true,
        CreatedAt = now,
        UpdatedAt = now
    };

    private DurableScheduleEngine NewEngine()
    {
        var options = new DurableJobOptions();
        return new DurableScheduleEngine(_factory, new DurableJobQueue(_factory, options, new JobPayloadPolicy(options), _clock), _clock);
    }

    private async Task<Guid> ConfigureRecommendationSchedule()
    {
        var policyId = Guid.CreateVersion7();
        await using var db = await _factory.CreateDbContextAsync();
        var user = await db.Users.SingleAsync(item => item.Id == _user);
        user.BackendType = "jellyfin";
        user.BackendInstanceId = "jellyfin-main";
        user.UpdatedAt = _clock.UtcNow;
        db.IntelligencePolicies.Add(new IntelligencePolicyRecord
        {
            Id = policyId,
            OwnerUserId = _user,
            Protocol = "jellyfin",
            BackendInstanceId = "jellyfin-main",
            Enabled = true,
            RetentionDays = 30,
            AllowedSignalTypesJson = "[\"play\"]",
            EnabledProvidersJson = "[\"fixture\"]",
            CreatedAt = _clock.UtcNow,
            UpdatedAt = _clock.UtcNow,
            Revision = 1
        });
        var schedule = await db.JobSchedules.SingleAsync();
        schedule.JobType = DurableScheduleEngine.RecommendationJobType;
        schedule.PayloadTemplateJson = JsonSerializer.Serialize(
            new RecommendationScheduleTemplate(1, policyId, 25, "Daily discovery"));
        db.PlaylistLinks.Remove(await db.PlaylistLinks.SingleAsync());
        await db.SaveChangesAsync();
        return policyId;
    }

    private async Task SetSchedule(Action<JobScheduleRecord> mutate)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var schedule = await db.JobSchedules.SingleAsync();
        mutate(schedule); schedule.Revision++; schedule.UpdatedAt = _clock.UtcNow;
        await db.SaveChangesAsync();
    }

    private async Task SetAccount(Action<ProviderAccountRecord> mutate)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var account = await db.ProviderAccounts.SingleAsync(item => item.Id == _account);
        mutate(account); account.Revision++; account.UpdatedAt = _clock.UtcNow;
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await _database.DisposeAsync();
    private sealed class TestFactory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new AllstarrDbContext(options));
    }
    private sealed class FakeClock(DateTimeOffset now) : IPlatformClock { public DateTimeOffset UtcNow { get; set; } = now; }
    private sealed class EmptyServiceProvider : IServiceProvider { public object? GetService(Type serviceType) => null; }
    private sealed class CapturingOrchestration : IPlaylistOrchestrationService
    {
        public PlaylistOrchestrationRequest? Request { get; private set; }
        public Task<PlaylistOrchestrationResult> RunAsync(ProtocolExecutionContext execution,
            PlaylistOrchestrationRequest request, CancellationToken cancellationToken = default)
        { Request = request; return Task.FromResult(new PlaylistOrchestrationResult(null!, null, PlaylistSyncState.Succeeded, false, false)); }
        public Task<PlaylistRefreshResult> RefreshAsync(ProtocolExecutionContext execution, Guid playlistLinkId,
            Guid? jobId = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
