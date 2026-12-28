using allstarr.Core.Identity;
using allstarr.Core.Capabilities;
using allstarr.Core.Routing;
using allstarr.Core.Operations;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed class PlatformIdentityTests : IAsyncLifetime
{
    private SqliteTestDatabase _database = null!;
    private TestDbContextFactory _factory = null!;
    private DurableStorageState _state = null!;

    public async Task InitializeAsync()
    {
        _database = await SqliteTestDatabase.CreateAsync();
        var storage = new StorageOptions
        {
            DataDirectory = _database.StorageOptions.DataDirectory,
            DatabaseFileName = _database.StorageOptions.DatabaseFileName
        };
        _factory = new TestDbContextFactory(_database.Options);
        _state = new DurableStorageState(storage);
        _state.Set(DurableStorageReadiness.Ready, "fixture");
    }

    [Fact]
    public async Task SignIn_CreatesStableUsersForDistinctBackendPrincipals()
    {
        var options = Options();
        var resolver = Resolver(options);

        var first = await resolver.ResolveAsync(new BackendIdentityDescriptor(
            "Jellyfin",
            "backend-user-1",
            "Listener One"));
        var repeated = await resolver.ResolveAsync(new BackendIdentityDescriptor(
            "Jellyfin",
            "backend-user-1",
            "Listener One Updated"));
        var second = await resolver.ResolveAsync(new BackendIdentityDescriptor(
            "Subsonic",
            "listener-two",
            "Listener Two"));

        Assert.NotNull(first);
        Assert.NotNull(repeated);
        Assert.NotNull(second);
        Assert.Equal(first.UserId, repeated.UserId);
        Assert.NotEqual(first.UserId, second.UserId);
        Assert.Equal("Listener One Updated", repeated.DisplayName);
        await using var context = await _factory.CreateDbContextAsync();
        Assert.Equal(2, await context.Users.CountAsync());
    }

    [Fact]
    public async Task ConcurrentFirstSignIn_CoalescesOneUserAndRefreshesBackendRole()
    {
        var resolver = Resolver(Options());
        var principals = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ =>
            resolver.ResolveAsync(new BackendIdentityDescriptor("Jellyfin", "same-listener", "Listener"))));
        var id = Assert.Single(principals.Select(item => item!.UserId).Distinct());
        var administrator = await resolver.ResolveAsync(new("jellyfin", "same-listener", "Renamed", true));
        Assert.Equal(id, administrator!.UserId);
        Assert.True(administrator.IsAdministrator);
        Assert.Equal("Renamed", administrator.DisplayName);
        var listener = await resolver.ResolveAsync(new("jellyfin", "same-listener", "Renamed", false));
        Assert.False(listener!.IsAdministrator);
        await using var db = await _factory.CreateDbContextAsync();
        var persisted = Assert.Single(await db.Users.ToListAsync());
        Assert.Equal(id, persisted.Id);
        Assert.False(persisted.IsAdmin);
        Assert.True(persisted.Enabled);
        Assert.Equal("jellyfin", persisted.BackendType);
        Assert.Equal("fixture-backend", persisted.BackendInstanceId);
        Assert.Equal("same-listener", persisted.BackendPrincipalId);
        Assert.True(persisted.LastSeenAt >= persisted.CreatedAt);
    }

    [Fact]
    public async Task UnknownProtocolRole_PreservesVerifiedRoleUntilExplicitBackendRefresh()
    {
        var resolver = Resolver(Options());
        var initial = await resolver.ResolveAsync(new("subsonic", "role-listener", "Listener"));
        Assert.NotNull(initial);
        Assert.False(initial.IsAdministrator);

        var administrator = await resolver.ResolveAsync(new("subsonic", "role-listener", "Listener", true));
        Assert.Equal(initial.UserId, administrator!.UserId);
        Assert.True(administrator.IsAdministrator);

        var observed = await resolver.ResolveAsync(new("subsonic", "role-listener", "Listener"));
        Assert.Equal(initial.UserId, observed!.UserId);
        Assert.True(observed.IsAdministrator);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.True((await db.Users.SingleAsync()).IsAdmin);
        }

        var listener = await resolver.ResolveAsync(new("subsonic", "role-listener", "Listener", false));
        Assert.False(listener!.IsAdministrator);
        var laterObserved = await resolver.ResolveAsync(new("subsonic", "role-listener", "Listener"));
        Assert.False(laterObserved!.IsAdministrator);
        await using var verification = await _factory.CreateDbContextAsync();
        Assert.False((await verification.Users.SingleAsync()).IsAdmin);
    }

    [Fact]
    public async Task RepeatedRequests_RecordLastSeenOncePerMinuteButApplyEveryChange()
    {
        var clock = new MovingClock(new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        var resolver = new BackendIdentityResolver(_factory, _state, Options(), clock);
        var created = await resolver.ResolveAsync(new("jellyfin", "seen-listener", "Listener"));
        async Task<UserRecord> Stored()
        {
            await using var db = await _factory.CreateDbContextAsync();
            return await db.Users.AsNoTracking().SingleAsync();
        }

        // A listener's stream links and requests seconds apart only repeat the last-seen time.
        clock.UtcNow = clock.UtcNow.AddSeconds(30);
        Assert.Equal(created!.UserId, (await resolver.ResolveAsync(new("jellyfin", "seen-listener")))!.UserId);
        Assert.Equal(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero), (await Stored()).LastSeenAt);

        // A new name or role is answered at once and stored without waiting a minute. The request waits only briefly
        // for that write, so on a busy machine it can still be under way when the answer is back.
        var renamed = await resolver.ResolveAsync(new("jellyfin", "seen-listener", "Renamed Listener", true));
        Assert.Equal("Renamed Listener", renamed!.DisplayName);
        for (var wait = 0; wait < 250 && (await Stored()).LastSeenAt != clock.UtcNow; wait++) await Task.Delay(20);
        var stored = await Stored();
        Assert.Equal(("Renamed Listener", true, clock.UtcNow), (stored.DisplayName, stored.IsAdmin, stored.LastSeenAt));

        // A minute on, the last-seen time moves again; the request does not wait for that write.
        clock.UtcNow = clock.UtcNow.AddMinutes(2);
        await resolver.ResolveAsync(new("jellyfin", "seen-listener"));
        for (var wait = 0; wait < 250 && (await Stored()).LastSeenAt != clock.UtcNow; wait++) await Task.Delay(20);
        Assert.Equal(clock.UtcNow, (await Stored()).LastSeenAt);
    }

    private sealed class MovingClock(DateTimeOffset now) : IPlatformClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }

    [Fact]
    public async Task SamePrincipalOnDifferentBackendInstances_RemainsDistinct()
    {
        var resolver = Resolver(Options());
        var first = await resolver.ResolveAsync(new("jellyfin", "listener", BackendInstanceId: "one"));
        var other = await resolver.ResolveAsync(new("jellyfin", "listener", BackendInstanceId: "two"));
        Assert.NotEqual(first!.UserId, other!.UserId);
        Assert.Equal("one", first.BackendInstanceId);
        Assert.Equal("two", other.BackendInstanceId);
    }

    [Fact]
    public async Task DisabledMappedUser_IsDenied()
    {
        var resolver = Resolver(Options());
        var principal = await resolver.ResolveAsync(new BackendIdentityDescriptor(
            "Jellyfin",
            "disabled-user"));
        await using (var context = await _factory.CreateDbContextAsync())
        {
            var user = await context.Users.SingleAsync(item => item.Id == principal!.UserId);
            user.Enabled = false;
            await context.SaveChangesAsync();
        }

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            resolver.ResolveAsync(new BackendIdentityDescriptor("Jellyfin", "disabled-user")));
    }

    [Fact]
    public async Task AccountResolution_UsesPersonalBeforeSharedAndRejectsAnotherUsersAccount()
    {
        var resolver = Resolver(Options());
        var first = (await resolver.ResolveAsync(new BackendIdentityDescriptor("Jellyfin", "user-1")))!;
        var second = (await resolver.ResolveAsync(new BackendIdentityDescriptor("Jellyfin", "user-2")))!;
        var firstAccount = Account("applemusic", ProviderAccountScope.Personal, first.UserId);
        var secondAccount = Account("applemusic", ProviderAccountScope.Personal, second.UserId);
        var global = Account("applemusic", ProviderAccountScope.Shared, null);
        await AddAccounts(firstAccount, secondAccount, global);
        var accountResolver = new ProviderAccountResolver(_factory);

        var resolved = await accountResolver.ResolveAsync(new ProviderAccountResolutionRequest(
            first,
            "applemusic",
            "personal-library"));

        Assert.NotNull(resolved);
        Assert.Equal(firstAccount.Id, resolved.Account.Id);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => accountResolver.ResolveAsync(
            new ProviderAccountResolutionRequest(
                first,
                "applemusic",
                "personal-library",
                secondAccount.Id)));
    }

    [Fact]
    public async Task SharedAccounts_AreAvailableForEveryUserAndCapability()
    {
        var identities = Resolver(Options());
        var user = (await identities.ResolveAsync(new BackendIdentityDescriptor("Jellyfin", "listener")))!;
        var shared = Account("spotify", ProviderAccountScope.Shared, null);
        await AddAccounts(shared);
        var resolver = new ProviderAccountResolver(_factory);
        foreach (var capability in new[] { "streaming", "download", "playlist", "scrobbling", "favorites", "personal-library" })
        {
            var resolved = await resolver.ResolveAsync(new(user, "spotify", capability));
            Assert.Equal(shared.Id, resolved!.Account.Id);
            Assert.Equal("shared_account", resolved.Reason);
            Assert.Equal(shared.Id, (await resolver.ResolveAsync(new(user, "spotify", capability, shared.Id)))!.Account.Id);
        }
    }

    [Fact]
    public async Task PersonalAccount_PrecedesSharedForDownloadsAndFallsBackWhenDisabled()
    {
        var identities = Resolver(Options());
        var user = (await identities.ResolveAsync(new BackendIdentityDescriptor("Jellyfin", "listener")))!;
        var personal = Account("qobuz", ProviderAccountScope.Personal, user.UserId);
        var shared = Account("qobuz", ProviderAccountScope.Shared, null);
        await AddAccounts(shared, personal);
        var resolver = new ProviderAccountResolver(_factory);
        foreach (var capability in new[] { "download", "playlist" })
            Assert.Equal(personal.Id, (await resolver.ResolveAsync(new(user, "qobuz", capability)))!.Account.Id);
        await using var db = await _factory.CreateDbContextAsync();
        var current = await db.ProviderAccounts.SingleAsync(item => item.Id == personal.Id);
        current.Enabled = false;
        await db.SaveChangesAsync();
        Assert.Equal(shared.Id, (await resolver.ResolveAsync(new(user, "qobuz", "download")))!.Account.Id);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => resolver.ResolveAsync(new(user, "qobuz", "download", personal.Id)));
    }

    [Fact]
    public async Task AccountResolution_FiltersUnsupportedScopesAndRevokedCredentialsBeforeFallback()
    {
        var identities = Resolver(Options());
        var user = (await identities.ResolveAsync(new BackendIdentityDescriptor("Jellyfin", "listener")))!;
        var personal = Account("fixture-extension", ProviderAccountScope.Personal, user.UserId);
        var shared = Account("fixture-extension", ProviderAccountScope.Shared, null);
        await AddAccounts(personal, shared);
        var resolver = new ProviderAccountResolver(_factory);
        Assert.Equal(shared.Id, (await resolver.ResolveAsync(new(user, "fixture-extension", "streaming",
            AllowedScopes: [ProviderAccountScope.Shared])))!.Account.Id);
        Assert.Null(await resolver.ResolveAsync(new(user, "fixture-extension", "streaming",
            AllowedScopes: [ProviderAccountScope.Shared], AllowSharedAccount: false)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => resolver.ResolveAsync(new(user,
            "fixture-extension", "streaming", personal.Id, AllowedScopes: [ProviderAccountScope.Shared])));
        await using var db = await _factory.CreateDbContextAsync();
        var secretId = Guid.CreateVersion7();
        db.SecretReferences.Add(new()
        {
            Id = secretId,
            UserId = user.UserId,
            Purpose = $"provider-account:fixture-extension:{personal.Id:N}",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RevokedAt = DateTimeOffset.UtcNow
        });
        (await db.ProviderAccounts.SingleAsync(item => item.Id == personal.Id)).SecretReferenceId = secretId;
        await db.SaveChangesAsync();
        Assert.Equal(shared.Id, (await resolver.ResolveAsync(new(user, "fixture-extension", "streaming")))!.Account.Id);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => resolver.ResolveAsync(new(user,
            "fixture-extension", "streaming", personal.Id)));
    }

    [Theory]
    [InlineData("deezer", ProviderRouteHealthState.Unauthorized, false)]
    [InlineData("fixture-extension", ProviderRouteHealthState.Degraded, false)]
    [InlineData("fixture-extension", ProviderRouteHealthState.Healthy, true)]
    public async Task Routing_PreservesPersonalPriorityAndHonorsExplicitSelection(
        string provider, ProviderRouteHealthState personalHealth, bool circuitOpen)
    {
        var identities = Resolver(Options());
        var user = (await identities.ResolveAsync(new BackendIdentityDescriptor("Jellyfin", "listener")))!;
        var personal = Account(provider, ProviderAccountScope.Personal, user.UserId);
        var shared = Account(provider, ProviderAccountScope.Shared, null);
        await AddAccounts(personal, shared);
        var routes = new DurableProviderRouteAccountResolver(new ProviderAccountResolver(_factory),
            new AccountHealth(personal.Id, personalHealth, circuitOpen));
        var actor = new ProviderActorContext(ProviderActorKind.User, user.UserId,
            new ProviderBackendPrincipal("jellyfin", "fixture", "listener"));
        var request = new ProviderRouteAccountRequest(actor, provider, ProviderCapabilityKind.Streaming,
            null, [ProviderAccountScope.Personal, ProviderAccountScope.Shared]);
        Assert.Equal(personal.Id, (await routes.ResolveAsync(request))!.Account.AccountId);
        Assert.Equal(personal.Id, (await routes.ResolveAsync(request with { RequestedAccountId = personal.Id }))!.Account.AccountId);
    }

    // A sign-in the service refused answers nothing until it is renewed, so the household's working one takes over. The
    // listener's playlists never move to another account, and naming an account still means that account.
    [Theory]
    [InlineData(ProviderCapabilityKind.Lyrics, true)]
    [InlineData(ProviderCapabilityKind.Metadata, true)]
    [InlineData(ProviderCapabilityKind.Streaming, true)]
    [InlineData(ProviderCapabilityKind.Download, true)]
    [InlineData(ProviderCapabilityKind.Playlist, false)]
    public async Task Routing_ARefusedPersonalSignInGivesWayToAWorkingHouseholdOne(ProviderCapabilityKind capability, bool moves)
    {
        var user = (await Resolver(Options()).ResolveAsync(new BackendIdentityDescriptor("Jellyfin", "listener")))!;
        var personal = Account("musixmatch", ProviderAccountScope.Personal, user.UserId);
        var shared = Account("musixmatch", ProviderAccountScope.Shared, null);
        await AddAccounts(personal, shared);
        var clock = new MovingClock(DateTimeOffset.UtcNow);
        var health = new allstarr.Core.Health.ProviderRuntimeHealth(new(), clock);
        var routes = new DurableProviderRouteAccountResolver(new ProviderAccountResolver(_factory), new RuntimeProviderRouteHealthSource(health));
        var request = new ProviderRouteAccountRequest(new ProviderActorContext(ProviderActorKind.User, user.UserId,
            new ProviderBackendPrincipal("jellyfin", "fixture", "listener")), "musixmatch", capability, null,
            [ProviderAccountScope.Personal, ProviderAccountScope.Shared]);
        async Task<Guid> Chosen() => (await routes.ResolveAsync(request))!.Account.AccountId;
        void Answer(ProviderAccountRecord account, bool works) => health.Record(
            allstarr.Core.Providers.ProviderRuntimeStatusKey.CreateManaged("musixmatch", capability.ToString(), account.Id),
            account.Revision, works, 100, works ? null : "account-needs-reauthentication");

        Assert.Equal(personal.Id, await Chosen());
        Answer(personal, works: false);
        Assert.Equal(moves ? shared.Id : personal.Id, await Chosen());
        // It stays refused after the short memory for ordinary failures has run out.
        clock.UtcNow += TimeSpan.FromHours(3);
        Assert.Equal(moves ? shared.Id : personal.Id, await Chosen());
        Assert.Equal(personal.Id, (await routes.ResolveAsync(request with { RequestedAccountId = personal.Id }))!.Account.AccountId);

        // With no working sign-in left, the listener's own stays the one to renew.
        Answer(shared, works: false);
        Assert.Equal(personal.Id, await Chosen());
        Answer(shared, works: true);

        // Signing in again raises the revision and brings the listener's own account back.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.ProviderAccounts.SingleAsync(item => item.Id == personal.Id)).Revision++;
            await db.SaveChangesAsync();
        }
        Assert.Equal(personal.Id, await Chosen());
    }

    // A lyrics source that can also be asked without an account is, when every sign-in it has was refused.
    [Theory]
    [InlineData(ProviderAccountRequirement.Optional, true)]
    [InlineData(ProviderAccountRequirement.Required, false)]
    public async Task Routing_LyricsWithoutAWorkingSignInAskWithoutAnAccountWhenTheSourceAllowsIt(
        ProviderAccountRequirement requirement, bool withoutAccount)
    {
        var user = (await Resolver(Options()).ResolveAsync(new BackendIdentityDescriptor("Jellyfin", "listener")))!;
        var personal = Account("musixmatch", ProviderAccountScope.Personal, user.UserId);
        await AddAccounts(personal);
        var health = new allstarr.Core.Health.ProviderRuntimeHealth();
        health.Record(allstarr.Core.Providers.ProviderRuntimeStatusKey.CreateManaged("musixmatch", "lyrics", personal.Id),
            personal.Revision, false, 100, "account-needs-reauthentication");
        var registry = new ProviderRegistry([new ProviderRegistration(new ProviderDescriptor(
            "musixmatch", "Musixmatch", "Musixmatch", ProviderOrigin.BuiltIn, "1", "1",
            [new ProviderCapabilityDescriptor(ProviderCapabilityKind.Lyrics, ProviderCapabilitySupportState.ConfiguredOnly,
                requirement, "1", [], [ProviderAccountScope.Personal, ProviderAccountScope.Shared])], new ProviderPermissionDescriptor()))]);
        var routes = new DurableProviderRouteAccountResolver(new ProviderAccountResolver(_factory),
            new RuntimeProviderRouteHealthSource(health), registry);
        var chosen = await routes.ResolveAsync(new ProviderRouteAccountRequest(new ProviderActorContext(ProviderActorKind.User,
            user.UserId, new ProviderBackendPrincipal("jellyfin", "fixture", "listener")), "musixmatch", ProviderCapabilityKind.Lyrics,
            null, [ProviderAccountScope.Personal, ProviderAccountScope.Shared]));

        if (withoutAccount) Assert.Null(chosen);
        else Assert.Equal(personal.Id, chosen!.Account.AccountId);
    }

    private sealed class AccountHealth(Guid personalId, ProviderRouteHealthState state, bool circuitOpen)
        : IProviderRouteHealthSource
    {
        public ProviderRouteHealthSnapshot Get(string providerId, Guid? providerAccountId, ProviderCapabilityKind capability) =>
            providerAccountId == personalId ? new(state, circuitOpen) : new(ProviderRouteHealthState.Healthy, false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovedAccounts_AreExcludedFromProviderRoutingAndAudienceChecks(bool enabled)
    {
        var identities = Resolver(Options());
        var user = (await identities.ResolveAsync(new BackendIdentityDescriptor("Jellyfin", "listener")))!;
        var other = (await identities.ResolveAsync(new BackendIdentityDescriptor("Jellyfin", "other")))!;
        var personal = Account("spotify", ProviderAccountScope.Personal, user.UserId);
        var shared = Account("spotify", ProviderAccountScope.Shared, null);
        var otherPersonal = Account("spotify", ProviderAccountScope.Personal, other.UserId);
        foreach (var account in new[] { personal, shared, otherPersonal })
        {
            account.Enabled = enabled;
            account.SettingsJson = """{"__removed":true}""";
        }
        await AddAccounts(personal, shared, otherPersonal);
        var resolver = new ProviderAccountResolver(_factory);
        var routes = new DurableProviderRouteAccountResolver(resolver,
            new AccountHealth(personal.Id, ProviderRouteHealthState.Healthy, false));
        var actor = new ProviderActorContext(ProviderActorKind.User, user.UserId,
            new ProviderBackendPrincipal("jellyfin", "fixture", "listener"));
        var request = new ProviderRouteAccountRequest(actor, "spotify", ProviderCapabilityKind.Streaming, null);

        Assert.Empty(await resolver.ResolveCandidatesAsync(new(user, "spotify", "streaming")));
        Assert.Null(await routes.ResolveAsync(request));
        Assert.False(await resolver.HasOtherPersonalAccountAsync(user.UserId, "spotify"));
        Assert.False(await resolver.HasOtherPersonalAccountAsync(user.UserId, "spotify", accountId: otherPersonal.Id));
        foreach (var account in new[] { personal, shared })
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => routes.ResolveAsync(request with { RequestedAccountId = account.Id }));

        var fresh = Account("spotify", ProviderAccountScope.Shared, null);
        await AddAccounts(fresh);
        Assert.Equal(fresh.Id, (await routes.ResolveAsync(request))!.Account.AccountId);
    }

    [Fact]
    public async Task AccountOwnership_AdministratorCannotImpersonateOwner()
    {
        var identities = Resolver(Options());
        var a = (await identities.ResolveAsync(new BackendIdentityDescriptor("Jellyfin", "a")))!;
        var b = (await identities.ResolveAsync(new BackendIdentityDescriptor("Jellyfin", "b")))!;
        var personal = Account("deezer", ProviderAccountScope.Personal, a.UserId);
        await AddAccounts(personal);
        var resolver = new ProviderAccountResolver(_factory);
        Assert.Equal(personal.Id, (await resolver.ResolveAsync(new(a, "deezer", "metadata")))!.Account.Id);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => resolver.ResolveAsync(
            new(b with { IsAdministrator = true }, "deezer", "metadata", personal.Id)));
    }

    [Fact]
    public async Task ManagedDiagnosticAccount_RequiresAdministratorAndExplicitSelection()
    {
        var identities = Resolver(Options());
        var administrator = (await identities.ResolveAsync(new BackendIdentityDescriptor(
            "Jellyfin", "diagnostic-admin", IsAdministrator: true)))!;
        var owner = (await identities.ResolveAsync(new BackendIdentityDescriptor(
            "Jellyfin", "diagnostic-owner")))!;
        var personal = Account("qobuz", ProviderAccountScope.Personal, owner.UserId);
        await AddAccounts(personal);

        var routes = new DurableProviderRouteAccountResolver(
            new ProviderAccountResolver(_factory),
            new AccountHealth(personal.Id, ProviderRouteHealthState.Healthy, false));
        var adminActor = new ProviderActorContext(
            ProviderActorKind.Administrator,
            administrator.UserId,
            new ProviderBackendPrincipal("jellyfin", "fixture", "diagnostic-admin"));
        var listenerActor = new ProviderActorContext(
            ProviderActorKind.User,
            administrator.UserId,
            new ProviderBackendPrincipal("jellyfin", "fixture", "diagnostic-admin"));

        var defaultAdminRequest = new ProviderRouteAccountRequest(
            adminActor, "qobuz", ProviderCapabilityKind.Streaming, personal.Id);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => routes.ResolveAsync(defaultAdminRequest));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => routes.ResolveAsync(
            new ProviderRouteAccountRequest(
                listenerActor, "qobuz", ProviderCapabilityKind.Streaming, personal.Id)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => routes.ResolveAsync(
            defaultAdminRequest with { AllowManagedDiagnosticAccount = true, Actor = listenerActor }));

        var automatic = await routes.ResolveAsync(defaultAdminRequest with
        {
            RequestedAccountId = null,
            AllowManagedDiagnosticAccount = true
        });
        Assert.Null(automatic);

        var resolved = await routes.ResolveAsync(defaultAdminRequest with
        {
            AllowManagedDiagnosticAccount = true
        });
        Assert.NotNull(resolved);
        Assert.Equal(personal.Id, resolved.Account.AccountId);
        Assert.Equal(owner.UserId, resolved.Account.OwnerUserId);
    }

    private BackendIdentityResolver Resolver(IdentityOptions options) => new(
        _factory,
        _state,
        options,
        new SystemPlatformClock());

    private static IdentityOptions Options() => new() { BackendInstanceId = "fixture-backend" };

    private static ProviderAccountRecord Account(
        string provider,
        ProviderAccountScope scope,
        Guid? ownerId) => new()
        {
            Id = Guid.CreateVersion7(),
            ProviderId = provider,
            DisplayName = $"{provider} fixture",
            OwnerUserId = ownerId,
            Enabled = true,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

    private async Task AddAccounts(params ProviderAccountRecord[] accounts)
    {
        await using var context = await _factory.CreateDbContextAsync();
        context.ProviderAccounts.AddRange(accounts);
        await context.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await _database.DisposeAsync();

    private sealed class TestDbContextFactory(DbContextOptions<AllstarrDbContext> options)
        : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);

        public Task<AllstarrDbContext> CreateDbContextAsync(
            CancellationToken cancellationToken = default) => Task.FromResult(new AllstarrDbContext(options));
    }
}
