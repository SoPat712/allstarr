using allstarr.Core.Configuration;
using allstarr.Core.Identity;
using allstarr.Core.Operations;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Settings;
using allstarr.Services.Admin;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace allstarr.Tests;

public sealed partial class LegacyEnvMigrationServiceTests
{
    private const string AutomaticSource =
        "BACKEND_TYPE=Jellyfin\nJELLYFIN_URL=http://backend-fixture:8096\nJELLYFIN_API_KEY=private-backend-key\n" +
        "JELLYFIN_USER_ID=jellyfin-user-id\nCACHE_LYRICS_DAYS=30\n";

    [Fact]
    public async Task Automatic_TheFirstStartImportsAsTheAdministratorVersion2NamedAndRestartsOnce()
    {
        var verifier = AutomaticVerifier(
            new("other-admin", "Other", true, "private-backend-key"),
            new("jellyfin-user-id", "Administrator", true, "private-backend-key"));
        // A host that has already started: a later attempt stops it right away.
        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.SetupGet(item => item.ApplicationStarted).Returns(new CancellationToken(true));
        var configuration = BackendConfiguration();
        var automatic = AutomaticImporter(configuration, verifier.Object, lifetime.Object, AutomaticSource);

        Assert.Equal(AutomaticLegacyImportOutcome.Imported, await automatic.RunOnceAsync(default));

        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Single(await db.LegacyEnvImports.ToArrayAsync());
            var onboarding = await db.OnboardingStates.SingleAsync();
            Assert.Equal(_userId, onboarding.UserId);
            // Nobody has looked at what the import did yet, so the guide's review step stays open.
            Assert.DoesNotContain(OnboardingStateService.LegacyEnvironmentStep, onboarding.CompletedStepsJson, StringComparison.Ordinal);
            Assert.Equal("30", (await db.RuntimeSettings.SingleAsync(item => item.Key == "Cache:LyricsDays")).ValueJson.Trim('"'));
            Assert.Single(await db.SecretReferences.ToArrayAsync());
            Assert.Single(await db.Users.ToArrayAsync());
        }
        Assert.Equal("true", configuration["Setup:RestartPending"]);
        lifetime.Verify(item => item.StopApplication(), Times.Once);

        // After the restart the import is done, so nothing runs again and nothing restarts.
        Assert.Equal(AutomaticLegacyImportOutcome.NotNeeded, await automatic.RunOnceAsync(default));
        lifetime.Verify(item => item.StopApplication(), Times.Once);
    }

    [Fact]
    public async Task Automatic_TheFirstAttemptRunsWhileTheHostStarts_AndTheRestartWaitsUntilItHasStarted()
    {
        var verifier = AutomaticVerifier(
            new AdminOidcBackendUser("jellyfin-user-id", "Administrator", true, "private-backend-key"));
        var lifetime = new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance);
        var stops = 0;
        lifetime.ApplicationStopping.Register(() => stops++);
        var configuration = BackendConfiguration();
        var automatic = AutomaticImporter(configuration, verifier.Object, lifetime, AutomaticSource);

        // The host opens the ports only after every hosted service has started, so the import is finished by then and
        // readiness already reports the coming restart.
        await automatic.StartAsync(default);

        await using (var db = await _factory.CreateDbContextAsync())
            Assert.Single(await db.LegacyEnvImports.ToArrayAsync());
        Assert.Equal("true", configuration["Setup:RestartPending"]);
        Assert.Equal(0, stops);

        lifetime.NotifyStarted();
        Assert.Equal(1, stops);
        await automatic.StopAsync(default);
        Assert.Equal(1, stops);
    }

    [Fact]
    public async Task Automatic_TheOnlyAdministratorTakesTheImportWhenVersion2NamedNone()
    {
        var verifier = AutomaticVerifier(new AdminOidcBackendUser("sole-admin", "Owner", true, "private-backend-key"));
        verifier.Setup(item => item.VerifyServiceAsync("http://backend-fixture:8096", "sole-admin", "private-backend-key", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var automatic = AutomaticImporter(BackendConfiguration(), verifier.Object, Mock.Of<IHostApplicationLifetime>(),
            AutomaticSource.Replace("JELLYFIN_USER_ID=jellyfin-user-id\n", "", StringComparison.Ordinal));

        Assert.Equal(AutomaticLegacyImportOutcome.Imported, await automatic.RunOnceAsync(default));

        await using var db = await _factory.CreateDbContextAsync();
        var owner = await db.Users.SingleAsync(item => item.BackendPrincipalId == "sole-admin");
        Assert.True(owner.IsAdmin);
        Assert.Equal("Owner", owner.DisplayName);
        Assert.Equal(owner.Id, (await db.OnboardingStates.SingleAsync()).UserId);
    }

    [Theory]
    [InlineData("onboarding")]
    [InlineData("imported")]
    [InlineData("turned-off")]
    public async Task Automatic_NothingRunsOnceSomeoneImportedOrWentThroughSetup_OrWhenTurnedOff(string state)
    {
        var configuration = BackendConfiguration();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            if (state == "onboarding")
                db.OnboardingStates.Add(new OnboardingStateRecord
                {
                    Id = Guid.CreateVersion7(),
                    UserId = _userId,
                    SchemaVersion = OnboardingStateService.SchemaVersion,
                    CompletionSource = "setup-guide",
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Revision = 1
                });
            await db.SaveChangesAsync();
        }
        if (state == "imported")
        {
            var importer = CreateService();
            var preview = await importer.PreviewAsync(Source("CACHE_LYRICS_DAYS=20"), Actor());
            await importer.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());
        }
        if (state == "turned-off") configuration[AutomaticLegacyImport.SettingKey] = "false";
        var verifier = AutomaticVerifier(new AdminOidcBackendUser("jellyfin-user-id", "Administrator", true, "private-backend-key"));
        var lifetime = new Mock<IHostApplicationLifetime>();

        Assert.Equal(AutomaticLegacyImportOutcome.NotNeeded,
            await AutomaticImporter(configuration, verifier.Object, lifetime.Object, AutomaticSource).RunOnceAsync(default));

        verifier.Verify(item => item.ReadAdministratorsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        lifetime.Verify(item => item.StopApplication(), Times.Never);
        await using var after = await _factory.CreateDbContextAsync();
        Assert.False(await after.RuntimeSettings.AnyAsync(item => item.Key == "Cache:LyricsDays" && item.ValueJson.Contains("30")));
    }

    [Fact]
    public async Task Automatic_AListenersFirstStepsOnHomeDontStandInForSetup()
    {
        await new OnboardingStateService(_factory, new SystemPlatformClock()).GetFirstVisitAsync(_userId, ownAccounts: true);
        var verifier = new Mock<IBackendConnectionVerifier>();
        verifier.Setup(item => item.ReadAdministratorsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("connection refused"));

        // It got as far as asking the media server, so the import still runs.
        Assert.Equal(AutomaticLegacyImportOutcome.RetryLater,
            await AutomaticImporter(BackendConfiguration(), verifier.Object, Mock.Of<IHostApplicationLifetime>(), AutomaticSource).RunOnceAsync(default));
    }

    [Fact]
    public async Task Automatic_AMediaServerThatDoesNotAnswerYetIsTriedAgainLater_WithNothingWritten()
    {
        var verifier = new Mock<IBackendConnectionVerifier>();
        verifier.Setup(item => item.ReadAdministratorsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("connection refused"));

        Assert.Equal(AutomaticLegacyImportOutcome.RetryLater,
            await AutomaticImporter(BackendConfiguration(), verifier.Object, Mock.Of<IHostApplicationLifetime>(), AutomaticSource).RunOnceAsync(default));

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.LegacyEnvImports.ToArrayAsync());
        Assert.Empty(await db.OnboardingStates.ToArrayAsync());
        Assert.Empty(await db.RuntimeSettings.ToArrayAsync());
    }

    [Theory]
    [InlineData("several-unnamed")]
    [InlineData("refused-key")]
    [InlineData("no-key")]
    public async Task Automatic_OnJellyfinWithoutAKnownAdministratorTheHouseholdPartIsStillImported(string situation)
    {
        var verifier = situation == "refused-key"
            ? AutomaticVerifier(null)
            : AutomaticVerifier(new AdminOidcBackendUser("first-admin", "First", true, "private-backend-key"), new AdminOidcBackendUser("second-admin", "Second", true, "private-backend-key"));
        var source = situation == "no-key"
            ? AutomaticSource.Replace("JELLYFIN_API_KEY=private-backend-key\n", "", StringComparison.Ordinal)
            : AutomaticSource;
        source += "SPOTIFY_API_SESSION_COOKIE=fixture-spotify-cookie\nSCROBBLING_LISTENBRAINZ_USER_TOKEN=fixture-listenbrainz-token\n" + OnePlaylist + "\n";
        var automatic = AutomaticImporter(BackendConfiguration(), verifier.Object, Mock.Of<IHostApplicationLifetime>(), source);

        Assert.Equal(AutomaticLegacyImportOutcome.Imported, await automatic.RunOnceAsync(default));

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Null((await db.LegacyEnvImports.SingleAsync()).ActorUserId);
        Assert.Contains("30", (await db.RuntimeSettings.SingleAsync(item => item.Key == "Cache:LyricsDays")).ValueJson);
        // Nobody is guessed to be the administrator, and the key is not kept without one.
        Assert.Equal("spotify", (await db.ProviderAccounts.SingleAsync()).ProviderId);
        Assert.False(await db.RuntimeSettings.AnyAsync(item => item.Key == "Backend:ServiceCredentialReference"));
        Assert.Empty(await db.PlaylistLinks.ToArrayAsync());
        Assert.Empty(await db.OnboardingStates.ToArrayAsync());
        Assert.Single(await db.Users.ToArrayAsync());
        Assert.Equal(["personal_accounts", "playlists"], (await CreateService().GetStatusAsync()).WaitingForAdministrator.Select(item => item.Part));
    }

    [Theory]
    [InlineData("SUBSONIC_URL=")]
    [InlineData("SUBSONIC_URL=navidrome:4533")]
    [InlineData("QOBUZ_USER_ID=12345")]
    [InlineData("SPOTIFY_API_SESSION_COOKIE_SET_DATE=someday")]
    [InlineData("CACHE_GENRE_DAYS=a while")]
    [InlineData("this line is a note")]
    [InlineData("CACHE_GENRE_DAYS=\"30")]
    [InlineData("CORS_ALLOWED_ORIGINS=*\nCORS_ALLOW_CREDENTIALS=true")]
    [InlineData("APPLE_DOWNLOAD_QUALITY=lossless\nAPPLE_MUSIC_QUALITY=lossless")]
    [InlineData("SPOTIFY_IMPORT_PLAYLISTS=not json")]
    public async Task Automatic_OneValueThatCannotBeReadNeverKeepsTheRestOut(string line)
    {
        var verifier = AutomaticVerifier(new AdminOidcBackendUser("jellyfin-user-id", "Administrator", true, "private-backend-key"));
        var automatic = AutomaticImporter(BackendConfiguration(), verifier.Object, Mock.Of<IHostApplicationLifetime>(), AutomaticSource + line + "\n");

        Assert.Equal(AutomaticLegacyImportOutcome.Imported, await automatic.RunOnceAsync(default));

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Contains("30", (await db.RuntimeSettings.SingleAsync(item => item.Key == "Cache:LyricsDays")).ValueJson);
        Assert.Contains("backend-fixture:8096", (await db.RuntimeSettings.SingleAsync(item => item.Key == "Backend:Url")).ValueJson);
        Assert.False(await db.RuntimeSettings.AnyAsync(item => item.Key == "Cache:GenreDays" || item.Key.StartsWith("Cors:")));
        Assert.Empty(await db.ProviderAccounts.ToArrayAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Automatic_AnAccountWhoseServiceWasOutOfReachIsSwitchedOnLater_WithItsPlaylists(bool syncWasOn)
    {
        var outcome = LegacyAccountCheckOutcome.Unreachable;
        var service = CreateService(verifier: new OutcomeVerifier(() => new(outcome)));
        var actor = Actor() with { Automatic = true };
        var preview = await service.PreviewAsync(Source("SPOTIFY_API_SESSION_COOKIE=fixture-spotify-cookie\n" +
            $"SPOTIFY_IMPORT_ENABLED={syncWasOn}\n" + OnePlaylist + "\n"), actor);
        await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, actor);
        Assert.True(await service.HasUnreachedAccountsAsync());

        await service.RecheckUnreachedAccountsAsync();
        Assert.True(await service.HasUnreachedAccountsAsync());
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.False((await db.ProviderAccounts.SingleAsync()).Enabled);

        outcome = LegacyAccountCheckOutcome.Verified;
        await service.RecheckUnreachedAccountsAsync();

        Assert.False(await service.HasUnreachedAccountsAsync());
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.True((await db.ProviderAccounts.SingleAsync()).Enabled);
            // Version 2's own switch still decides whether the playlist runs.
            Assert.Equal(syncWasOn, (await db.PlaylistLinks.SingleAsync()).Enabled);
            var schedule = await db.JobSchedules.SingleAsync();
            Assert.Equal(syncWasOn, schedule.Enabled);
            Assert.Equal(syncWasOn, schedule.NextRunAt != null);
        }
        var status = await service.GetStatusAsync();
        Assert.True(Assert.Single(status.AccountChecks).Enabled);
        Assert.Equal(syncWasOn ? "linked" : "linked_paused", Assert.Single(status.LastResult!.PlaylistResults).Outcome);
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("changed")]
    [InlineData("dashboard")]
    public async Task Automatic_AnAccountThatWasRefusedChangedOrImportedByAPersonIsNotCheckedAgain(string situation)
    {
        var service = CreateService(verifier: new OutcomeVerifier(() => new(situation == "refused"
            ? LegacyAccountCheckOutcome.SignInRejected : LegacyAccountCheckOutcome.Unreachable)));
        var actor = Actor() with { Automatic = situation != "dashboard" };
        var preview = await service.PreviewAsync(Source("DEEZER_ARL=fixture-deezer-arl"), actor);
        await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, actor);
        if (situation == "changed")
        {
            await using var db = await _factory.CreateDbContextAsync();
            (await db.ProviderAccounts.SingleAsync()).Revision++;
            await db.SaveChangesAsync();
        }

        Assert.False(await service.HasUnreachedAccountsAsync());
    }

    // Null stands for a media server that refuses the key.
    private static Mock<IBackendConnectionVerifier> AutomaticVerifier(params AdminOidcBackendUser[]? administrators)
    {
        var verifier = new Mock<IBackendConnectionVerifier>();
        verifier.Setup(item => item.ReadAdministratorsAsync("http://backend-fixture:8096", "private-backend-key", It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<AdminOidcBackendUser>?)administrators);
        verifier.Setup(item => item.VerifyServiceAsync("http://backend-fixture:8096", "jellyfin-user-id", "private-backend-key", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return verifier;
    }

    private AutomaticLegacyImport AutomaticImporter(ConfigurationManager configuration, IBackendConnectionVerifier verifier,
        IHostApplicationLifetime lifetime, string source, BackendType backend = BackendType.Jellyfin)
    {
        File.WriteAllText(Path.Combine(_root, ".env"), source);
        var mounted = new MountedLegacyEnvironment(Mock.Of<IHostEnvironment>(environment =>
            environment.EnvironmentName == "Development" && environment.ContentRootPath == Path.Combine(_root, "app")), () => null, () => new Dictionary<string, string>());
        var storage = new DurableStorageState(_database.StorageOptions);
        storage.Set(DurableStorageReadiness.Ready);
        var clock = new SystemPlatformClock();
        var selection = new BackendSelectionAuthority(backend, backend.ToString(), "legacy-environment", true, false, null);
        var settings = new DurableRuntimeSettingsService(_factory, configuration, clock, new RuntimeSettingsChangeSignal());
        var migration = new LegacyEnvMigrationService(_factory, settings, CreateSecretStore(), clock, selection,
            configuration: configuration, backendVerifier: verifier);
        return new AutomaticLegacyImport(_factory, storage, mounted, migration,
            new BackendIdentityResolver(_factory, storage, new IdentityOptions(), clock), verifier, selection, configuration, lifetime,
            NullLogger<AutomaticLegacyImport>.Instance);
    }
}
