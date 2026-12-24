using System.Collections.Immutable;
using allstarr.Controllers;
using allstarr.Core.Capabilities;
using allstarr.Core.Configuration;
using allstarr.Core.Identity;
using allstarr.Core.Intelligence;
using allstarr.Core.Operations;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;

namespace allstarr.Tests;

public sealed class OnboardingFirstVisitTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-07-14T12:00:00Z");
    private static readonly string[] AllSteps = ["apps", "account", "playlist", "artists"];
    private readonly Guid _listener = Guid.CreateVersion7(), _other = Guid.CreateVersion7();
    private readonly ProviderAccountOptions _accounts = new();
    private ProviderUseMode _serviceMode = ProviderUseMode.Automatic;
    private SqliteTestDatabase _database = null!;
    private IDbContextFactory<AllstarrDbContext> _factory = null!;
    private OnboardingStateService _onboarding = null!;

    public async Task InitializeAsync()
    {
        _database = await SqliteTestDatabase.CreateAsync();
        _factory = new TestFactory(_database.Options);
        _onboarding = new OnboardingStateService(_factory, new FixedClock());
        await using var db = await _factory.CreateDbContextAsync();
        db.Users.AddRange(User(_listener, "avery"), User(_other, "robin"));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task ANewListener_SeesEveryStepInOrder_AndReadingAgainChangesNothing()
    {
        var first = await ReadAsync();
        Assert.True(first.Show);
        Assert.Equal(AllSteps, first.Steps.Select(step => step.Id));
        Assert.All(first.Steps, step => Assert.Equal("pending", step.State));

        var revision = (await StateAsync())!.Revision;
        Assert.True((await ReadAsync()).Show);
        Assert.Equal(revision, (await StateAsync())!.Revision);
    }

    [Fact]
    public async Task EachStep_TicksItselfFromWhatTheListenerDid_WhereverTheyDidIt()
    {
        await ReadAsync();
        await AddAsync(Play("North", "import"), Account(_listener, removed: true), Account(null), Account(_other), Link(_other));
        Assert.All((await ReadAsync()).Steps, step => Assert.Equal("pending", step.State));

        await AddAsync(Play("North"));
        await AssertDone("apps");
        await AddAsync(Account(_listener));
        await AssertDone("apps", "account");
        await PickArtistsAsync("North");
        await AssertDone("apps", "account", "artists");
        await PickArtistsAsync();
        await AssertDone("apps", "account");
        await PickArtistsAsync("North", "Cedar");
        await AddAsync(Link(_listener));

        var finished = await ReadAsync();
        Assert.False(finished.Show);
        Assert.All(finished.Steps, step => Assert.Equal("done", step.State));
    }

    [Fact]
    public async Task FinishedSteps_StayAwayForGood_EvenAcrossRestartsAndWhenOneComesUndone()
    {
        await ReadAsync();
        await AddAsync(Play("North"), Account(_listener), Link(_listener));
        Assert.False((await ActAsync("skip", "artists")).Show);
        Assert.Empty((await ReadAsync()).Steps);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.ProviderAccounts.RemoveRange(db.ProviderAccounts);
            await db.SaveChangesAsync();
        }
        _onboarding = new OnboardingStateService(_factory, new FixedClock());
        var later = await ReadAsync();
        Assert.False(later.Show);
        Assert.Empty(later.Steps);
        // Only for the listener who finished them.
        Assert.True((await ReadAsync(_other)).Show);
    }

    [Fact]
    public async Task ASkippedStep_CanBeBroughtBack_AndHiddenStepsCanBeShownAgain()
    {
        var skipped = await ActAsync("skip", "playlist");
        Assert.True(skipped.Show);
        Assert.Equal("skipped", skipped.Steps.Single(step => step.Id == "playlist").State);
        Assert.All((await ReadAsync(_other)).Steps, step => Assert.Equal("pending", step.State));
        Assert.Equal("pending", (await ActAsync("reset", "playlist")).Steps.Single(step => step.Id == "playlist").State);

        Assert.False((await ActAsync("hide")).Show);
        Assert.False((await ReadAsync()).Show);
        // A tab left open from before can't bring back what was hidden in another.
        Assert.False((await ActAsync("skip", "playlist")).Show);
        var shown = await ActAsync("show");
        Assert.True(shown.Show);
        Assert.Equal("skipped", shown.Steps.Single(step => step.Id == "playlist").State);
    }

    [Theory]
    [InlineData(false, ProviderUseMode.Automatic)]
    [InlineData(true, ProviderUseMode.Off)]
    public async Task TheAccountStep_IsNotThereWhenTheHouseholdOrItsServicesDontAllowOne(bool allowed, ProviderUseMode mode)
    {
        _accounts.ListenersCanConnectOwnAccounts = allowed;
        _serviceMode = mode;
        Assert.Equal(["apps", "playlist", "artists"], (await ReadAsync()).Steps.Select(step => step.Id));
        await ActAsync("skip", "playlist");
        await ActAsync("skip", "artists");
        // Nothing is left to do without it.
        Assert.False((await ActAsync("skip", "apps")).Show);
    }

    [Fact]
    public async Task AServiceOnlyTheHouseholdCanConnect_GivesNoAccountStep()
    {
        var shared = Service("household-radio", ProviderAccountScope.Shared);
        var signed = Service("signed-radio", ProviderAccountScope.Personal, ProviderAccountScope.Shared) with { UsesSignedSession = true };
        Assert.DoesNotContain((await ReadAsync(services: [shared, signed])).Steps, step => step.Id == "account");
        Assert.Contains((await ReadAsync(services: [shared, signed, Service("radio", ProviderAccountScope.Personal)])).Steps,
            step => step.Id == "account");
    }

    [Fact]
    public async Task SomeoneWhoWasListeningAlready_IsNotOnAFirstVisit()
    {
        await AddAsync([.. Enumerable.Range(0, 20).Select(index => Play($"Artist {index}"))]);
        var existing = await ReadAsync();
        Assert.False(existing.Show);
        Assert.Empty(existing.Steps);

        // The same history gathered while the steps are up only ticks two of them.
        Assert.True((await ReadAsync(_other)).Show);
        await AddAsync([.. Enumerable.Range(0, 20).Select(index => Play($"Artist {index}", owner: _other))]);
        var newcomer = await ReadAsync(_other);
        Assert.True(newcomer.Show);
        Assert.Equal(["apps", "artists"], newcomer.Steps.Where(step => step.State == "done").Select(step => step.Id));
    }

    [Fact]
    public async Task AnAdministrator_GetsNoStepsAndNothingIsWritten()
    {
        var result = Assert.IsType<OkObjectResult>(await GetAsync(Session(_listener, administrator: true)));
        Assert.Equal(FirstVisitSnapshot.None, result.Value);
        Assert.IsType<OkObjectResult>(await SetAsync(Session(_listener, administrator: true), new("skip", "apps")));
        Assert.Null(await StateAsync());
        Assert.IsType<UnauthorizedObjectResult>(await GetAsync(null));
        Assert.Equal(403, Assert.IsType<ObjectResult>(await GetAsync(Session(null))).StatusCode);
    }

    [Fact]
    public async Task AListenerWhoBecomesAdministrator_StartsTheSetupGuideFromScratch()
    {
        await ActAsync("skip", "apps");
        await ActAsync("hide");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.Users.SingleAsync(user => user.Id == _listener)).IsAdmin = true;
            await db.SaveChangesAsync();
        }

        var guide = await _onboarding.GetAsync(_listener);
        Assert.False(guide.Completed);
        Assert.True(guide.ShouldRedirectToSetup);
        Assert.Empty(guide.CompletedSteps);
        Assert.Empty(guide.SkippedSteps);
        Assert.All(guide.Steps, step => Assert.Equal("pending", step.State));

        // The guide's own progress leaves the listener's choice alone, and takes the row over.
        var reviewed = await _onboarding.SetStepAsync(_listener, "sources", "review", guide.Revision, "review-sources");
        Assert.Equal(["sources"], reviewed.CompletedSteps);
        var state = await StateAsync();
        Assert.Equal("setup-guide", state!.CompletionSource);
        Assert.False((await ReadAsync()).Show);
    }

    [Theory]
    [InlineData("skip", "unknown", "unknown_step")]
    [InlineData("skip", null, "unknown_step")]
    [InlineData("done", "apps", "invalid_step_action")]
    public async Task UnknownChanges_AreRefusedWithoutBeingSaved(string action, string? step, string code)
    {
        var refused = Assert.IsType<ConflictObjectResult>(await SetAsync(Session(_listener), new(action, step)));
        Assert.Equal(code, refused.Value!.GetType().GetProperty("code")!.GetValue(refused.Value));
        Assert.Null(await StateAsync());
    }

    private async Task AssertDone(params string[] expected)
    {
        var answer = await ReadAsync();
        Assert.True(answer.Show);
        Assert.Equal(expected.Order(), answer.Steps.Where(step => step.State == "done").Select(step => step.Id).Order());
    }

    private async Task<FirstVisitSnapshot> ReadAsync(Guid? user = null, ProviderDescriptor[]? services = null) =>
        Assert.IsType<FirstVisitSnapshot>(Assert.IsType<OkObjectResult>(await GetAsync(Session(user ?? _listener), services)).Value);

    private async Task<FirstVisitSnapshot> ActAsync(string action, string? step = null) =>
        Assert.IsType<FirstVisitSnapshot>(Assert.IsType<OkObjectResult>(await SetAsync(Session(_listener), new(action, step))).Value);

    private Task<IActionResult> GetAsync(AdminAuthSession? session, ProviderDescriptor[]? services = null) =>
        Controller(session).GetFirstVisit(_accounts, Registry(services), Policies());

    private Task<IActionResult> SetAsync(AdminAuthSession? session, OnboardingController.FirstVisitRequest request) =>
        Controller(session).SetFirstVisit(request, _accounts, Registry(null), Policies());

    private OnboardingController Controller(AdminAuthSession? session)
    {
        var context = new DefaultHttpContext();
        if (session != null) context.Items[AdminAuthSessionService.HttpContextSessionItemKey] = session;
        return new(_onboarding, null!) { ControllerContext = new() { HttpContext = context } };
    }

    private static IProviderRegistry Registry(ProviderDescriptor[]? services) =>
        new ProviderRegistry((services ?? [Service("radio", ProviderAccountScope.Personal)]).Select(item => new ProviderRegistration(item)));

    private static ProviderDescriptor Service(string id, params ProviderAccountScope[] scopes) => new(id, id, id, ProviderOrigin.Extension,
        "1", "1", [new ProviderCapabilityDescriptor(ProviderCapabilityKind.Metadata, ProviderCapabilitySupportState.ConfiguredOnly,
            ProviderAccountRequirement.Required, "1", [], scopes)], new ProviderPermissionDescriptor(), entryPoint: "index.js");

    private IEffectiveProviderPolicyResolver Policies()
    {
        var policies = new Mock<IEffectiveProviderPolicyResolver>();
        policies.Setup(item => item.ResolveForUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(
            new EffectiveProviderPolicySnapshot(ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty,
                ImmutableHashSet<string>.Empty, "High", 0.07)
            { ProviderModes = ImmutableDictionary<string, ProviderUseMode>.Empty.Add("radio", _serviceMode) });
        return policies.Object;
    }

    private async Task PickArtistsAsync(params string[] names) =>
        await new DurableRuntimeSettingsService(_factory, new ConfigurationBuilder().Build(), new FixedClock(), new RuntimeSettingsChangeSignal())
            .UpdateStartingArtistsAsync(_listener, names);

    private async Task AddAsync(params object[] records)
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.AddRange(records);
        await db.SaveChangesAsync();
    }

    private async Task<OnboardingStateRecord?> StateAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        return await db.OnboardingStates.AsNoTracking().SingleOrDefaultAsync(item => item.UserId == _listener);
    }

    private static UserRecord User(Guid id, string name) => new()
    {
        Id = id,
        BackendType = "jellyfin",
        BackendInstanceId = "fixture",
        BackendPrincipalId = name,
        DisplayName = name,
        CreatedAt = Now,
        UpdatedAt = Now,
        LastSeenAt = Now
    };

    private ListeningEventRecord Play(string artist, string source = "protocol", Guid? owner = null) => new()
    {
        Id = Guid.CreateVersion7(),
        OwnerUserId = owner ?? _listener,
        Protocol = "jellyfin",
        BackendInstanceId = "fixture",
        OccurrenceKey = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
        State = ListeningEventState.Completed,
        ListenedAt = Now,
        UpdatedAt = Now,
        SourceKind = source,
        TrackReference = "song",
        Title = "Song",
        Artist = artist
    };

    private static ProviderAccountRecord Account(Guid? owner, bool removed = false) => new()
    {
        Id = Guid.CreateVersion7(),
        OwnerUserId = owner,
        ProviderId = "radio",
        DisplayName = "Radio",
        Enabled = true,
        SettingsJson = removed ? """{"__removed":true}""" : "{}",
        CreatedAt = Now,
        UpdatedAt = Now,
        Revision = 1
    };

    private static PlaylistLinkRecord Link(Guid owner) => new()
    {
        Id = Guid.CreateVersion7(),
        OwnerUserId = owner,
        SourceProviderId = "radio",
        SourcePlaylistId = "playlist",
        SourcePlaylistIdHash = new string('a', 64),
        TargetProtocol = "jellyfin",
        TargetBackendInstanceId = "fixture",
        RuleVersion = "1",
        PolicyVersion = "1",
        CreatedAt = Now,
        UpdatedAt = Now,
        Revision = 1
    };

    private static AdminAuthSession Session(Guid? user, bool administrator = false) => new()
    {
        SessionId = Guid.NewGuid().ToString("N"),
        UserId = "avery",
        UserName = "Avery",
        IsAdministrator = administrator,
        BackendType = "jellyfin",
        BackendInstanceId = "fixture",
        AllstarrUserId = user,
        JellyfinAccessToken = "fixture-token",
        ExpiresAtUtc = DateTime.UtcNow.AddHours(1),
        LastSeenUtc = DateTime.UtcNow
    };

    public async Task DisposeAsync() => await _database.DisposeAsync();

    private sealed class TestFactory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
    }

    private sealed class FixedClock : IPlatformClock
    {
        public DateTimeOffset UtcNow => Now;
    }
}
