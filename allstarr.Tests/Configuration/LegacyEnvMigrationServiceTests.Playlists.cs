using allstarr.Core.Configuration;
using allstarr.Core.Playlists;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed partial class LegacyEnvMigrationServiceTests
{
    private const string OnePlaylist =
        """SPOTIFY_IMPORT_PLAYLISTS=[["Discover Weekly","source-id","target-id","first","0 8 * * 1"]]""";

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Playlists_AreAddedPausedWithAReasonWhenSpotifyFailsItsCheckOrVersionTwoHadSyncOff(
        bool spotifyAnswers, bool syncWasOn)
    {
        var service = CreateService(verifier: new UpgradeVerifier(() => Task.FromResult(spotifyAnswers)));
        var preview = await service.PreviewAsync(Source($"""
            SPOTIFY_API_SESSION_COOKIE=fixture-cookie
            SPOTIFY_IMPORT_ENABLED={(syncWasOn ? "true" : "false")}
            {OnePlaylist}
            """), Actor());
        var planned = Assert.Single(preview.PlaylistHandoffs);
        Assert.Equal("import_playlist_link", planned.Action);
        Assert.Equal(!syncWasOn, planned.Reason!.Contains("will be added paused", StringComparison.Ordinal));

        var result = await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());

        Assert.Equal(1, result.PlaylistLinksCreated);
        Assert.Equal(1, result.PlaylistLinksPaused);
        var outcome = Assert.Single(result.PlaylistResults);
        Assert.Equal("linked_paused", outcome.Outcome);
        Assert.False(outcome.Enabled);
        Assert.Equal(!spotifyAnswers, outcome.Reason!.Contains(
            "Reconnect Spotify in Sources → Accounts, then resume the playlist", StringComparison.Ordinal));
        Assert.Equal(!syncWasOn, outcome.Reason.Contains("off in version 2", StringComparison.Ordinal));
        await using var db = await _factory.CreateDbContextAsync();
        var link = await db.PlaylistLinks.SingleAsync();
        var schedule = await db.JobSchedules.SingleAsync();
        Assert.False(link.Enabled);
        Assert.False(schedule.Enabled);
        Assert.Null(schedule.NextRunAt);
        Assert.Equal(schedule.Id, link.ScheduleId);
        Assert.Equal("0 8 * * 1", schedule.CronExpression);
        Assert.Equal(spotifyAnswers, (await db.ProviderAccounts.SingleAsync()).Enabled);
    }

    [Fact]
    public async Task Playlists_ImportingTheSameFileAgainAfterConnectingSpotifyAddsTheMissingLinks()
    {
        var source = Source($"""
            CACHE_LYRICS_DAYS=30
            {OnePlaylist}
            """);
        var service = CreateService();
        var first = await service.PreviewAsync(source, Actor());
        Assert.False(first.PreviouslyImported);
        Assert.Equal("requires_source_account", Assert.Single(first.PlaylistHandoffs).Action);
        var firstResult = await service.ApplyAsync(first.PreviewToken, first.Revision, true, Actor());
        Assert.Equal(0, firstResult.PlaylistLinksCreated);
        Assert.Equal(1, firstResult.PlaylistHandoffsPending);
        Assert.Equal("requires_source_account", Assert.Single(firstResult.PlaylistResults).Outcome);

        var spotifyAccountId = Guid.CreateVersion7();
        await using (var connect = await _factory.CreateDbContextAsync())
        {
            connect.ProviderAccounts.Add(new ProviderAccountRecord
            {
                Id = spotifyAccountId,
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

        var again = await service.PreviewAsync(source, Actor());
        Assert.True(again.PreviouslyImported);
        Assert.False(again.NothingMissing);
        Assert.Equal(1, again.PlaylistLinkCount);
        Assert.Equal("import_playlist_link", Assert.Single(again.PlaylistHandoffs).Action);
        Assert.Equal("kept_existing", Assert.Single(again.Items, item => item.Key == "CACHE_LYRICS_DAYS").Action);
        Assert.Empty(again.Conflicts);
        Assert.Contains(again.Notices, notice => notice.Contains("adds only what is still missing", StringComparison.Ordinal));
        Assert.Contains(again.Notices, notice => notice.Contains("Spotify Import", StringComparison.Ordinal));
        var againResult = await service.ApplyAsync(again.PreviewToken, again.Revision, true, Actor());
        Assert.False(againResult.AlreadyApplied);
        Assert.Equal(1, againResult.PlaylistLinksCreated);
        Assert.Equal(1, againResult.SchedulesCreated);
        Assert.Equal(0, againResult.SettingsImported);
        Assert.Equal(first.SourceSha256, againResult.SourceFingerprint);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var link = await db.PlaylistLinks.SingleAsync();
            Assert.Equal(spotifyAccountId, link.ProviderAccountId);
            Assert.True(link.Enabled);
            Assert.Equal("target-id", link.TargetPlaylistId);
            Assert.Equal(2, await db.LegacyEnvImports.CountAsync());
        }

        var restarted = CreateService();
        var third = await restarted.PreviewAsync(source, Actor());
        Assert.True(third.NothingMissing);
        Assert.Contains(third.Notices, notice => notice.Contains("already imported", StringComparison.Ordinal));
        var thirdResult = await restarted.ApplyAsync(third.PreviewToken, third.Revision, true, Actor());
        Assert.True(thirdResult.AlreadyApplied);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Single(await verify.PlaylistLinks.ToListAsync());
        Assert.Single(await verify.JobSchedules.ToListAsync());
        Assert.Equal(2, await verify.LegacyEnvImports.CountAsync());
        Assert.Equal(2, await verify.AuditEvents.CountAsync());
    }

    [Fact]
    public async Task Playlists_WithSeveralSharedSpotifyAccountsGoToTheOldestEnabledOne()
    {
        var start = DateTimeOffset.UtcNow.AddDays(-10);
        var oldestOff = Guid.CreateVersion7();
        var olderOn = Guid.CreateVersion7();
        var newerOn = Guid.CreateVersion7();
        await using (var seed = await _factory.CreateDbContextAsync())
        {
            foreach (var (id, enabled, age) in new[] { (newerOn, true, 2), (oldestOff, false, 0), (olderOn, true, 1) })
            {
                seed.ProviderAccounts.Add(new ProviderAccountRecord
                {
                    Id = id,
                    ProviderId = "spotify",
                    DisplayName = "Spotify",
                    Enabled = enabled,
                    CreatedAt = start.AddDays(age),
                    UpdatedAt = start.AddDays(age),
                    Revision = 1
                });
            }
            await seed.SaveChangesAsync();
        }

        var service = CreateService();
        var preview = await service.PreviewAsync(Source(OnePlaylist), Actor());
        Assert.Equal("import_playlist_link", Assert.Single(preview.PlaylistHandoffs).Action);
        var result = await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());

        Assert.Equal(1, result.PlaylistLinksCreated);
        Assert.Equal("linked", Assert.Single(result.PlaylistResults).Outcome);
        await using var db = await _factory.CreateDbContextAsync();
        var link = await db.PlaylistLinks.SingleAsync();
        Assert.Equal(olderOn, link.ProviderAccountId);
        Assert.True(link.Enabled);
    }

    [Fact]
    public async Task Playlists_ImportingTheSameFileTwiceWithNothingMissingChangesNothingAndSaysSo()
    {
        var verifier = new UpgradeVerifier(() => Task.FromResult(true));
        var source = Source($"""
            SPOTIFY_API_SESSION_COOKIE=fixture-cookie
            {OnePlaylist}
            """);
        var service = CreateService(verifier: verifier);
        var first = await service.PreviewAsync(source, Actor());
        await service.ApplyAsync(first.PreviewToken, first.Revision, true, Actor());

        var restarted = CreateService(verifier: verifier);
        var again = await restarted.PreviewAsync(source, Actor());
        Assert.True(again.PreviouslyImported);
        Assert.True(again.NothingMissing);
        Assert.Equal(0, again.PlaylistLinkCount);
        var account = Assert.Single(again.ProviderAccounts);
        Assert.Equal("kept_existing", account.Action);
        Assert.Equal("Your saved Spotify account is kept as it is, so the Spotify values in this file are not used.", account.Reason);
        var result = await restarted.ApplyAsync(again.PreviewToken, again.Revision, true, Actor());

        Assert.True(result.AlreadyApplied);
        Assert.Equal(1, verifier.Calls);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Single(await db.PlaylistLinks.ToListAsync());
        Assert.Single(await db.JobSchedules.ToListAsync());
        Assert.Single(await db.ProviderAccounts.ToListAsync());
        Assert.Single(await db.LegacyEnvImports.ToListAsync());
        Assert.Single(await db.AuditEvents.ToListAsync());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(-1)]
    public async Task Playlists_AnEntryWithoutAPlaylistIdGoesOnlyIntoTheOneMediaServerPlaylistWithExactlyThatName(int matches)
    {
        var playlists = new NamedPlaylists(matches < 0,
            [.. Enumerable.Range(1, Math.Max(0, matches)).Select(index => new BackendPlaylistSummary($"jf-{index}", "Discover Weekly")),
             new BackendPlaylistSummary("jf-near", "Discover Weekly (old)"),
             new BackendPlaylistSummary("jf-case", "discover weekly")]);
        var service = CreateService(verifier: new UpgradeVerifier(() => Task.FromResult(true)), playlistTargets: playlists);
        var preview = await service.PreviewAsync(Source("""
            SPOTIFY_API_SESSION_COOKIE=fixture-cookie
            SPOTIFY_IMPORT_PLAYLISTS=[["Discover Weekly","source-id"]]
            """), Actor());

        var planned = Assert.Single(preview.PlaylistHandoffs);
        Assert.Equal(("Discover Weekly", "jellyfin-user-id"), Assert.Single(playlists.Queries));
        var result = await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());
        await using var db = await _factory.CreateDbContextAsync();
        if (matches == 1)
        {
            Assert.Equal("import_playlist_link", planned.Action);
            Assert.Equal("jf-1", planned.JellyfinTargetPlaylistId);
            Assert.Equal("jf-1", (await db.PlaylistLinks.SingleAsync()).TargetPlaylistId);
            Assert.Equal("linked", Assert.Single(result.PlaylistResults).Outcome);
            return;
        }
        Assert.Equal("requires_target_selection", planned.Action);
        Assert.Contains(matches < 0 ? "could not be read" : matches == 0 ? "named exactly" : "2 playlists", planned.Reason);
        Assert.Empty(await db.PlaylistLinks.ToListAsync());
        Assert.Empty(await db.JobSchedules.ToListAsync());
        Assert.Equal(1, result.PlaylistHandoffsPending);
        var outcome = Assert.Single(result.PlaylistResults);
        Assert.Equal(("requires_target_selection", planned.Reason), (outcome.Outcome, outcome.Reason));
    }

    [Fact]
    public async Task Playlists_TheOlderIdAndNameListsBecomeLinksIntoThePlaylistsOfThoseNames()
    {
        var playlists = new NamedPlaylists(false,
            [new BackendPlaylistSummary("jf-discover", "Discover Weekly"), new BackendPlaylistSummary("jf-radar", "Release Radar")]);
        var service = CreateService(verifier: new UpgradeVerifier(() => Task.FromResult(true)), playlistTargets: playlists);
        var preview = await service.PreviewAsync(Source("""
            SPOTIFY_API_SESSION_COOKIE=fixture-cookie
            SPOTIFY_IMPORT_PLAYLIST_IDS=source-a,source-b
            SPOTIFY_IMPORT_PLAYLIST_NAMES=Discover Weekly,Release Radar
            SPOTIFY_IMPORT_PLAYLIST_LOCAL_TRACKS_POSITIONS=last,first
            """), Actor());

        Assert.Equal("import_playlist_links", Assert.Single(preview.Items, item => item.Key == "SPOTIFY_IMPORT_PLAYLIST_IDS").Action);
        Assert.Equal(2, preview.PlaylistLinkCount);
        var result = await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());
        Assert.Equal(2, result.PlaylistLinksCreated);
        await using var db = await _factory.CreateDbContextAsync();
        var links = await db.PlaylistLinks.OrderBy(item => item.SourcePlaylistId).ToListAsync();
        Assert.Equal(new[] { ("source-a", "jf-discover"), ("source-b", "jf-radar") },
            links.Select(item => (item.SourcePlaylistId, item.TargetPlaylistId!)).ToArray());
        Assert.All(await db.JobSchedules.ToListAsync(), schedule => Assert.Equal("0 8 * * *", schedule.CronExpression));
    }

    private sealed class NamedPlaylists(bool unavailable, IReadOnlyList<BackendPlaylistSummary> playlists)
        : IBackendPlaylistTargetResolver, IBackendPlaylistTarget
    {
        public List<(string Query, string Principal)> Queries { get; } = [];
        public IBackendPlaylistTarget Resolve(string targetProtocol) => this;
        public BackendPlaylistFamily Family => BackendPlaylistFamily.Jellyfin;
        public BackendPlaylistTargetCapabilities Capabilities { get; } = new(true, true, true, true, true, true, true, false, false);

        public Task<BackendPlaylistTargetResult<IReadOnlyList<BackendPlaylistSummary>>> ListAsync(
            BackendPlaylistTargetContext context, string? query, int limit, CancellationToken cancellationToken)
        {
            Queries.Add((query ?? "", context.VerifiedPrincipalId));
            return Task.FromResult(unavailable
                ? new BackendPlaylistTargetResult<IReadOnlyList<BackendPlaylistSummary>>(BackendPlaylistTargetStatus.BackendFailure)
                : new BackendPlaylistTargetResult<IReadOnlyList<BackendPlaylistSummary>>(BackendPlaylistTargetStatus.Success,
                    playlists.Where(item => query == null || item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray()));
        }

        public Task<BackendPlaylistTargetResult<BackendPlaylistArtwork>> ReadArtworkAsync(BackendPlaylistTargetContext context,
            string backendPlaylistId, string? artworkReference, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<BackendPlaylistTargetResult<BackendPlaylistSnapshot?>> FindByNameAsync(BackendPlaylistTargetContext context,
            string name, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<BackendPlaylistTargetResult<BackendPlaylistSnapshot>> ReadAsync(BackendPlaylistTargetContext context,
            string backendPlaylistId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<BackendPlaylistTargetResult<BackendPlaylistWriteReceipt>> WriteAsync(BackendPlaylistTargetContext context,
            BackendPlaylistWriteRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
