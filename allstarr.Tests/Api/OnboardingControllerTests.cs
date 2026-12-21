using System.Security.Cryptography;
using System.Text.Json;
using allstarr.Controllers;
using allstarr.Core.Configuration;
using allstarr.Core.Operations;
using allstarr.Core.Secrets;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Moq;

namespace allstarr.Tests;

public sealed class OnboardingControllerTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "allstarr-tests",
        $"onboarding-{Guid.NewGuid():N}");
    private readonly Guid _firstUserId = Guid.CreateVersion7();
    private readonly Guid _secondUserId = Guid.CreateVersion7();
    private SqliteTestDatabase _database = null!;
    private TestFactory _factory = null!;
    private DurableRuntimeSettingsService _settings = null!;
    private LegacyEnvMigrationService _migration = null!;
    private OnboardingStateService _onboarding = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _database = await SqliteTestDatabase.CreateAsync();
        _factory = new TestFactory(_database.Options);
        await using var db = await _factory.CreateDbContextAsync();
        var now = DateTimeOffset.Parse("2026-07-14T12:00:00Z");
        db.Users.AddRange(
            User(_firstUserId, "first-admin", "First admin", enabled: false, now: now),
            User(_secondUserId, "second-admin", "Second admin", enabled: true, now: now));
        await db.SaveChangesAsync();

        var clock = new FixedClock(now);
        _settings = new DurableRuntimeSettingsService(
            _factory,
            new ConfigurationBuilder().Build(),
            clock,
            new RuntimeSettingsChangeSignal());
        var secretOptions = new SecretStoreOptions { KeyRingPath = WriteKeyRing() };
        var secrets = new EncryptedSecretStore(
            _factory,
            new FileSecretKeyRingProvider(secretOptions),
            secretOptions,
            clock);
        _migration = new LegacyEnvMigrationService(_factory, _settings, secrets, clock);
        _onboarding = new OnboardingStateService(_factory, clock);
    }

    [Fact]
    public void LyricsStep_OpensMusicSourcesWhereLyricsOrderLives() =>
        Assert.Equal("#/settings/sources", SetupGuide.Steps.Single(step => step.Id == "lyrics-kept").Href);

    [Fact]
    public async Task Complete_IsDurableIdempotentAndUserScoped()
    {
        var first = Controller(Session(_firstUserId));

        var initial = Payload(Assert.IsType<OkObjectResult>(await first.GetStatus()).Value);
        Assert.False(initial.GetProperty("completed").GetBoolean());
        Assert.True(initial.GetProperty("shouldRedirectToSetup").GetBoolean());

        var blocked = Assert.IsType<ConflictObjectResult>(await first.Complete());
        Assert.Equal(
            "backend_identity_required",
            Payload(blocked.Value).GetProperty("code").GetString());
        await EnableIdentity(_firstUserId);

        var completed = Payload(Assert.IsType<OkObjectResult>(await first.Complete()).Value);
        Assert.True(completed.GetProperty("completed").GetBoolean());
        Assert.False(completed.GetProperty("alreadyCompleted").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, completed.GetProperty("completedAt").ValueKind);
        Assert.False(completed.GetProperty("shouldRedirectToSetup").GetBoolean());

        var repeated = Payload(Assert.IsType<OkObjectResult>(await first.Complete()).Value);
        Assert.True(repeated.GetProperty("alreadyCompleted").GetBoolean());

        var second = Payload(Assert.IsType<OkObjectResult>(
            await Controller(Session(_secondUserId)).GetStatus()).Value);
        Assert.False(second.GetProperty("completed").GetBoolean());

        await using var db = await _factory.CreateDbContextAsync();
        var state = await db.OnboardingStates.SingleAsync();
        Assert.Equal(_firstUserId, state.UserId);
        Assert.Equal(OnboardingStateService.SchemaVersion, state.SchemaVersion);
        Assert.Equal(1, await db.AuditEvents.CountAsync(item => item.Action == "onboarding.complete"));

        var restarted = new OnboardingStateService(_factory, new FixedClock(
            DateTimeOffset.Parse("2026-07-14T13:00:00Z")));
        var afterRestart = await restarted.GetAsync(_firstUserId);
        Assert.True(afterRestart.Completed);
    }

    [Fact]
    public async Task Status_UsesDeploymentMigrationReceiptAsAuthority()
    {
        await AddImportReceipt();

        var first = Payload(Assert.IsType<OkObjectResult>(
            await Controller(Session(_firstUserId)).GetStatus()).Value);
        Assert.True(first.GetProperty("migration").GetProperty("Completed").GetBoolean());
        Assert.False(first.GetProperty("migration").GetProperty("FirstRun").GetBoolean());

        var second = Payload(Assert.IsType<OkObjectResult>(
            await Controller(Session(_secondUserId)).GetStatus()).Value);
        Assert.True(second.GetProperty("migration").GetProperty("Completed").GetBoolean());
        Assert.False(second.GetProperty("migration").GetProperty("FirstRun").GetBoolean());
    }

    [Fact]
    public async Task Endpoints_RequireAdministratorWithLinkedUser()
    {
        Assert.IsType<UnauthorizedObjectResult>(await Controller(null).GetStatus());

        var user = Session(_firstUserId, administrator: false);
        var forbidden = Assert.IsType<ObjectResult>(await Controller(user).Complete());
        Assert.Equal(StatusCodes.Status403Forbidden, forbidden.StatusCode);

        var unlinked = Session(null);
        Assert.IsType<ConflictObjectResult>(await Controller(unlinked).GetStatus());
    }

    [Fact]
    public async Task Reopen_IsExplicitAndDoesNotConfuseRuntimeRecoveryWithFirstSetup()
    {
        await EnableIdentity(_firstUserId);
        var controller = Controller(Session(_firstUserId));
        Assert.IsType<OkObjectResult>(await controller.Complete());

        var reopened = Payload(Assert.IsType<OkObjectResult>(await controller.Reopen()).Value);
        Assert.False(reopened.GetProperty("completed").GetBoolean());
        Assert.True(reopened.GetProperty("setupOpen").GetBoolean());
        Assert.False(reopened.GetProperty("shouldRedirectToSetup").GetBoolean());

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var user = await db.Users.SingleAsync(item => item.Id == _firstUserId);
            user.Enabled = false;
            await db.SaveChangesAsync();
        }
        var unhealthy = Payload(Assert.IsType<OkObjectResult>(await controller.GetStatus()).Value);
        Assert.False(unhealthy.GetProperty("shouldRedirectToSetup").GetBoolean());
        Assert.Contains(
            unhealthy.GetProperty("recoveryNotices").EnumerateArray(),
            item => item.GetString() == "backend_identity_missing");
    }

    [Fact]
    public async Task Complete_IsIdempotentAcrossConcurrentAdministratorTabs()
    {
        await EnableIdentity(_firstUserId);

        var states = await Task.WhenAll(Enumerable.Range(0, 4).Select(index =>
            _onboarding.CompleteAsync(
                _firstUserId,
                $"tab-{index}")));

        Assert.All(states, state => Assert.True(state.Completed));
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Single(await db.OnboardingStates.ToListAsync());
        Assert.Single(
            await db.AuditEvents
                .Where(item => item.Action == "onboarding.complete")
                .ToListAsync());
    }

    private OnboardingController Controller(AdminAuthSession? session, OnboardingStateService? onboarding = null)
    {
        var context = new DefaultHttpContext();
        if (session != null)
        {
            context.Items[AdminAuthSessionService.HttpContextSessionItemKey] = session;
        }

        return new OnboardingController(onboarding ?? _onboarding, _migration)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
    }

    [Fact]
    public async Task Steps_ReviewSkipResetAndResumeAcrossRestartsAndUsers()
    {
        await EnableIdentity(_firstUserId);
        var first = await _onboarding.SetStepAsync(_firstUserId, "sources", "review", 0, "review-sources");
        var skipped = await _onboarding.SetStepAsync(_firstUserId, "apple", "skip", first.Revision, "skip-apple");
        Assert.Contains("apple", skipped.SkippedSteps);
        Assert.Equal("reviewed", skipped.Steps.Single(item => item.Id == "sources").State);
        Assert.False(skipped.Completed);
        var restarted = new OnboardingStateService(_factory, new FixedClock(DateTimeOffset.UtcNow));
        var resumed = await restarted.GetAsync(_firstUserId);
        Assert.Equal(skipped.Revision, resumed.Revision);
        Assert.Equal("skipped", resumed.Steps.Single(item => item.Id == "apple").State);
        Assert.All((await restarted.GetAsync(_secondUserId)).Steps, step => Assert.Equal("pending", step.State));
        var reset = await restarted.SetStepAsync(_firstUserId, "apple", "reset", resumed.Revision, "reset-apple");
        Assert.Empty(reset.SkippedSteps);
        Assert.Equal("pending", reset.Steps.Single(item => item.Id == "apple").State);
        var completed = await restarted.CompleteAsync(_firstUserId, "finish");
        Assert.True(completed.Completed);
        Assert.Contains("apple", completed.SkippedSteps);
        Assert.DoesNotContain("sources", completed.SkippedSteps);
    }

    [Fact]
    [Trait("Lane", "ReleaseCritical")]
    public async Task Steps_RejectStaleTabsAndRevokedAdministratorsWithoutChangingProgress()
    {
        await EnableIdentity(_firstUserId);
        var saved = await _onboarding.SetStepAsync(_firstUserId, "sources", "review", 0, "first-tab");
        var stale = await Assert.ThrowsAsync<OnboardingStateException>(() =>
            _onboarding.SetStepAsync(_firstUserId, "apple", "skip", 0, "stale-tab"));
        Assert.Equal("setup_changed", stale.Code);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var user = await db.Users.SingleAsync(item => item.Id == _firstUserId);
            user.IsAdmin = false;
            await db.SaveChangesAsync();
        }
        var denied = await Assert.ThrowsAsync<OnboardingStateException>(() =>
            _onboarding.SetStepAsync(_firstUserId, "apple", "skip", saved.Revision, "revoked-tab"));
        Assert.Equal("backend_identity_required", denied.Code);
        Assert.Equal(saved.Revision, (await _onboarding.GetAsync(_firstUserId)).Revision);
        Assert.IsType<ConflictObjectResult>(await Controller(Session(_firstUserId)).Complete());
        Assert.IsType<ConflictObjectResult>(await Controller(Session(_firstUserId)).Reopen());
    }

    [Theory]
    [InlineData("backend-identity", "skip", "required_step")]
    [InlineData("backend-identity", "reset", "required_step")]
    [InlineData("unknown", "review", "unknown_step")]
    [InlineData("sources", "execute", "invalid_step_action")]
    public async Task Steps_RejectUnsupportedOrRequiredChanges(string step, string action, string code)
    {
        await EnableIdentity(_firstUserId);
        var error = await Assert.ThrowsAsync<OnboardingStateException>(() =>
            _onboarding.SetStepAsync(_firstUserId, step, action, 0, "invalid-step"));
        Assert.Equal(code, error.Code);
        Assert.Equal(0, (await _onboarding.GetAsync(_firstUserId)).Revision);
    }

    [Fact]
    public async Task StepEndpoint_ReturnsSharedGuideAndRequiresTheAdministratorScope()
    {
        var request = new OnboardingController.SetupStepRequest("apple", "skip", 0);
        Assert.IsType<UnauthorizedObjectResult>(await Controller(null).SetStep(request));
        Assert.Equal(403, Assert.IsType<ObjectResult>(await Controller(Session(_firstUserId, false)).SetStep(request)).StatusCode);
        await EnableIdentity(_firstUserId);
        var result = Assert.IsType<OkObjectResult>(await Controller(Session(_firstUserId)).SetStep(request));
        var state = Payload(result.Value);
        Assert.Contains(state.GetProperty("skippedSteps").EnumerateArray(), item => item.GetString() == "apple");
        Assert.Equal(SetupGuide.NewInstallSteps.Count, state.GetProperty("steps").GetArrayLength());
        var stale = Assert.IsType<ConflictObjectResult>(await Controller(Session(_firstUserId)).SetStep(request));
        Assert.Equal("setup_changed", Payload(stale.Value).GetProperty("code").GetString());
    }

    [Fact]
    public async Task NewInstall_ShowsNoUpgradeStepsAndFinishesWithTheShorterList()
    {
        await EnableIdentity(_firstUserId);
        var status = Payload(Assert.IsType<OkObjectResult>(await Controller(Session(_firstUserId)).GetStatus()).Value);
        var steps = status.GetProperty("steps").EnumerateArray().ToArray();
        var ids = steps.Select(step => step.GetProperty("Id").GetString()).ToArray();
        Assert.Equal(10, ids.Length);
        Assert.DoesNotContain("original-media", ids);
        Assert.DoesNotContain("deployment", ids);
        // A new installation has no import step; the import itself stays under Settings, Backups and health.
        Assert.DoesNotContain(OnboardingStateService.LegacyEnvironmentStep, ids);
        Assert.DoesNotContain(steps, step => step.GetProperty("Explanation").GetString()!.Contains("SquidWTF"));
        Assert.DoesNotContain(steps, step => step.GetProperty("Explanation").GetString()!.Contains("version 2", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(
            "Connect a streaming account or install an extension to search and play music you do not own. Your own library works without one.",
            steps.Single(step => step.GetProperty("Id").GetString() == "sources").GetProperty("Explanation").GetString());
        foreach (var step in steps)
            Assert.Equal(
                SetupGuide.Steps.Single(item => item.Id == step.GetProperty("Id").GetString()).Title,
                step.GetProperty("Title").GetString());

        foreach (var hidden in SetupGuide.UpgradeOnlySteps)
        {
            var refused = await Assert.ThrowsAsync<OnboardingStateException>(() =>
                _onboarding.SetStepAsync(_firstUserId, hidden, "skip", 0, "hidden-step"));
            Assert.Equal("unknown_step", refused.Code);
        }
        Assert.Equal(0, (await _onboarding.GetAsync(_firstUserId)).Revision);

        var importRefused = await Assert.ThrowsAsync<OnboardingStateException>(() =>
            _onboarding.SetStepAsync(_firstUserId, OnboardingStateService.LegacyEnvironmentStep, "skip", 0, "skip-import"));
        Assert.Equal("unknown_step", importRefused.Code);
        var skipped = await _onboarding.SetStepAsync(_firstUserId, "sources", "skip", 0, "skip-sources");
        Assert.Equal(10, skipped.Steps.Count);
        var completed = await _onboarding.CompleteAsync(_firstUserId, "finish");
        Assert.True(completed.Completed);
        Assert.Equal(10, completed.Steps.Count);
        Assert.All(completed.Steps, step => Assert.NotEqual("pending", step.State));
        Assert.DoesNotContain("deployment", completed.SkippedSteps);
        Assert.DoesNotContain("original-media", completed.SkippedSteps);
        Assert.Equal(10, (await _onboarding.GetAsync(_firstUserId)).Steps.Count);
        Assert.DoesNotContain(OnboardingStateService.LegacyEnvironmentStep, completed.SkippedSteps);
    }

    [Fact]
    public async Task VersionTwoLayout_ShowsTheFullUpgradeGuide()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:LegacyLayout"] = "true" })
            .Build();
        var onboarding = new OnboardingStateService(_factory, new FixedClock(DateTimeOffset.UtcNow), configuration);
        await AssertUpgradeGuide(onboarding);

        await EnableIdentity(_firstUserId);
        var completed = await onboarding.CompleteAsync(_firstUserId, "finish");
        Assert.Equal(SetupGuide.Steps.Count, completed.Steps.Count);
        Assert.Contains("deployment", completed.SkippedSteps);
        Assert.Contains("original-media", completed.SkippedSteps);
    }

    [Fact]
    public async Task ReadableOldSettings_ShowTheFullUpgradeGuide()
    {
        var host = Mock.Of<IHostEnvironment>(environment =>
            environment.EnvironmentName == "Development" && environment.ContentRootPath == Path.Combine(_root, "app"));
        var readable = new MountedLegacyEnvironment(host, null, () => new Dictionary<string, string> { ["Cache__LyricsDays"] = "21" });
        Assert.True(readable.IsAvailable);
        await AssertUpgradeGuide(new OnboardingStateService(_factory, new FixedClock(DateTimeOffset.UtcNow), null, readable));

        var nothing = new MountedLegacyEnvironment(host, null, () => new Dictionary<string, string>());
        var fresh = await new OnboardingStateService(_factory, new FixedClock(DateTimeOffset.UtcNow), null, nothing).GetAsync(_firstUserId);
        Assert.Equal(SetupGuide.NewInstallSteps.Count, fresh.Steps.Count);
    }

    [Fact]
    public async Task EarlierImport_ShowsTheFullUpgradeGuide()
    {
        await AddImportReceipt();
        await AssertUpgradeGuide(_onboarding);
    }

    [Fact]
    public async Task SavedProgressOnAnUpgradeStep_KeepsItVisible()
    {
        await EnableIdentity(_firstUserId);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var now = DateTimeOffset.Parse("2026-07-14T12:00:00Z");
            db.OnboardingStates.Add(new OnboardingStateRecord
            {
                Id = Guid.CreateVersion7(),
                UserId = _firstUserId,
                SchemaVersion = OnboardingStateService.SchemaVersion,
                CompletedStepsJson = """["skip:deployment"]""",
                CompletionSource = "setup-guide",
                CreatedAt = now,
                UpdatedAt = now,
                Revision = 3
            });
            await db.SaveChangesAsync();
        }

        var state = await AssertUpgradeGuide(_onboarding);
        Assert.Equal("skipped", state.Steps.Single(step => step.Id == "deployment").State);
        var reviewed = await _onboarding.SetStepAsync(_firstUserId, "deployment", "review", state.Revision, "review-deployment");
        Assert.Equal("reviewed", reviewed.Steps.Single(step => step.Id == "deployment").State);
        Assert.Equal(SetupGuide.Steps.Count, reviewed.Steps.Count);
    }

    // Every step, title and explanation exactly as before for an upgraded installation, in the service and the response.
    private async Task<OnboardingStateSnapshot> AssertUpgradeGuide(OnboardingStateService onboarding)
    {
        var state = await onboarding.GetAsync(_firstUserId);
        Assert.Equal(
            SetupGuide.Steps.Select(step => (step.Id, step.Title, step.Explanation)),
            state.Steps.Select(step => (step.Id, step.Title, step.Explanation)));
        Assert.StartsWith("SquidWTF is no longer available", state.Steps.Single(step => step.Id == "sources").Explanation);
        var payload = Payload(Assert.IsType<OkObjectResult>(
            await Controller(Session(_firstUserId), onboarding).GetStatus()).Value);
        Assert.Equal(SetupGuide.Steps.Count, payload.GetProperty("steps").GetArrayLength());
        return state;
    }

    private async Task AddImportReceipt()
    {
        await using var db = await _factory.CreateDbContextAsync();
        var auditId = Guid.CreateVersion7();
        db.AuditEvents.Add(new AuditEventRecord
        {
            Id = auditId,
            ActorUserId = _firstUserId,
            Category = "configuration",
            Action = "legacy-env.apply",
            Outcome = "succeeded",
            CorrelationId = "onboarding-test",
            DetailsJson = "{}",
            CreatedAt = DateTimeOffset.Parse("2026-07-14T12:30:00Z")
        });
        db.LegacyEnvImports.Add(new LegacyEnvImportRecord
        {
            Id = Guid.CreateVersion7(),
            ActorUserId = _firstUserId,
            AuditEventId = auditId,
            SourceSha256 = new string('a', 64),
            ResultJson = "{}",
            AppliedAt = DateTimeOffset.Parse("2026-07-14T12:30:00Z")
        });
        await db.SaveChangesAsync();
    }

    private AdminAuthSession Session(
        Guid? userId,
        bool administrator = true) => new()
        {
            SessionId = Guid.NewGuid().ToString("N"),
            UserId = userId == _secondUserId ? "second-admin" : "first-admin",
            UserName = "Admin",
            IsAdministrator = administrator,
            BackendType = "jellyfin",
            BackendInstanceId = "fixture",
            AllstarrUserId = userId,
            JellyfinAccessToken = "fixture-token",
            ExpiresAtUtc = DateTime.UtcNow.AddHours(1),
            LastSeenUtc = DateTime.UtcNow
        };

    private string WriteKeyRing()
    {
        var path = Path.Combine(_root, "keyring.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            activeKeyId = "key-1",
            keys = new Dictionary<string, string>
            {
                ["key-1"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            }
        }));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return path;
    }

    private async Task EnableIdentity(Guid userId)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var user = await db.Users.SingleAsync(item => item.Id == userId);
        user.Enabled = true;
        await db.SaveChangesAsync();
    }

    private static UserRecord User(
        Guid id,
        string backendPrincipalId,
        string name,
        bool enabled,
        DateTimeOffset now) => new()
        {
            Id = id,
            BackendType = "jellyfin",
            BackendInstanceId = "fixture",
            BackendPrincipalId = backendPrincipalId,
            DisplayName = name,
            IsAdmin = true,
            Enabled = enabled,
            CreatedAt = now,
            UpdatedAt = now,
            LastSeenAt = now
        };

    private static JsonElement Payload(object? value) =>
        JsonSerializer.SerializeToElement(value);

    public async Task DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class TestFactory(DbContextOptions<AllstarrDbContext> options)
        : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private sealed class FixedClock(DateTimeOffset now) : IPlatformClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }
}
