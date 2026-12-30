using allstarr.Core.Jobs;
using allstarr.Core.Playlists;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed partial class PlaylistOrchestrationIntegrationTests
{
    [Fact]
    public async Task Removing_a_link_cancels_its_waiting_and_running_work_and_leaves_other_links_alone()
    {
        var queue = Queue();
        var running = await queue.EnqueueAsync(new DurableJobEnqueueRequest<PlaylistMaterializationJobPayload>(
            "playlist.materialize", "removed-running", new(_link, 1), _user));
        var claim = Assert.IsType<DurableJobClaim>(await queue.ClaimNextAsync("removed-worker"));
        Assert.Equal(running.JobId, claim.JobId);
        var waiting = await queue.EnqueueAsync(new DurableJobEnqueueRequest<PlaylistMaterializationJobPayload>(
            "playlist.materialize", "removed-waiting", new(_link, 2), _user));
        var other = await queue.EnqueueAsync(new DurableJobEnqueueRequest<PlaylistMaterializationJobPayload>(
            "playlist.materialize", "other-link", new(Guid.CreateVersion7(), 1), _user));

        await DeleteLinkAsync();

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var cancelled = await db.Jobs.SingleAsync(item => item.Id == waiting.JobId);
            Assert.Equal(DurableJobState.Cancelled, cancelled.State);
            Assert.NotNull(cancelled.CompletedAt);
            var stopping = await db.Jobs.SingleAsync(item => item.Id == running.JobId);
            Assert.Equal(DurableJobState.Running, stopping.State);
            Assert.NotNull(stopping.CancellationRequestedAt);
            Assert.Equal(DurableJobState.Pending, (await db.Jobs.SingleAsync(item => item.Id == other.JobId)).State);
        }
        // The worker sees the running attempt is no longer current, and whatever it reports closes it as cancelled.
        Assert.False(await queue.IsExecutionCurrentAsync(claim));
        await queue.CompleteAsync(claim, DurableJobCompletion.Retry("handler_exception", "Sequence contains no elements."));
        await using var read = await _factory.CreateDbContextAsync();
        Assert.Equal(DurableJobState.Cancelled, (await read.Jobs.SingleAsync(item => item.Id == running.JobId)).State);
    }

    [Fact]
    public async Task A_link_removed_while_its_sync_reads_the_source_ends_as_cancelled_without_matching_or_writing()
    {
        await SetSpotifyArtworkLinkAsync(false);
        _source.Snapshot = Snapshot("removed-mid-sync", Entry(0, "one", "source-1", "One")) with
        {
            ProviderId = "spotify",
            ProviderAccountId = _spotifyArtworkAccount,
            Name = "Release Radar",
            SourceOwnerId = "spotify"
        };
        // The admin removes the link while the source is being read, after the job loaded it.
        _source.DuringCollect = async () =>
        {
            _source.DuringCollect = null;
            await DeleteLinkAsync();
        };
        var queue = Queue();
        await queue.EnqueueAsync(new DurableJobEnqueueRequest<PlaylistMaterializationJobPayload>(
            "playlist.materialize", "removed-mid-sync", new(_link, 1), _user,
            ProviderAccountId: _spotifyArtworkAccount, Capability: "playlist"));
        var claim = Assert.IsType<DurableJobClaim>(await queue.ClaimNextAsync("removed-worker"));
        var handler = new PlaylistMaterializationJobHandler(_factory, _service, new TestClock(_now));

        var completion = await handler.ExecuteAsync(new DurableJobExecutionContext(claim, EmptyServices.Instance), default);

        Assert.Equal(DurableJobCompletionKind.Cancelled, completion.Kind);
        Assert.Equal(1, _source.CollectCalls);
        Assert.Equal(0, _target.WriteCalls);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Empty(await db.TrackMatches.ToListAsync());
            Assert.Empty(await db.PlaylistSourceSnapshots.ToListAsync());
            Assert.Empty(await db.ExternalMetadataSnapshots.Where(item => item.ResourceKind == "playlist-artwork-policy").ToListAsync());
        }

        // A later attempt for the removed link finishes at once, without reading or matching anything.
        await queue.CompleteAsync(claim, completion);
        await queue.EnqueueAsync(new DurableJobEnqueueRequest<PlaylistMaterializationJobPayload>(
            "playlist.materialize", "removed-retry", new(_link, 2), _user));
        var retry = Assert.IsType<DurableJobClaim>(await queue.ClaimNextAsync("removed-worker"));
        var again = await handler.ExecuteAsync(new DurableJobExecutionContext(retry, EmptyServices.Instance), default);
        Assert.Equal(DurableJobCompletionKind.Cancelled, again.Kind);
        Assert.Equal(1, _source.CollectCalls);
    }

    [Fact]
    public async Task Cover_repair_for_a_removed_link_ends_as_cancelled()
    {
        await SetSpotifyArtworkLinkAsync(true);
        await DeleteLinkAsync();

        var result = await _service.RepairSpotifyArtworkAsync(Context(), _link);

        Assert.Equal(DurableJobCompletionKind.Cancelled, result.Kind);
        Assert.Equal(0, _source.SummaryCalls);
    }

    private DurableJobQueue Queue()
    {
        var options = new DurableJobOptions();
        return new DurableJobQueue(_factory, options, new JobPayloadPolicy(options), new TestClock(_now));
    }

    private async Task DeleteLinkAsync()
    {
        long revision;
        await using (var db = await _factory.CreateDbContextAsync())
            revision = (await db.PlaylistLinks.AsNoTracking().SingleAsync(item => item.Id == _link)).Revision;
        var persistence = new PlaylistPersistenceService(_factory, new(_factory), new TestClock(_now), _trackMatches,
            new TestBackendLibraryAccess(_factory, "music"));
        await persistence.DeleteLinkAsync(Context(), _link, revision);
    }
}
