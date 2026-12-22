using allstarr.Core.Operations;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace allstarr.Tests;

public sealed class PersonalListeningPreferencesTests : IAsyncLifetime
{
    private SqliteTestDatabase _database = null!;
    private TestFactory _factory = null!;
    private FakeClock _clock = null!;
    private Guid _userA;
    private Guid _userB;
    private Guid _disabledUser;
    private Guid _missingUser;

    public async Task InitializeAsync()
    {
        _database = await SqliteTestDatabase.CreateAsync();
        _factory = new(_database.Options);
        var now = DateTimeOffset.Parse("2026-10-08T12:00:00Z");
        _clock = new(now);
        _userA = Guid.CreateVersion7();
        _userB = Guid.CreateVersion7();
        _disabledUser = Guid.CreateVersion7();
        _missingUser = Guid.CreateVersion7();

        await using var db = await _factory.CreateDbContextAsync();
        db.Users.AddRange(
            User(_userA, "listener-a", "Listener A", isAdmin: false, enabled: true, now: now),
            User(_userB, "settings-admin", "Settings Admin", isAdmin: true, enabled: true, now: now),
            User(_disabledUser, "disabled", "Disabled", isAdmin: false, enabled: false, now: now));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task HouseholdCleanOnlyCannotBeLoosenedByPersonalOverridesOrReset()
    {
        var service = CreateService();
        var initial = await service.GetPreferencesAsync(_userA);
        var personal = await service.UpdatePreferencesAsync(_userA, new("All"), initial.Revision);
        await service.ApplyBatchAsync([new(ListeningPreferenceKeys.ExplicitFilter, "CleanOnly")], "fixture", _userB);

        var restricted = await service.GetPreferencesAsync(_userA);
        Assert.Equal("CleanOnly", restricted.Values.ExplicitFilter);
        Assert.NotEqual(personal.Revision, restricted.Revision);
        var updated = await service.UpdatePreferencesAsync(_userA, new("ExplicitOnly"), restricted.Revision);
        Assert.Equal("CleanOnly", updated.Values.ExplicitFilter);
        Assert.Equal("CleanOnly", (await new EffectiveProviderPolicyResolver(service).ResolveForUserAsync(_userA)).Preferences.ExplicitFilter);
        var reset = await service.UpdatePreferencesAsync(_userA, null, updated.Revision);
        Assert.Equal("CleanOnly", reset.Values.ExplicitFilter);
        Assert.Equal("CleanOnly", (await service.GetPreferencesAsync(_userB)).Values.ExplicitFilter);

        await service.ApplyBatchAsync([new(ListeningPreferenceKeys.ExplicitFilter, "All",
            (await service.GetAsync(ListeningPreferenceKeys.ExplicitFilter)).Revision)], "fixture", _userB);
        var unrestricted = await service.GetPreferencesAsync(_userA);
        var stricter = await service.UpdatePreferencesAsync(_userA, new("CleanOnly"), unrestricted.Revision);
        Assert.Equal("CleanOnly", stricter.Values.ExplicitFilter);
        Assert.Equal("All", (await service.GetPreferencesAsync(_userB)).Values.ExplicitFilter);
    }

    [Fact]
    public async Task AdministratorLockPersistsAndOnlyRestrictsTheSelectedListener()
    {
        var service = CreateService();
        var initial = await service.GetPreferencesAsync(_userA);
        var personal = await service.UpdatePreferencesAsync(_userA,
            new("ExplicitOnly", false, false), initial.Revision);

        var locked = await service.UpdateCleanOnlyLockAsync(_userA, true, personal.Revision, _userB);
        var restored = await CreateService().GetPreferencesAsync(_userA);

        Assert.True(locked.CleanOnlyLocked);
        Assert.Equal("CleanOnly", locked.Values.ExplicitFilter);
        Assert.Equal("All", locked.HouseholdDefaults.ExplicitFilter);
        Assert.NotEqual(personal.Revision, locked.Revision);
        Assert.Equal(locked.Revision, restored.Revision);
        Assert.True(restored.CleanOnlyLocked);
        Assert.Equal("CleanOnly", restored.Values.ExplicitFilter);
        Assert.Equal("CleanOnly", (await new EffectiveProviderPolicyResolver(CreateService())
            .ResolveForUserAsync(_userA)).Preferences.ExplicitFilter);
        Assert.False((await service.GetPreferencesAsync(_userB)).CleanOnlyLocked);
        Assert.Equal("All", (await service.GetPreferencesAsync(_userB)).Values.ExplicitFilter);
        Assert.False((await service.GetPreferencesAsync(null)).CleanOnlyLocked);
        Assert.Equal("All", (await service.GetPreferencesAsync(null)).Values.ExplicitFilter);
    }

    [Fact]
    public async Task ListenerUpdatesAndResetPreserveTheAdministratorLock()
    {
        var service = CreateService();
        var initial = await service.GetPreferencesAsync(_userA);
        var locked = await service.UpdateCleanOnlyLockAsync(_userA, true, initial.Revision, _userB);
        var updated = await service.UpdatePreferencesAsync(_userA,
            new("All", false, false), locked.Revision);
        var reset = await service.UpdatePreferencesAsync(_userA, null, updated.Revision);

        Assert.True(updated.CleanOnlyLocked);
        Assert.Equal("CleanOnly", updated.Values.ExplicitFilter);
        Assert.True(reset.CleanOnlyLocked);
        Assert.False(reset.UsesHouseholdDefaults);
        Assert.Equal("CleanOnly", reset.Values.ExplicitFilter);
        Assert.NotEqual(updated.Revision, reset.Revision);

        var unlocked = await service.UpdateCleanOnlyLockAsync(_userA, false, reset.Revision, _userB);
        Assert.False(unlocked.CleanOnlyLocked);
        Assert.True(unlocked.UsesHouseholdDefaults);
        Assert.Equal("All", unlocked.Values.ExplicitFilter);
        Assert.NotEqual(reset.Revision, unlocked.Revision);
        Assert.NotEqual(initial.Revision, unlocked.Revision);
        Assert.False((await CreateService().GetPreferencesAsync(_userA)).CleanOnlyLocked);
    }

    [Fact]
    public async Task LockChangesInvalidateListenerAndAdministratorRevisions()
    {
        var service = CreateService();
        var initial = await service.GetPreferencesAsync(_userA);
        var locked = await service.UpdateCleanOnlyLockAsync(_userA, true, initial.Revision, _userB);

        await Assert.ThrowsAsync<RuntimeSettingConflictException>(() => service.UpdatePreferencesAsync(
            _userA, new("All", false, false), initial.Revision));
        await Assert.ThrowsAsync<RuntimeSettingConflictException>(() => service.UpdateCleanOnlyLockAsync(
            _userA, false, initial.Revision, _userB));
        var personal = await service.UpdatePreferencesAsync(_userA, new("All", false, false), locked.Revision);
        await Assert.ThrowsAsync<RuntimeSettingConflictException>(() => service.UpdateCleanOnlyLockAsync(
            _userA, false, locked.Revision, _userB));

        var current = await service.GetPreferencesAsync(_userA);
        Assert.Equal(personal.Revision, current.Revision);
        Assert.True(current.CleanOnlyLocked);
        Assert.Equal("CleanOnly", current.Values.ExplicitFilter);
    }

    [Fact]
    public async Task ManagingLocksRequiresAnActiveAdministratorAndActiveTarget()
    {
        var service = CreateService();
        var current = await service.GetPreferencesAsync(_userA);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var disabledAdministrator = await db.Users.SingleAsync(item => item.Id == _disabledUser);
            disabledAdministrator.IsAdmin = true;
            await db.SaveChangesAsync();
        }
        foreach (var actor in new[] { _userA, _missingUser, _disabledUser, Guid.Empty })
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.GetManagedPreferencesAsync(_userA, actor));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.UpdateCleanOnlyLockAsync(
                _userA, true, current.Revision, actor));
        }
        foreach (var target in new[] { _missingUser, _disabledUser })
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.GetManagedPreferencesAsync(target, _userB));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.UpdateCleanOnlyLockAsync(
                target, true, current.Revision, _userB));
        }
        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateCleanOnlyLockAsync(
            _userA, true, "", _userB));
        var managed = await service.GetManagedPreferencesAsync(_userA, _userB);
        Assert.Equal(current.Revision, managed.Revision);
        Assert.False(managed.CleanOnlyLocked);

        await using var changed = await _factory.CreateDbContextAsync();
        var administrator = await changed.Users.SingleAsync(item => item.Id == _userB);
        administrator.IsAdmin = false;
        await changed.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.UpdateCleanOnlyLockAsync(
            _userA, true, current.Revision, _userB));
    }

    [Fact]
    public async Task GenericRuntimeWritesCannotChangeTheProtectedLock()
    {
        var service = CreateService();
        var initial = await service.GetPreferencesAsync(_userA);
        var locked = await service.UpdateCleanOnlyLockAsync(_userA, true, initial.Revision, _userB);
        await using var db = await _factory.CreateDbContextAsync();
        var row = Assert.Single(await db.RuntimeSettings.Where(item => item.OwnerUserId == null).ToListAsync());
        Assert.Equal(RuntimeSettingValueType.Boolean, RuntimeSettingCatalog.Require(row.Key).ValueType);
        Assert.DoesNotContain(row.Key, RuntimeSettingCatalog.Definitions.Keys);
        Assert.Equal("true", (await service.GetAsync(row.Key)).NormalizedValue);

        foreach (var actor in new[] { _userA, _userB })
            await Assert.ThrowsAsync<ArgumentException>(() => service.ApplyBatchAsync(
                [new(row.Key, "false", row.Revision)], "fixture", actor));
        var current = await service.GetPreferencesAsync(_userA);
        Assert.Equal(locked.Revision, current.Revision);
        Assert.True(current.CleanOnlyLocked);
    }

    [Fact]
    public async Task AListenersPolicyIsKeptUntilASettingChanges()
    {
        var signal = new RuntimeSettingsChangeSignal();
        var service = CreateService(signal);
        var resolver = new EffectiveProviderPolicyResolver(service, changes: signal);
        var first = await resolver.ResolveForUserAsync(_userA);
        Assert.Same(first, await resolver.ResolveForUserAsync(_userA));
        Assert.NotSame(first, await resolver.ResolveForUserAsync(_userB));

        await service.UpdatePreferencesAsync(_userA, new("CleanOnly"), (await service.GetPreferencesAsync(_userA)).Revision);
        Assert.Equal("CleanOnly", (await resolver.ResolveForUserAsync(_userA)).Preferences.ExplicitFilter);
        Assert.Equal("All", (await resolver.ResolveForUserAsync(_userB)).Preferences.ExplicitFilter);

        // A refusal isn't kept, and an empty id still isn't taken for the household.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => resolver.ResolveForUserAsync(_disabledUser));
        await Assert.ThrowsAsync<ArgumentException>(() => resolver.ResolveForUserAsync(Guid.Empty));
        await using (var db = await _factory.CreateDbContextAsync())
            await db.Users.Where(user => user.Id == _disabledUser).ExecuteUpdateAsync(set => set.SetProperty(user => user.Enabled, true));
        Assert.Equal(_disabledUser, (await resolver.ResolveForUserAsync(_disabledUser)).UserId);
    }

    [Fact]
    public async Task PlaybackStartIsListenerScopedAndResetUsesTheLatestHouseholdDefault()
    {
        var service = CreateService();
        var initial = await service.GetPreferencesAsync(_userA);
        Assert.Equal("Balanced", initial.Values.PlaybackStart);
        var personal = await service.UpdatePreferencesAsync(_userA,
            new(PlaybackStart: "bestquality"), initial.Revision);
        await service.ApplyBatchAsync([new("Playback:StartPreference", "FastStart")], "webui", _userB);
        var restored = await CreateService().GetPreferencesAsync(_userA);
        Assert.Equal("BestQuality", restored.Values.PlaybackStart);
        Assert.Equal("FastStart", restored.HouseholdDefaults.PlaybackStart);
        Assert.Equal("FastStart", (await service.GetPreferencesAsync(_userB)).Values.PlaybackStart);
        Assert.Equal("BestQuality", (await new EffectiveProviderPolicyResolver(service)
            .ResolveForUserAsync(_userA)).Preferences.PlaybackStart);
        var legacy = await service.UpdatePreferencesAsync(_userA,
            new("CleanOnly", PlaybackStart: null), restored.Revision);
        Assert.Equal("BestQuality", legacy.Values.PlaybackStart);
        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdatePreferencesAsync(_userA,
            new(PlaybackStart: "unknown"), legacy.Revision));
        Assert.Equal(legacy.Revision, (await service.GetPreferencesAsync(_userA)).Revision);
        var reset = await service.UpdatePreferencesAsync(_userA, null, legacy.Revision);
        Assert.Equal("FastStart", reset.Values.PlaybackStart);
        Assert.True(reset.UsesHouseholdDefaults);
        Assert.NotEqual(initial.Revision, personal.Revision);
    }

    [Fact]
    public async Task LyricsOrderIsTheHouseholdsAndAnEarlierPersonalOrderNoLongerApplies()
    {
        var service = CreateService();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.RuntimeSettings.Add(new()
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = _userA,
                Key = "Providers:LyricsOrder",
                ValueType = RuntimeSettingValueType.StringList,
                ValueJson = "[\"lrclib\",\"lyricsplus\",\"spotify\"]",
                Source = "fixture",
                Revision = 1,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }
        var stale = await service.GetPreferencesAsync(_userA);
        Assert.Equal(stale.HouseholdDefaults.LyricsOrder, stale.Values.LyricsOrder);
        Assert.True(stale.UsesHouseholdDefaults);
        await service.ApplyBatchAsync([new("Providers:LyricsOrder", "musixmatch,lrclib,spotify")], "webui", _userB);
        var current = await service.GetPreferencesAsync(_userA);
        Assert.Equal("musixmatch,lrclib,spotify", current.Values.LyricsOrder);
        Assert.Equal(new[] { "musixmatch", "lrclib", "spotify" },
            (await new EffectiveProviderPolicyResolver(CreateService()).ResolveForUserAsync(_userA))
                .GetProviderOrder(allstarr.Core.Capabilities.ProviderCapabilityKind.Lyrics));
        var updated = await service.UpdatePreferencesAsync(_userA, new("All", true, true, "spotify,lrclib"), current.Revision);
        Assert.Equal("musixmatch,lrclib,spotify", updated.Values.LyricsOrder);
        var reset = await service.UpdatePreferencesAsync(_userA, null, updated.Revision);
        Assert.True(reset.UsesHouseholdDefaults);
        await using var read = await _factory.CreateDbContextAsync();
        Assert.False(await read.RuntimeSettings.AnyAsync(item => item.OwnerUserId == _userA));
    }

    [Fact]
    public async Task PersonalUpdate_IsIsolatedFromOtherUsersAndHouseholdSettings()
    {
        var service = CreateService();
        var beforeA = await service.GetPreferencesAsync(_userA);
        var updatedA = await service.UpdatePreferencesAsync(_userA,
            new("CleanOnly", ShowExternalLabel: false, ShowExplicitLabel: false), beforeA.Revision);

        var household = await service.GetPreferencesAsync(null);
        var userB = await service.GetPreferencesAsync(_userB);
        Assert.Equal(new ListeningPreferences("CleanOnly", false, false, DefaultLyricsOrder, HeartAction: "keep"), updatedA.Values);
        Assert.False(updatedA.UsesHouseholdDefaults);
        Assert.Equal(new ListeningPreferences(LyricsOrder: DefaultLyricsOrder, HeartAction: "keep"), household.Values);
        Assert.Equal(household.Values, userB.Values);
        Assert.True(household.UsesHouseholdDefaults);
        Assert.True(userB.UsesHouseholdDefaults);
    }

    [Fact]
    public async Task HouseholdChangesFlowToInheritedUserWhilePersonalRowsSurviveServiceRecreation()
    {
        var service = CreateService();
        var beforeA = await service.GetPreferencesAsync(_userA);
        var personal = await service.UpdatePreferencesAsync(_userA,
            new("ExplicitOnly", ShowExternalLabel: false, ShowExplicitLabel: true), beforeA.Revision);

        await service.ApplyBatchAsync(
        [
            new("Library:ExplicitFilter", "CleanOnly"),
            new("Playback:ShowExternalLabel", "false"),
            new("Playback:ShowExplicitLabel", "false"),
            new("Providers:LyricsOrder", "lrclib,spotify")
        ], "webui", _userB);

        var recreated = CreateService();
        var restoredA = await recreated.GetPreferencesAsync(_userA);
        var inheritedB = await recreated.GetPreferencesAsync(_userB);
        Assert.Equal(personal.Values with { ExplicitFilter = "CleanOnly", LyricsOrder = "lrclib,spotify" }, restoredA.Values);
        Assert.Equal(new ListeningPreferences("CleanOnly", false, false, "lrclib,spotify", HeartAction: "keep"), restoredA.HouseholdDefaults);
        Assert.NotEqual(personal.Revision, restoredA.Revision);
        Assert.Equal(restoredA.HouseholdDefaults, inheritedB.Values);
        Assert.True(inheritedB.UsesHouseholdDefaults);
    }

    [Fact]
    public async Task ResetRevealsLatestHouseholdDefaults()
    {
        var service = CreateService();
        var initial = await service.GetPreferencesAsync(_userA);
        var personal = await service.UpdatePreferencesAsync(_userA,
            new("ExplicitOnly", false, true), initial.Revision);
        await service.ApplyBatchAsync(
        [
            new("Library:ExplicitFilter", "CleanOnly"),
            new("Playback:ShowExternalLabel", "true"),
            new("Playback:ShowExplicitLabel", "false")
        ], "webui", _userB);
        var current = await service.GetPreferencesAsync(_userA);

        var reset = await service.UpdatePreferencesAsync(_userA, null, current.Revision);

        Assert.Equal(new ListeningPreferences("CleanOnly", true, false, DefaultLyricsOrder, HeartAction: "keep"), reset.Values);
        Assert.Equal(reset.HouseholdDefaults, reset.Values);
        Assert.True(reset.UsesHouseholdDefaults);
        Assert.NotEqual(personal.Revision, reset.Revision);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.False(await db.RuntimeSettings.AnyAsync(item => item.OwnerUserId == _userA));
    }

    [Theory]
    [InlineData(allstarr.Core.Protocols.ProtocolKind.Jellyfin)]
    [InlineData(allstarr.Core.Protocols.ProtocolKind.Subsonic)]
    public async Task EffectivePolicyAndRenderersRecheckTheViewerWithoutMutatingSharedMetadata(
        allstarr.Core.Protocols.ProtocolKind protocol)
    {
        var settings = CreateService();
        var initial = await settings.GetPreferencesAsync(_userA);
        await settings.UpdatePreferencesAsync(_userA, new("CleanOnly", false, false), initial.Revision);
        var resolver = new EffectiveProviderPolicyResolver(settings);
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        var accessor = new Microsoft.AspNetCore.Http.HttpContextAccessor { HttpContext = http };
        var jellyfin = new allstarr.Services.Jellyfin.JellyfinResponseBuilder(httpContexts: accessor);
        var subsonic = new allstarr.Services.Subsonic.SubsonicResponseBuilder(accessor);
        var song = new allstarr.Models.Domain.Song
        {
            Id = "ext-deezer-song-42",
            ExternalProvider = "deezer",
            ExternalId = "42",
            Title = "Shared metadata",
            Artist = "Artist",
            ExplicitContentLyrics = 1
        };
        foreach (var user in new[] { _userA, _userB, _userA })
        {
            var policy = await resolver.ResolveForUserAsync(user);
            var principal = new allstarr.Core.Identity.AllstarrPrincipal(user,
                protocol.ToString().ToLowerInvariant(), "backend", "listener", "Listener", false);
            http.Items[allstarr.Core.Protocols.ProtocolExecutionContextFactory.HttpContextItemKey] =
                new allstarr.Core.Protocols.ProtocolExecutionContext(protocol, "backend", "listener", principal,
                    "preferences", DateTimeOffset.UtcNow.AddMinutes(1), default)
                { Policy = policy };
            Assert.Equal(user == _userB, policy.Includes(song));
            Assert.Equal(user, policy.UserId);
            Assert.Equal(user == _userB, policy.Includes((int?)null));
            Assert.Equal(user == _userB, policy.Includes(new allstarr.Models.Domain.Song { IsLocal = true, ExplicitContentLyrics = 1 }));
            var expected = user == _userA ? "Shared metadata" : "Shared metadata [A]/[E]";
            Assert.Equal(expected, jellyfin.ConvertSongToJellyfinItem(song)["Name"]);
            Assert.Equal(expected, subsonic.ConvertSongToJson(song)["title"]);
            Assert.Equal(expected, subsonic.ConvertSongToXml(song, "http://subsonic.org/restapi").Attribute("title")!.Value);
        }
        Assert.Equal("Shared metadata", song.Title);

    }

    [Fact]
    public async Task StaleRevisionFailsWithoutPartiallyChangingPreferences()
    {
        var service = CreateService();
        var initial = await service.GetPreferencesAsync(_userA);
        var first = await service.UpdatePreferencesAsync(_userA,
            new("CleanOnly", false, true), initial.Revision);

        await Assert.ThrowsAsync<RuntimeSettingConflictException>(() => service.UpdatePreferencesAsync(
            _userA, new("ExplicitOnly", true, false), initial.Revision));

        var persisted = await service.GetPreferencesAsync(_userA);
        Assert.Equal(first.Values, persisted.Values);
        Assert.Equal(first.Revision, persisted.Revision);
    }

    [Fact]
    public async Task PersonalScopeRequiresAnActivePersistedUserAndAValidFilter()
    {
        var service = CreateService();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.GetPreferencesAsync(_missingUser));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.GetPreferencesAsync(_disabledUser));

        var household = await service.GetPreferencesAsync(null);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.UpdatePreferencesAsync(
            _missingUser, new("All", true, true), household.Revision));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.UpdatePreferencesAsync(
            _disabledUser, new("All", true, true), household.Revision));

        var current = await service.GetPreferencesAsync(_userA);
        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdatePreferencesAsync(
            _userA, new("Unfiltered", true, true), current.Revision));
        await using var db = await _factory.CreateDbContextAsync();
        Assert.False(await db.RuntimeSettings.AnyAsync(item => item.OwnerUserId == _userA));
    }

    [Fact]
    public async Task DatabaseConstraintRejectsDeploymentKeysInPersonalScope()
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.RuntimeSettings.Add(new RuntimeSettingRecord
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = _userA,
            Key = "Cache:SearchResultsMinutes",
            ValueType = RuntimeSettingValueType.Integer,
            ValueJson = "12",
            Source = "test",
            UpdatedByUserId = _userA,
            CreatedAt = _clock.UtcNow,
            UpdatedAt = _clock.UtcNow,
            Revision = 1
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    private static string DefaultLyricsOrder => ProviderOrderPolicyCatalog.Find(allstarr.Core.Capabilities.ProviderCapabilityKind.Lyrics)!.DefaultValue;

    private DurableRuntimeSettingsService CreateService(RuntimeSettingsChangeSignal? signal = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jellyfin:ExplicitFilter"] = "All"
        }).Build();
        return new(_factory, configuration, _clock, signal ?? new RuntimeSettingsChangeSignal());
    }

    private static UserRecord User(
        Guid id,
        string backendPrincipalId,
        string name,
        bool isAdmin,
        bool enabled,
        DateTimeOffset now) => new()
        {
            Id = id,
            BackendType = "jellyfin",
            BackendInstanceId = "fixture",
            BackendPrincipalId = backendPrincipalId,
            DisplayName = name,
            IsAdmin = isAdmin,
            Enabled = enabled,
            CreatedAt = now,
            UpdatedAt = now,
            LastSeenAt = now
        };

    public async Task DisposeAsync()
    {
        if (_database is not null) await _database.DisposeAsync();
    }

    private sealed class FakeClock(DateTimeOffset now) : IPlatformClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }

    private sealed class TestFactory(DbContextOptions<AllstarrDbContext> options)
        : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new AllstarrDbContext(options));
    }
}
