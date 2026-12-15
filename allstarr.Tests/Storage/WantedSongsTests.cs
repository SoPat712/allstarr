using System.Text.Json;
using allstarr.Core.ClientEvents;
using allstarr.Core.Enrichment;
using allstarr.Core.Health;
using allstarr.Core.Jobs;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Providers;
using allstarr.Core.Storage;
using allstarr.Core.Wanted;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed class WantedSongsTests : IAsyncLifetime
{
    private readonly Guid listener = Guid.CreateVersion7();
    private readonly Guid other = Guid.CreateVersion7();
    private readonly Guid link = Guid.CreateVersion7();
    private readonly Guid missing = Guid.CreateVersion7();
    private readonly Guid review = Guid.CreateVersion7();
    private readonly Clock clock = new(new DateTimeOffset(2026, 3, 2, 12, 0, 0, TimeSpan.Zero));
    private readonly Playlists playlists = new();
    private readonly Events events = new();
    private readonly RecordingListenerNotifications notices = new();
    private readonly List<(Guid Owner, Guid Run)> resumed = [];
    private SqliteTestDatabase database = null!;
    private Factory factory = null!;
    private DurableJobQueue queue = null!;
    private ProviderRuntimeHealth health = null!;
    private WantedSongs wanted = null!;

    public async Task InitializeAsync()
    {
        database = await SqliteTestDatabase.CreateAsync();
        factory = new(database.Options);
        var options = new DurableJobOptions();
        queue = new(factory, options, new JobPayloadPolicy(options), clock);
        health = new(clock: clock);
        await using (var db = factory.CreateDbContext())
        {
            foreach (var (id, name) in new[] { (listener, "Listener"), (other, "Other") })
                db.Users.Add(new UserRecord
                {
                    Id = id,
                    Enabled = true,
                    BackendType = "jellyfin",
                    BackendInstanceId = "backend",
                    BackendPrincipalId = name.ToLowerInvariant(),
                    DisplayName = name,
                    CreatedAt = clock.UtcNow,
                    UpdatedAt = clock.UtcNow
                });
            await db.SaveChangesAsync();
        }
        wanted = new(factory, playlists, queue, new TestBackendLibraryAccess(factory, "music"), clock,
            (context, run, _) => { resumed.Add((context.Principal!.UserId, run)); return Task.CompletedTask; }, notices, health, events);
        playlists.Owner = listener;
        playlists.Value = [new(link, "Road trip", [Miss(missing, TrackMatchState.Unresolved), Miss(review, TrackMatchState.Suggested)], new HashSet<Guid>())];
    }

    public async Task DisposeAsync() => await database.DisposeAsync();

    [Fact]
    public async Task TheScheduledCheckKeepsExactlyOneRetryQueuedForEveryListener()
    {
        var upkeep = new WantedSongsUpkeep(wanted, factory);
        Assert.Equal(UpkeepSchedules.WantedSongsJobType, upkeep.JobType);

        await upkeep.RunAsync(default);
        await upkeep.RunAsync(default);

        await using var db = factory.CreateDbContext();
        var owners = await db.Jobs.Where(item => item.Type == WantedSongs.JobType).Select(item => item.OwnerUserId).ToArrayAsync();
        Assert.Equal(new Guid?[] { listener, other }.Order(), owners.Order());
    }

    [Fact]
    public async Task PlaylistSongsNoServiceCanPlayAreListedWithAReasonAndTriedAtOnce()
    {
        var songs = await wanted.ListAsync(listener);
        Assert.Equal(2, songs.Count);
        var first = Assert.Single(songs, song => song.Cause == "noMatch");
        Assert.Equal(("playlist", "noMatch", "No service has this song yet.", "Road trip"), (first.Kind, first.Cause, first.Reason, first.PlaylistName));
        Assert.Equal("needsReview", Assert.Single(songs, song => song != first).Cause);
        Assert.All(songs, song => Assert.Equal((0, clock.UtcNow), (song.Attempts, song.NextTryAt)));
        Assert.All(events.Published, item => Assert.Equal("wanted.updated", item.Type));
        Assert.Equal(2, events.Published.Count(item => item.Json.Contains("\"state\":\"wanted\"", StringComparison.Ordinal)));
        Assert.Empty(await wanted.ListAsync(other));

        await wanted.RetryDueAsync(listener);
        await using var db = factory.CreateDbContext();
        var job = Assert.Single(await db.Jobs.Where(item => item.Type == TrackRematchJobHandler.Type).ToArrayAsync());
        var payload = JsonSerializer.Deserialize<PlaylistRematchJobPayload>(job.PayloadJson)!;
        Assert.Equal((link, true, listener), (payload.PlaylistLinkId!.Value, payload.RefreshPending, job.OwnerUserId!.Value));
        Assert.All(await wanted.ListAsync(listener), song =>
            Assert.Equal((1, clock.UtcNow, clock.UtcNow.AddHours(4)), (song.Attempts, song.LastTriedAt!.Value, song.NextTryAt)));
    }

    [Fact]
    public async Task RetriesClimbTheLadderAndThenComeBackWeekly()
    {
        Assert.Equal([TimeSpan.FromHours(4), TimeSpan.FromHours(24), TimeSpan.FromDays(7), TimeSpan.FromDays(7), TimeSpan.FromDays(7)],
            Enumerable.Range(1, 5).Select(WantedSongs.After));
        await wanted.ListAsync(listener);
        var gaps = new List<TimeSpan>();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var before = clock.UtcNow;
            var next = await wanted.RetryDueAsync(listener);
            gaps.Add(next!.Value - before);
            // Nothing is tried before its turn.
            clock.Now = next.Value.AddMinutes(-1);
            Assert.Equal(next, await wanted.RetryDueAsync(listener));
            clock.Now = next.Value;
        }
        Assert.Equal([TimeSpan.FromHours(4), TimeSpan.FromHours(24), TimeSpan.FromDays(7), TimeSpan.FromDays(7), TimeSpan.FromDays(7)], gaps);
        Assert.All(await wanted.ListAsync(listener), song => Assert.Equal(5, song.Attempts));
    }

    [Fact]
    public async Task ATurnDuringAServiceOutageWaitsForTheServiceInsteadOfCountingAsATry()
    {
        await wanted.ListAsync(listener);
        health.Record(ProviderRuntimeStatusKey.CreateAccountFree("deezer", ProviderCapabilities.Metadata), null, false, 50,
            "service_unavailable", retryAfter: TimeSpan.FromMinutes(10));

        await wanted.RetryDueAsync(listener);
        Assert.All(await wanted.ListAsync(listener), song =>
            Assert.Equal((0, "deezer", clock.UtcNow.AddHours(1)), (song.Attempts, song.WaitingOn, song.NextTryAt)));
        await using (var db = factory.CreateDbContext())
            Assert.False(await db.Jobs.AnyAsync(item => item.Type == TrackRematchJobHandler.Type));

        clock.Now = clock.UtcNow.AddHours(1);
        await wanted.RetryDueAsync(listener);
        Assert.All(await wanted.ListAsync(listener), song => Assert.Equal((1, (string?)null), (song.Attempts, song.WaitingOn)));
    }

    [Fact]
    public async Task ASongThatBecomesPlayableLeavesTheListAndTellsTheListener()
    {
        var songs = await wanted.ListAsync(listener);
        events.Published.Clear();
        playlists.Value = [new(link, "Road trip", [], new HashSet<Guid> { missing })];

        await wanted.ReconcileAsync(listener);

        Assert.Empty(await wanted.ListAsync(listener));
        var played = songs.Single(song => song.Cause == "noMatch");
        Assert.Contains(events.Published, item => item.Key == played.Id.ToString("D") && item.Json.Contains("\"state\":\"resolved\"", StringComparison.Ordinal));
        // The other song left the playlist; it is gone from the list, but nothing became playable.
        var gone = songs.Single(song => song.Cause == "needsReview");
        Assert.Contains(events.Published, item => item.Key == gone.Id.ToString("D") && item.Json.Contains("\"state\":\"removed\"", StringComparison.Ordinal));
        var notice = Assert.Single(notices.Raised);
        Assert.Equal((allstarr.Core.Notifications.ListenerNotificationKind.WantedSongPlayable, listener, $"wanted:{played.Id:N}:playable"),
            (notice.Kind, notice.UserId, notice.Key));
    }

    [Fact]
    public async Task AStoppedAdditionIsResumedOnItsTurnAndLeavesOnceItIsPlaced()
    {
        playlists.Value = [];
        var recording = Guid.CreateVersion7();
        var run = await AddRunAsync(recording, "Failed");

        var song = Assert.Single(await wanted.ListAsync(listener));
        Assert.Equal(("addition", "additionFailed", "Blue Album", "Band", run, $"ext-allstarr-song-{recording:D}"),
            (song.Kind, song.Cause, song.Title, song.Artist, song.PromotionRunId!.Value, song.ItemId));
        Assert.Equal($"trk_{recording:N}", allstarr.Core.ClientApiV2.V2WantedEndpoints.From(song).TrackId);

        await wanted.RetryDueAsync(listener);
        Assert.Equal((listener, run), Assert.Single(resumed));

        // While the resumed addition runs it stays on the list with its tries counted.
        await SetOutcomeAsync(run, "Queued");
        Assert.Equal(1, Assert.Single(await wanted.ListAsync(listener)).Attempts);

        await SetOutcomeAsync(run, "Placed");
        Assert.Empty(await wanted.ListAsync(listener));
        // The placed addition announces itself, so the wanted list adds no second notice.
        Assert.Empty(notices.Raised);
        // A cancelled addition was the listener's choice, so it never joins the list.
        await AddRunAsync(Guid.CreateVersion7(), "Cancelled");
        Assert.Empty(await wanted.ListAsync(listener));
    }

    [Fact]
    public async Task OnlyTheListenerCanBringTheirWantedSongForward()
    {
        var song = (await wanted.ListAsync(listener))[0];
        await wanted.RetryDueAsync(listener);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => wanted.RetryNowAsync(other, song.Id));

        var now = await wanted.RetryNowAsync(listener, song.Id);

        Assert.Equal(clock.UtcNow, now.NextTryAt);
        await using var db = factory.CreateDbContext();
        var job = Assert.Single(await db.Jobs.Where(item => item.Type == WantedSongs.JobType).ToArrayAsync());
        Assert.Equal((listener, clock.UtcNow), (job.OwnerUserId!.Value, job.AvailableAt));
    }

    [Fact]
    public async Task EachListenerHasOneRetryJobThatANudgeBringsForward()
    {
        await wanted.EnsureJobAsync(listener, nudge: false);
        await wanted.EnsureJobAsync(listener, nudge: false);
        await using (var db = factory.CreateDbContext())
        {
            var job = Assert.Single(await db.Jobs.Where(item => item.Type == WantedSongs.JobType).ToArrayAsync());
            job.State = DurableJobState.RetryScheduled;
            job.AvailableAt = clock.UtcNow.AddHours(1);
            await db.SaveChangesAsync();
        }
        await wanted.EnsureJobAsync(listener, nudge: true);
        await using var verify = factory.CreateDbContext();
        Assert.Equal(clock.UtcNow, (await verify.Jobs.SingleAsync(item => item.Type == WantedSongs.JobType)).AvailableAt);
    }

    private static WantedPlaylistMiss Miss(Guid id, TrackMatchState state) =>
        new(id, state == TrackMatchState.Unresolved ? "Lost Song" : "Maybe Song", ["Artist"], "Album", state);

    private async Task<Guid> AddRunAsync(Guid recording, string outcome)
    {
        var id = Guid.CreateVersion7();
        var job = await queue.EnqueueAsync(new DurableJobEnqueueRequest<Guid>(LibraryPromotionService.JobType, $"promotion:{id:N}", id, listener));
        var track = new PromotionTrack
        {
            RecordingId = recording,
            Song = new Song { CanonicalRecordingId = recording, Title = "Song", Artist = "Band", Album = "Blue Album" },
            Outcome = outcome == "Placed" ? "Placed" : "Failed"
        };
        await using var db = factory.CreateDbContext();
        db.Set<PromotionRunRecord>().Add(new()
        {
            Id = id,
            OwnerUserId = listener,
            JobId = job.JobId,
            RequestKey = "request-" + id.ToString("N"),
            RequestJson = JsonSerializer.Serialize(new PromoteSongRequest(recording, Guid.Empty, Guid.Empty, "music", "request") { Unit = "album" }),
            RootPath = "/music",
            PlanJson = JsonSerializer.Serialize(new PromotionAlbumPlan(new(), [track])),
            SourceSha256 = "",
            Outcome = outcome,
            CreatedAt = clock.UtcNow
        });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task SetOutcomeAsync(Guid id, string outcome)
    {
        await using var db = factory.CreateDbContext();
        (await db.Set<PromotionRunRecord>().SingleAsync(item => item.Id == id)).Outcome = outcome;
        await db.SaveChangesAsync();
    }

    private sealed class Factory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
    }

    private sealed class Clock(DateTimeOffset now) : IPlatformClock
    {
        public DateTimeOffset Now { get; set; } = now;
        public DateTimeOffset UtcNow => Now;
    }

    private sealed class Playlists : IWantedPlaylistSource
    {
        public Guid Owner { get; set; }
        public IReadOnlyList<WantedPlaylist> Value { get; set; } = [];
        public Task<IReadOnlyList<WantedPlaylist>> ReadAsync(Guid owner, CancellationToken token) =>
            Task.FromResult(owner == Owner ? Value : (IReadOnlyList<WantedPlaylist>)[]);
    }

    private sealed class Events : IClientEventPublisher
    {
        public List<ClientEvent> Published { get; } = [];
        public void Publish(Guid userId, ClientEvent value, string? deviceId = null) => Published.Add(value);
    }

}
