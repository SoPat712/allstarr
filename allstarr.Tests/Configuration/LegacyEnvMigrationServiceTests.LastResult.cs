using System.Text.Json;
using allstarr.Core.Configuration;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed partial class LegacyEnvMigrationServiceTests
{
    [Fact]
    public async Task LastResult_IsEmptyBeforeAnythingIsImported()
    {
        var status = await CreateService().GetStatusAsync();

        Assert.False(status.Completed);
        Assert.Null(status.LastResult);
    }

    [Fact]
    public async Task LastResult_StillSaysWhyAnAccountStayedOffAndAPlaylistIsPausedAfterARestart()
    {
        var service = CreateService(verifier: new UpgradeVerifier(() => Task.FromResult(false)));
        var preview = await service.PreviewAsync(Source($"""
            CACHE_LYRICS_DAYS=30
            SPOTIFY_API_SESSION_COOKIE=fixture-cookie
            {OnePlaylist}
            """), Actor(), sourceKind: LegacyEnvMigrationService.UploadSource);
        var applied = await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());

        var last = (await CreateService().GetStatusAsync()).LastResult;

        Assert.NotNull(last);
        Assert.Equal(LegacyEnvMigrationService.UploadSource, last.Source);
        Assert.Equal(applied.AppliedAt, last.AppliedAt);
        Assert.Equal((1, 1, 1, 1, 1, 0), (last.SettingsImported, last.ProviderAccountsCreated, last.PlaylistLinksCreated,
            last.PlaylistLinksPaused, last.SchedulesCreated, last.MediaFilesQueued));
        var check = Assert.Single(last.AccountChecks);
        Assert.Equal(Assert.Single(applied.AccountChecks), check);
        Assert.Equal(("spotify", false, "not_confirmed"), (check.ProviderId, check.Enabled, check.Code));
        var playlist = Assert.Single(last.PlaylistResults);
        var appliedPlaylist = Assert.Single(applied.PlaylistResults);
        Assert.Equal(("Discover Weekly", "linked_paused", false), (playlist.Name, playlist.Outcome, playlist.Enabled));
        Assert.Equal(appliedPlaylist.Reason, playlist.Reason);
        Assert.Contains("Reconnect Spotify", playlist.Reason, StringComparison.Ordinal);
        Assert.Empty(last.MediaNotices);
    }

    [Fact]
    public async Task LastResult_ImportingTheSameFileAgainWithNothingNewKeepsTheFirstResult()
    {
        var verifier = new UpgradeVerifier(() => Task.FromResult(true));
        var source = Source($"""
            SPOTIFY_API_SESSION_COOKIE=fixture-cookie
            {OnePlaylist}
            """);
        var service = CreateService(verifier: verifier);
        var first = await service.PreviewAsync(source, Actor(), sourceKind: MountedLegacyEnvironment.FileSource);
        var firstResult = await service.ApplyAsync(first.PreviewToken, first.Revision, true, Actor());

        var restarted = CreateService(verifier: verifier);
        var again = await restarted.PreviewAsync(source, Actor(), sourceKind: LegacyEnvMigrationService.UploadSource);
        Assert.True(again.NothingMissing);
        Assert.True((await restarted.ApplyAsync(again.PreviewToken, again.Revision, true, Actor())).AlreadyApplied);

        var last = (await restarted.GetStatusAsync()).LastResult;
        Assert.NotNull(last);
        Assert.Equal(firstResult.AppliedAt, last.AppliedAt);
        Assert.Equal(MountedLegacyEnvironment.FileSource, last.Source);
        var check = Assert.Single(last.AccountChecks);
        Assert.Equal(("spotify", true, "verified"), (check.ProviderId, check.Enabled, check.Code));
        Assert.Equal("linked", Assert.Single(last.PlaylistResults).Outcome);
    }

    [Fact]
    public async Task LastResult_AnotherFileThatChangesNothingDoesNotReplaceIt()
    {
        var service = CreateService(verifier: new UpgradeVerifier(() => Task.FromResult(false)));
        var first = await service.PreviewAsync(Source("CACHE_LYRICS_DAYS=30\nDEEZER_ARL=fixture-deezer-arl"), Actor(),
            sourceKind: MountedLegacyEnvironment.EnvironmentSource);
        var firstResult = await service.ApplyAsync(first.PreviewToken, first.Revision, true, Actor());

        var unchanged = await service.PreviewAsync(Source("CACHE_LYRICS_DAYS=31"), Actor(), sourceKind: LegacyEnvMigrationService.UploadSource);
        Assert.Equal("conflict_existing", Assert.Single(unchanged.Items).Action);
        var unchangedResult = await service.ApplyAsync(unchanged.PreviewToken, unchanged.Revision, true, Actor());
        Assert.False(unchangedResult.AlreadyApplied);
        Assert.Equal(0, unchangedResult.SettingsImported);
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.Equal(2, await db.LegacyEnvImports.CountAsync());

        var last = (await CreateService().GetStatusAsync()).LastResult;
        Assert.NotNull(last);
        Assert.Equal(firstResult.AppliedAt, last.AppliedAt);
        Assert.Equal(MountedLegacyEnvironment.EnvironmentSource, last.Source);
        Assert.Equal(1, last.SettingsImported);
        var check = Assert.Single(last.AccountChecks);
        Assert.Equal(("deezer", false, "not_confirmed"), (check.ProviderId, check.Enabled, check.Code));
    }

    [Fact]
    public async Task LastResult_ImportingAgainAndAddingAPlaylistShowsWhatTheNewRunAdded()
    {
        var source = Source($"""
            CACHE_LYRICS_DAYS=30
            {OnePlaylist}
            """);
        var service = CreateService();
        var first = await service.PreviewAsync(source, Actor(), sourceKind: LegacyEnvMigrationService.UploadSource);
        await service.ApplyAsync(first.PreviewToken, first.Revision, true, Actor());
        var afterFirst = (await service.GetStatusAsync()).LastResult;
        Assert.NotNull(afterFirst);
        Assert.Equal("requires_source_account", Assert.Single(afterFirst.PlaylistResults).Outcome);

        await using (var connect = await _factory.CreateDbContextAsync())
        {
            connect.ProviderAccounts.Add(new ProviderAccountRecord
            {
                Id = Guid.CreateVersion7(),
                ProviderId = "spotify",
                DisplayName = "Spotify",
                OwnerUserId = _userId,
                Enabled = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                Revision = 1
            });
            await connect.SaveChangesAsync();
        }
        var again = await service.PreviewAsync(source, Actor(), sourceKind: LegacyEnvMigrationService.UploadSource);
        var againResult = await service.ApplyAsync(again.PreviewToken, again.Revision, true, Actor());

        var last = (await CreateService().GetStatusAsync()).LastResult;
        Assert.NotNull(last);
        Assert.Equal(againResult.AppliedAt, last.AppliedAt);
        Assert.Equal((0, 0, 1, 0, 1), (last.SettingsImported, last.ProviderAccountsCreated, last.PlaylistLinksCreated,
            last.PlaylistLinksPaused, last.SchedulesCreated));
        Assert.Empty(last.AccountChecks);
        var playlist = Assert.Single(last.PlaylistResults);
        Assert.Equal(("Discover Weekly", "linked", true), (playlist.Name, playlist.Outcome, playlist.Enabled));
        Assert.Null(playlist.Reason);
    }

    [Fact]
    public async Task LastResult_AFirstImportThatChangedNothingIsStillShown()
    {
        var service = CreateService();
        var preview = await service.PreviewAsync(Source("CACHE_LYRICS_DAYS="), Actor(), sourceKind: LegacyEnvMigrationService.UploadSource);
        await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());

        var last = (await service.GetStatusAsync()).LastResult;

        Assert.NotNull(last);
        Assert.Equal(0, last.SettingsImported);
        Assert.Empty(last.AccountChecks);
    }

    [Fact]
    public async Task LastResult_KeepsNoSecretOrValueFromTheOldFile()
    {
        string[] secrets =
        [
            "fixture-arl-value-7731", "fixture-qobuz-token-2290", "90817263", "fixture-spotify-cookie-9054",
            "fixture-lastfm-key-1187", "fixture-lastfm-secret-6620", "fixture-lastfm-name-3307",
            "fixture-lastfm-password-8812", "fixture-lastfm-session-4410", "fixture-listenbrainz-token-5543",
            "fixture-jellyfin-key-0071", "fixture-source-playlist-4471", "fixture-target-playlist-9920",
            "fixture-source-playlist-6602", "fixture-target-playlist-1185"
        ];
        var service = CreateService(verifier: new UpgradeVerifier(() => Task.FromResult(false)));
        var preview = await service.PreviewAsync(Source("""
            DEEZER_ARL=fixture-arl-value-7731
            QOBUZ_USER_AUTH_TOKEN=fixture-qobuz-token-2290
            QOBUZ_USER_ID=90817263
            SPOTIFY_API_SESSION_COOKIE=fixture-spotify-cookie-9054
            SCROBBLING_LASTFM_API_KEY=fixture-lastfm-key-1187
            SCROBBLING_LASTFM_SHARED_SECRET=fixture-lastfm-secret-6620
            SCROBBLING_LASTFM_USERNAME=fixture-lastfm-name-3307
            SCROBBLING_LASTFM_PASSWORD=fixture-lastfm-password-8812
            SCROBBLING_LASTFM_SESSION_KEY=fixture-lastfm-session-4410
            SCROBBLING_LISTENBRAINZ_USER_TOKEN=fixture-listenbrainz-token-5543
            JELLYFIN_API_KEY=fixture-jellyfin-key-0071
            CACHE_LYRICS_DAYS=30
            SPOTIFY_IMPORT_PLAYLISTS=[["Road Trip","fixture-source-playlist-4471","fixture-target-playlist-9920","first","0 8 * * 1"],["fixture-arl-value-7731","fixture-source-playlist-6602","fixture-target-playlist-1185","first","0 9 * * 1"]]
            """), Actor(), sourceKind: LegacyEnvMigrationService.UploadSource);
        await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());

        await using var db = await _factory.CreateDbContextAsync();
        using var receipt = JsonDocument.Parse((await db.LegacyEnvImports.SingleAsync()).ResultJson);
        var stored = receipt.RootElement.GetProperty("summary").GetRawText();
        var status = await CreateService().GetStatusAsync();
        Assert.NotNull(status.LastResult);
        var returned = JsonSerializer.Serialize(status);
        Assert.All(secrets, secret =>
        {
            Assert.DoesNotContain(secret, stored, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, returned, StringComparison.Ordinal);
        });
        // A playlist name that repeats a secret value is cut out like the preview hides that value.
        Assert.Equal(["Road Trip", "[hidden]"], status.LastResult.PlaylistResults.Select(item => item.Name).ToArray());
        Assert.Equal(["deezer", "lastfm", "listenbrainz", "qobuz", "spotify"],
            status.LastResult.AccountChecks.Select(item => item.ProviderId).Order().ToArray());
        Assert.Equal(5, status.LastResult.ProviderAccountsCreated);
    }

    [Fact]
    public async Task LastResult_IsEmptyForImportsRecordedBeforeResultsWereKept()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var at = DateTimeOffset.UtcNow.AddDays(-3);
            foreach (var resultJson in new[] { "{}", "{\"success\":true,\"summary\":\"older shape\"}", "{\"summary\":{" })
            {
                var auditId = Guid.CreateVersion7();
                db.AuditEvents.Add(MigrationAudit(auditId, _userId));
                db.LegacyEnvImports.Add(new LegacyEnvImportRecord
                {
                    Id = Guid.CreateVersion7(),
                    SourceSha256 = Sha256(resultJson),
                    SchemaVersion = "legacy-env-import-v4",
                    ActorUserId = _userId,
                    AuditEventId = auditId,
                    ResultJson = resultJson,
                    AppliedAt = at = at.AddHours(1)
                });
            }
            await db.SaveChangesAsync();
        }

        var status = await CreateService().GetStatusAsync();

        Assert.True(status.Completed);
        Assert.NotNull(status.LastAppliedAt);
        Assert.Null(status.LastResult);
    }
}
