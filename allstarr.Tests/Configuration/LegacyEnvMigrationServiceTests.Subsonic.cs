using allstarr.Core.Configuration;
using allstarr.Core.Operations;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Moq;

namespace allstarr.Tests;

public sealed partial class LegacyEnvMigrationServiceTests
{
    // Version 2 on Subsonic kept only the server's address: clients sent their own passwords with every request.
    private static readonly string SubsonicSource =
        "BACKEND_TYPE=Subsonic\nSUBSONIC_URL=http://backend-fixture:4533\nCACHE_LYRICS_DAYS=30\nDEEZER_ARL=fixture-deezer-arl\n" +
        "SPOTIFY_API_SESSION_COOKIE=fixture-spotify-cookie\n" +
        "SCROBBLING_LISTENBRAINZ_USER_TOKEN=fixture-listenbrainz-token\n" + OnePlaylist + "\n";

    [Fact]
    public async Task Automatic_OnSubsonicTheHouseholdPartIsImportedWithoutAnAdministrator_AndOneListenersPartWaitsWithItsReason()
    {
        var configuration = SubsonicConfiguration();
        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.SetupGet(item => item.ApplicationStarted).Returns(new CancellationToken(true));
        var verifier = new Mock<IBackendConnectionVerifier>(MockBehavior.Strict);
        var automatic = AutomaticImporter(configuration, verifier.Object, lifetime.Object, SubsonicSource, BackendType.Subsonic);

        Assert.Equal(AutomaticLegacyImportOutcome.Imported, await automatic.RunOnceAsync(default));

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var receipt = await db.LegacyEnvImports.SingleAsync();
            Assert.Null(receipt.ActorUserId);
            Assert.Equal("30", (await db.RuntimeSettings.SingleAsync(item => item.Key == "Cache:LyricsDays")).ValueJson.Trim('"'));
            Assert.Equal("Subsonic", (await db.RuntimeSettings.SingleAsync(item => item.Key == "Backend:Type")).ValueJson.Trim('"'));
            Assert.Equal("http://backend-fixture:4533", (await db.RuntimeSettings.SingleAsync(item => item.Key == "Backend:Url")).ValueJson.Trim('"'));
            var shared = await db.ProviderAccounts.OrderBy(item => item.ProviderId).ToArrayAsync();
            Assert.Equal(["deezer", "spotify"], shared.Select(item => item.ProviderId));
            Assert.All(shared, item => Assert.Null(item.OwnerUserId));
            // One listener's account and playlist wait for an administrator; no one else is made their owner.
            Assert.Empty(await db.PlaylistLinks.ToArrayAsync());
            Assert.Empty(await db.OnboardingStates.ToArrayAsync());
            Assert.Single(await db.Users.ToArrayAsync());
            var audit = await db.AuditEvents.SingleAsync(item => item.Action == "legacy-env.apply");
            Assert.Null(audit.ActorUserId);
            Assert.Contains("\"automatic\":true", audit.DetailsJson);
        }
        Assert.Equal("true", configuration["Setup:RestartPending"]);
        lifetime.Verify(item => item.StopApplication(), Times.Once);

        var status = await SubsonicImporter(configuration).GetStatusAsync();
        Assert.True(status.Completed);
        Assert.True(status.NeedsReview);
        var last = status.LastResult!;
        Assert.True(last.Automatic);
        Assert.True(last.BackendConnectionSaved);
        Assert.NotNull(last.ImportId);
        Assert.Null(last.AcknowledgedAt);
        Assert.Equal(1, last.SettingsImported);
        Assert.Equal(["deezer", "spotify"], last.AccountChecks.Select(item => item.ProviderId).Order());
        Assert.Collection(status.WaitingForAdministrator,
            part =>
            {
                Assert.Equal("personal_accounts", part.Part);
                Assert.Equal("administrator_unknown", part.Reason);
                Assert.Equal(["listenbrainz"], part.Items);
            },
            part =>
            {
                Assert.Equal("playlists", part.Part);
                Assert.Equal(1, part.Count);
            });
        var playlist = Assert.Single(last.PlaylistResults);
        Assert.Equal("requires_administrator", playlist.Outcome);
        Assert.Contains("administrator imports these settings", playlist.Reason);

        // After the restart nothing runs again.
        Assert.Equal(AutomaticLegacyImportOutcome.NotNeeded, await automatic.RunOnceAsync(default));
        lifetime.Verify(item => item.StopApplication(), Times.Once);
    }

    [Fact]
    public async Task Subsonic_AnAdministratorsImportAfterTheHouseholdImportBringsOverWhatWaited()
    {
        var configuration = SubsonicConfiguration();
        await AutomaticImporter(configuration, Mock.Of<IBackendConnectionVerifier>(), Mock.Of<IHostApplicationLifetime>(),
            SubsonicSource, BackendType.Subsonic).RunOnceAsync(default);
        var administrator = await AddSubsonicAdministratorAsync();
        var actor = new LegacyEnvMigrationActor("subsonic-admin-session", administrator, "subsonic-correlation");
        var service = SubsonicImporter(configuration);

        var preview = await service.PreviewAsync(Source(SubsonicSource), actor);
        Assert.True(preview.CanApply);
        Assert.Equal(0, preview.ImportedSettingCount);
        var result = await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, actor);

        Assert.False(result.AlreadyApplied);
        Assert.Empty(result.WaitingForAdministrator);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(2, await db.LegacyEnvImports.CountAsync());
            Assert.Equal(administrator, (await db.ProviderAccounts.SingleAsync(item => item.ProviderId == "listenbrainz")).OwnerUserId);
            Assert.Single(await db.ProviderAccounts.Where(item => item.ProviderId == "deezer").ToArrayAsync());
            Assert.Equal(administrator, (await db.PlaylistLinks.SingleAsync()).OwnerUserId);
            Assert.Equal(administrator, (await db.OnboardingStates.SingleAsync()).UserId);
        }
        var status = await service.GetStatusAsync();
        Assert.False(status.LastResult!.Automatic);
        Assert.Empty(status.WaitingForAdministrator);
        Assert.False(status.NeedsReview);
    }

    [Fact]
    public async Task Subsonic_HouseholdAccountsKeepTheirReasonAfterAnAdministratorsImport()
    {
        var configuration = SubsonicConfiguration();
        await AutomaticImporter(configuration, Mock.Of<IBackendConnectionVerifier>(), Mock.Of<IHostApplicationLifetime>(),
            SubsonicSource, BackendType.Subsonic).RunOnceAsync(default);
        var household = (await SubsonicImporter(configuration).GetStatusAsync()).AccountChecks;
        var administrator = await AddSubsonicAdministratorAsync();
        var actor = new LegacyEnvMigrationActor("subsonic-admin-session", administrator, "subsonic-correlation");
        var service = SubsonicImporter(configuration);
        var preview = await service.PreviewAsync(Source(SubsonicSource), actor);
        await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, actor);

        var status = await service.GetStatusAsync();

        // The administrator's import checked one listener's accounts; the household's stay listed with their own reason.
        Assert.Contains(status.LastResult!.AccountChecks, item => item.ProviderId == "listenbrainz");
        Assert.Equal(["deezer", "listenbrainz", "spotify"], status.AccountChecks.Select(item => item.ProviderId).Order());
        foreach (var providerId in new[] { "deezer", "spotify" })
        {
            var check = Assert.Single(status.AccountChecks, item => item.ProviderId == providerId);
            Assert.Equal(Assert.Single(household, item => item.ProviderId == providerId), check);
            Assert.False(check.Enabled);
            Assert.False(string.IsNullOrWhiteSpace(check.Reason));
        }
        // The first start's import stays listed, in counts, under the administrator's.
        var earlier = Assert.Single(status.EarlierImports);
        Assert.True(earlier.Automatic);
        Assert.True(earlier.AppliedAt <= status.LastResult.AppliedAt);
        Assert.True(earlier.SettingsImported + earlier.ProviderAccountsCreated + earlier.PlaylistLinksCreated > 0);
    }

    [Fact]
    public async Task SettingsCount_ThePreviewAndTheResultCountTheSameSettings_TheConnectionApart()
    {
        var configuration = SubsonicConfiguration();
        var service = SubsonicImporter(configuration);
        var actor = new LegacyEnvMigrationActor("automatic-import:count", null, "count") { Household = true, Automatic = true };
        var source = Source("BACKEND_TYPE=Subsonic\nSUBSONIC_URL=http://backend-fixture:4533\nCACHE_LYRICS_DAYS=30\nCACHE_SEARCH_RESULTS_MINUTES=5\n");

        var preview = await service.PreviewAsync(source, actor);
        var result = await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, actor);

        Assert.Equal(2, preview.ImportedSettingCount);
        Assert.Equal(preview.ImportedSettingCount, result.SettingsImported);
        Assert.True(result.BackendConnectionSaved);
        Assert.Equal(preview.ImportedSettingCount, (await service.GetStatusAsync()).LastResult!.SettingsImported);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Contains("\"settingsImported\":2", (await db.AuditEvents.SingleAsync(item => item.Action == "legacy-env.apply")).DetailsJson);
    }

    [Fact]
    public async Task Acknowledge_AnAdministratorMarksTheAutomaticResultAsRead_Once()
    {
        var configuration = SubsonicConfiguration();
        await AutomaticImporter(configuration, Mock.Of<IBackendConnectionVerifier>(), Mock.Of<IHostApplicationLifetime>(),
            SubsonicSource, BackendType.Subsonic).RunOnceAsync(default);
        var service = SubsonicImporter(configuration);
        var importId = (await service.GetStatusAsync()).LastResult!.ImportId!.Value;

        Assert.False(await service.AcknowledgeAsync(Guid.CreateVersion7(), _userId));
        Assert.True(await service.AcknowledgeAsync(importId, _userId));
        var first = (await service.GetStatusAsync()).LastResult!.AcknowledgedAt;
        Assert.True(await service.AcknowledgeAsync(importId, _userId));

        var status = await service.GetStatusAsync();
        Assert.False(status.NeedsReview);
        Assert.NotNull(first);
        // Acknowledging the result is what reviews the guide's "Review previous settings" step.
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.Contains($"\"{OnboardingStateService.LegacyEnvironmentStep}\"",
                (await db.OnboardingStates.SingleAsync(item => item.UserId == _userId)).CompletedStepsJson, StringComparison.Ordinal);
        Assert.Equal(first, status.LastResult!.AcknowledgedAt);
        // The receipt is still read as the import's result: running the same file again replays it, not a second import.
        Assert.Equal(1, status.LastResult.SettingsImported);
        Assert.Equal(importId, status.LastResult.ImportId);
    }

    private ConfigurationManager SubsonicConfiguration() => new()
    {
        ["Backend:Type"] = "Subsonic",
        ["Subsonic:Url"] = "http://backend-fixture:4533",
        ["Storage:DataDirectory"] = _database.StorageOptions.DataDirectory,
        ["Secrets:KeyRingPath"] = _keyRingPath
    };

    private LegacyEnvMigrationService SubsonicImporter(IConfiguration configuration)
    {
        var clock = new SystemPlatformClock();
        var settings = new DurableRuntimeSettingsService(_factory, configuration, clock, new RuntimeSettingsChangeSignal());
        return new(_factory, settings, CreateSecretStore(), clock,
            new(BackendType.Subsonic, "Subsonic", "legacy-environment", true, false, null), configuration: configuration);
    }

    private async Task<Guid> AddSubsonicAdministratorAsync()
    {
        var id = Guid.CreateVersion7();
        await using var db = await _factory.CreateDbContextAsync();
        db.Users.Add(new UserRecord
        {
            Id = id,
            BackendType = "subsonic",
            BackendInstanceId = "primary",
            BackendPrincipalId = "subsonic-admin",
            DisplayName = "Subsonic administrator",
            IsAdmin = true,
            Enabled = true,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            LastSeenAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        return id;
    }
}
