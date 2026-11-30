using allstarr.Core.Capabilities;
using allstarr.Core.Configuration;
using allstarr.Core.Jobs;
using allstarr.Core.Playlists;
using allstarr.Core.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed partial class PlaylistOrchestrationIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Artwork_repair_skips_a_link_whose_cover_switch_is_off(bool importedFromVersionTwo)
    {
        await SetSpotifyArtworkLinkAsync(false);
        await using (var setup = await _factory.CreateDbContextAsync())
        {
            var link = await setup.PlaylistLinks.SingleAsync();
            link.TargetPlaylistId = "native-playlist";
            if (importedFromVersionTwo) link.RuleVersion = "legacy-env-import-v5";
            await setup.SaveChangesAsync();
        }
        UsePersonalizedSpotifySource();

        var options = new DurableJobOptions();
        var queue = new DurableJobQueue(_factory, options, new JobPayloadPolicy(options), new Clock(_now));
        await new DurableScheduleEngine(_factory, queue, new Clock(_now), ReleaseComposition.Development,
            playlists: _service).TickAsync();
        var repair = await _service.RepairSpotifyArtworkAsync(Context(), _link);

        Assert.Equal(DurableJobCompletionKind.Succeeded, repair.Kind);
        Assert.Null(_target.ArtworkOnlyBytes);
        Assert.Equal(0, _source.SummaryCalls);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.Jobs.Where(item => item.IdempotencyKey.StartsWith("spotify-artwork-repair:")).ToListAsync());
        Assert.False((await db.PlaylistLinks.SingleAsync()).SyncArtwork);
    }

    [Fact]
    public async Task Artwork_of_a_link_imported_from_version_two_stays_the_listeners_own_after_a_sync()
    {
        await SetSpotifyArtworkLinkAsync(false);
        await using (var setup = await _factory.CreateDbContextAsync())
        {
            (await setup.PlaylistLinks.SingleAsync()).RuleVersion = "legacy-env-import-v5";
            await setup.SaveChangesAsync();
        }
        UsePersonalizedSpotifySource();

        await _service.RunAsync(Context(), new(_link, 1406));

        await using var db = await _factory.CreateDbContextAsync();
        Assert.False((await db.PlaylistLinks.SingleAsync()).SyncArtwork);
        Assert.Equal(0, _source.ArtworkCalls);
        Assert.Null(_target.LastWrite!.Metadata.Artwork);
    }

    [Fact]
    public async Task A_link_into_an_existing_playlist_keeps_its_name_description_and_cover_on_the_first_sync()
    {
        await SetSpotifyArtworkLinkAsync(false);
        await using (var setup = await _factory.CreateDbContextAsync())
        {
            var link = await setup.PlaylistLinks.SingleAsync();
            link.TargetPlaylistId = "listener-playlist";
            link.DestinationMode = PlaylistDestinationMode.Existing;
            link.SyncName = link.SyncDescription = false;
            await setup.SaveChangesAsync();
        }
        _target.SeedMetadata("listener-playlist", "My Radar", "Kept by me", []);
        UsePersonalizedSpotifySource();

        await _service.RunAsync(Context(), new(_link, 1407));

        await using var db = await _factory.CreateDbContextAsync();
        Assert.False((await db.PlaylistLinks.SingleAsync()).SyncArtwork);
        Assert.Equal(0, _source.ArtworkCalls);
        var write = _target.LastWrite!;
        Assert.Equal("listener-playlist", write.BackendPlaylistId);
        Assert.Null(write.Metadata.Artwork);
        Assert.Equal(("My Radar", "Kept by me"), (write.Metadata.Name, write.Metadata.Description));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resuming_a_paused_playlist_runs_it_now_until_it_has_synced_once(bool synced)
    {
        var scheduleId = Guid.CreateVersion7();
        await using (var setup = await _factory.CreateDbContextAsync())
        {
            setup.JobSchedules.Add(new JobScheduleRecord
            {
                Id = scheduleId,
                OwnerUserId = _user,
                JobType = DurableScheduleEngine.PlaylistSyncJobType,
                CronExpression = "0 8 * * 1",
                TimeZoneId = "UTC",
                Enabled = true,
                NextRunAt = _now.AddDays(3),
                CreatedAt = _now,
                UpdatedAt = _now,
                Revision = 1
            });
            (await setup.PlaylistLinks.SingleAsync()).ScheduleId = scheduleId;
            await setup.SaveChangesAsync();
        }
        if (synced)
        {
            _source.Snapshot = Snapshot("resume", Entry(0, "one", "source-1", "One"));
            await _service.RunAsync(Context(), new(_link, 1501));
        }
        var controller = AppController(_service);

        foreach (var enabled in new[] { false, true })
        {
            await using var current = await _factory.CreateDbContextAsync();
            var revision = (await current.PlaylistLinks.AsNoTracking().SingleAsync()).Revision;
            Assert.IsType<OkObjectResult>(await controller.SetState(_link, new(revision, enabled), default));
        }

        await using var db = await _factory.CreateDbContextAsync();
        var schedule = await db.JobSchedules.SingleAsync(item => item.Id == scheduleId);
        Assert.True(schedule.Enabled);
        Assert.True((await db.PlaylistLinks.SingleAsync()).Enabled);
        Assert.Equal(synced ? DurableScheduleEngine.GetNextOccurrence("0 8 * * 1", "UTC", _now) : _now, schedule.NextRunAt);
    }

    private void UsePersonalizedSpotifySource()
    {
        _source.Snapshot = Snapshot("personalized") with
        {
            ProviderId = "spotify",
            ProviderAccountId = _spotifyArtworkAccount,
            Name = "Release Radar",
            SourceOwnerId = "spotify"
        };
        _target.CanWriteArtwork = true;
        _source.Artwork = ProviderOutcome<ProviderPlaylistArtwork>.Success(new([1, 2, 3], "image/jpeg"));
    }
}
