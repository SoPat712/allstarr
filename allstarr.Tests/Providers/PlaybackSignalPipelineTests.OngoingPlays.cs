using allstarr.Core.Storage;
using allstarr.Core.Jobs;
using allstarr.Core.Playback;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

/// <summary>Apps that name no play session, as Feishin doesn't: which reports are one play, and where it began.</summary>
public sealed partial class PlaybackSignalPipelineTests
{
    private async Task<(ListeningEventRecord[] Listens, PlaybackSignalPayload[] Delivered)> PlayAsync(DateTimeOffset startedAt,
        params (int Second, PlaybackTransition Transition, double Position, string? Session)[] reports)
    {
        var pipeline = new PlaybackSignalPipeline(jobs);
        foreach (var (second, transition, position, session) in reports)
        {
            clock.UtcNow = startedAt.AddSeconds(second);
            await pipeline.RecordAsync(Signal(transition, "track-1", (long)(position * TimeSpan.TicksPerSecond)) with { PlaySessionId = session });
        }
        var delivery = new KeepingScrobbles();
        var handler = new PlaybackSignalJobHandler(delivery, new Lyrics(), factory, new PlaybackTrackResolver(factory, new TestBackendLibraryAccess(factory, "music")));
        while (await jobs.ClaimNextAsync("worker", [PlaybackSignalPipeline.JobType]) is { } claim)
        {
            Assert.Equal(DurableJobCompletionKind.Succeeded, (await handler.ExecuteAsync(new(claim, EmptyServices.Instance), default)).Kind);
            await jobs.CompleteAsync(claim, DurableJobCompletion.Success());
        }
        await using var db = await factory.CreateDbContextAsync();
        return ([.. (await db.ListeningEvents.AsNoTracking().ToListAsync()).OrderBy(item => item.StartedAt)], [.. delivery.Payloads]);
    }

    [Fact]
    public async Task AnEndGivenAThousandTimesTooFarStaysTheSamePlayOnTheSameDay()
    {
        var startedAt = clock.UtcNow;
        var (listens, delivered) = await PlayAsync(startedAt, (0, PlaybackTransition.Start, 0, null), (40, PlaybackTransition.Progress, 40, null),
            (80, PlaybackTransition.Progress, 80, null), (120, PlaybackTransition.Stop, 120_000, null));

        var listen = Assert.Single(listens);
        Assert.Equal((ListeningEventState.Completed, startedAt, startedAt, TimeSpan.FromSeconds(120).Ticks),
            (listen.State, listen.StartedAt, listen.ListenedAt, listen.PositionTicks));
        // Scrobble services are told when the play began: the time of the report less its position.
        Assert.All(delivered, payload => Assert.Equal(startedAt, payload.ObservedAt - TimeSpan.FromTicks(payload.PositionTicks ?? 0)));
        // One key means one scrobble, however many reports follow.
        Assert.Single(delivered.Where(payload => payload.Transition != PlaybackTransition.Start)
            .Select(ScopedPlaybackScrobbleDelivery.CheckpointKey).Distinct());
    }

    [Theory]
    [InlineData(PlaybackTransition.Stop)]
    [InlineData(PlaybackTransition.Progress)]
    public async Task AJumpToTheEndIsNoListenForTheScrobbleServicesEither(PlaybackTransition reported)
    {
        var (_, delivered) = await PlayAsync(clock.UtcNow, (0, PlaybackTransition.Start, 0, null), (5, reported, 118, null));

        Assert.False(ScopedPlaybackScrobbleDelivery.EligibleForCompletedScrobble(120_000,
            Assert.Single(delivered, payload => payload.Transition == reported).PositionTicks));
    }

    [Fact]
    public async Task APauseAndASkipAheadAreStillOnePlay()
    {
        var startedAt = clock.UtcNow;
        var (listens, _) = await PlayAsync(startedAt, (0, PlaybackTransition.Start, 0, null), (20, PlaybackTransition.Progress, 20, null),
            // Paused for ten minutes, then moved from 0:30 to 1:20 and heard to the end.
            (630, PlaybackTransition.Progress, 30, null), (640, PlaybackTransition.Progress, 80, null), (680, PlaybackTransition.Stop, 120, null),
            (681, PlaybackTransition.Progress, 120, null), (690, PlaybackTransition.Stop, 120, null));

        var listen = Assert.Single(listens);
        Assert.Equal((ListeningEventState.Completed, startedAt), (listen.State, listen.StartedAt));
    }

    // Feishin reports a song stopped, at its end, once three quarters were heard, says right after that it is still playing,
    // and nothing when the next song starts.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASongReportedStoppedWhileItPlaysOnIsOneListen(bool pausedNearTheEnd)
    {
        var startedAt = clock.UtcNow;
        var (listens, delivered) = await PlayAsync(startedAt, [(0, PlaybackTransition.Start, 0, null), (90, PlaybackTransition.Stop, 120_000, null),
            (90, PlaybackTransition.Progress, 89.9, null),
            .. pausedNearTheEnd ? [(100, PlaybackTransition.Progress, 100, null), (400, PlaybackTransition.Progress, 100, null)] : Array.Empty<(int, PlaybackTransition, double, string?)>(),
            (450, PlaybackTransition.InferredStop, pausedNearTheEnd ? 100 : 89.9, null),
            (460, PlaybackTransition.Start, 0, null), (480, PlaybackTransition.InferredStop, 0, null)]);

        Assert.Equal([(ListeningEventState.Completed, startedAt), (ListeningEventState.Abandoned, startedAt.AddSeconds(460))],
            listens.Select(item => (item.State, item.StartedAt!.Value)));
        Assert.Single(delivered.Where(payload => payload.Transition != PlaybackTransition.Start && payload.ObservedAt < startedAt.AddSeconds(460))
            .Select(ScopedPlaybackScrobbleDelivery.CheckpointKey).Distinct());
    }

    [Theory]
    [InlineData(PlaybackTransition.Start)]
    [InlineData(PlaybackTransition.Progress)]
    public async Task ASongPlayedAgainIsAnotherListen(PlaybackTransition again)
    {
        var startedAt = clock.UtcNow;
        var (listens, _) = await PlayAsync(startedAt, (0, PlaybackTransition.Start, 0, null), (70, PlaybackTransition.Progress, 70, null),
            (118, PlaybackTransition.Progress, 118, null), (120, again, 0, null), (192, PlaybackTransition.Progress, 72, null),
            (240, PlaybackTransition.Stop, 120, null));

        Assert.Equal([(ListeningEventState.Completed, startedAt), (ListeningEventState.Completed, startedAt.AddSeconds(120))],
            listens.Select(item => (item.State, item.StartedAt!.Value)));
    }

    // When an app moves on without a stop, the stop is worked out from its next report and names no session.
    [Fact]
    public async Task AStopWorkedOutForAnAppWithSessionsEndsThatSessionsPlay()
    {
        var startedAt = clock.UtcNow;
        var (listens, _) = await PlayAsync(startedAt, (0, PlaybackTransition.Start, 0, "session-1"), (30, PlaybackTransition.Progress, 30, "session-1"),
            (75, PlaybackTransition.InferredStop, 30, null));

        Assert.Equal((ListeningEventState.Abandoned, startedAt), (Assert.Single(listens).State, listens[0].StartedAt));
    }

    private sealed class KeepingScrobbles : IScopedPlaybackScrobbleDelivery
    {
        public List<PlaybackSignalPayload> Payloads { get; } = [];
        public Task DeliverAsync(PlaybackSignalPayload payload, CancellationToken cancellationToken)
        {
            Payloads.Add(payload);
            return Task.CompletedTask;
        }
    }
}
