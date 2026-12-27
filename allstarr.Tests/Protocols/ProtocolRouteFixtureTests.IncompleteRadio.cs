using System.Text.Json.Nodes;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Identity;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    // A radio its time limit cut short is asked again by the next request. The limit's timer fires a millisecond before
    // the clock reaches the deadline here, as real timers can; the short radio then looked in time and was kept.
    [Fact]
    public async Task ExternalSongRadio_CutShortByItsBudgetIsNotKeptForTheNextRequest()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var slow = new TaskCompletionSource<List<Song>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = IncompleteRadioGateway(() => { asked.TrySetResult(); return slow.Task; });
        using var factory = RadioFactory("Jellyfin", gateway, new EarlyTimers(clock));
        using var client = factory.CreateClient();

        var pending = IncompleteRadioAsync(client);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromMilliseconds(2699));
        Assert.Equal(["ext-deezer-song-42"], await pending.WaitAsync(TimeSpan.FromSeconds(10)));

        slow.SetResult([RadioSong("43", "Similar")]);
        Assert.Equal(["ext-deezer-song-42", "ext-deezer-song-43"], await IncompleteRadioAsync(client));
        gateway.Verify(service => service.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "42", 50), Times.Exactly(2));
    }

    // A service that fails at once, or answers with nothing as the gateway does for a failed one, leaves the seed alone.
    // That list was kept for six hours; it is now asked again after a minute.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExternalSongRadio_SeedAloneAfterAQuickFailureIsAskedAgainAfterAMinute(bool throws)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var down = true;
        var gateway = IncompleteRadioGateway(() => !down ? Task.FromResult<List<Song>>([RadioSong("43", "Similar")])
            : throws ? Task.FromException<List<Song>>(new HttpRequestException("down")) : Task.FromResult<List<Song>>([]));
        using var factory = RadioFactory("Jellyfin", gateway, new EarlyTimers(clock));
        using var client = factory.CreateClient();

        Assert.Equal(["ext-deezer-song-42"], await IncompleteRadioAsync(client));
        down = false;
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(["ext-deezer-song-42", "ext-deezer-song-43"], await IncompleteRadioAsync(client));
    }

    // A complete radio is still kept, so the same request asks nothing again.
    [Fact]
    public async Task ExternalSongRadio_CompleteIsKeptPastAMinute()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var gateway = IncompleteRadioGateway(() => Task.FromResult<List<Song>>([RadioSong("43", "Similar")]));
        using var factory = RadioFactory("Jellyfin", gateway, new EarlyTimers(clock));
        using var client = factory.CreateClient();

        await IncompleteRadioAsync(client);
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(["ext-deezer-song-42", "ext-deezer-song-43"], await IncompleteRadioAsync(client));
        gateway.Verify(service => service.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "42", 50), Times.Once);
    }

    // The radio ends at 2.7 seconds with its seed; a stall while it was written out ran into the answer's hard limit at 3
    // seconds, and the listener got an empty mix.
    [Fact]
    public async Task ExternalSongRadio_AShortStallAfterTheBudgetStillReturnsTheSeed()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stalled = new ManualResetEventSlim();
        var gateway = IncompleteRadioGateway(() => { asked.TrySetResult(); return new TaskCompletionSource<List<Song>>().Task; });
        using var factory = RadioFactory("Jellyfin", gateway, new EarlyTimers(clock), items =>
        {
            if (items.Count == 0) return;
            writing.TrySetResult();
            Assert.True(stalled.Wait(TimeSpan.FromSeconds(20)));
        });
        using var client = factory.CreateClient();

        var pending = IncompleteRadioAsync(client);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromMilliseconds(2700));
        await writing.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromMilliseconds(400));
        await Task.WhenAny(pending, Task.Delay(TimeSpan.FromMilliseconds(500)));
        stalled.Set();
        Assert.Equal(["ext-deezer-song-42"], await pending.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // A stall that doesn't end still gets an answer.
    [Fact]
    public async Task ExternalSongRadio_ALongStallAfterTheBudgetAnswersEmpty()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stalled = new ManualResetEventSlim();
        var gateway = IncompleteRadioGateway(() => { asked.TrySetResult(); return new TaskCompletionSource<List<Song>>().Task; });
        var timers = new EarlyTimers(clock);
        using var factory = RadioFactory("Jellyfin", gateway, timers, items =>
        {
            if (items.Count == 0) return;
            writing.TrySetResult();
            stalled.Wait(TimeSpan.FromSeconds(20));
        });
        using var client = factory.CreateClient();
        try
        {
            var pending = IncompleteRadioAsync(client);
            await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            clock.Advance(TimeSpan.FromMilliseconds(2700));
            await writing.Task.WaitAsync(TimeSpan.FromSeconds(10));
            clock.Advance(TimeSpan.FromMilliseconds(400));
            await WaitUntilAsync(() => timers.Created(TimeSpan.FromSeconds(1)));
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Empty(await pending.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally { stalled.Set(); }
    }

    // An artist whose songs a service needed longer than the budget for gave an app an empty mix, though the same request
    // a moment later had them. A radio without any song is read once more before the answer, and only once.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExternalArtistRadio_WithNoSongInTimeIsReadOnceMoreBeforeAnswering(bool answers)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var slow = new TaskCompletionSource<List<Song>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = 0;
        var gateway = IncompleteRadioGateway(() => Task.FromResult<List<Song>>([]));
        gateway.Setup(service => service.GetArtistAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "42")).ReturnsAsync(RadioArtist("42"));
        gateway.Setup(service => service.GetSimilarArtistsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "42", 5)).ReturnsAsync([]);
        gateway.Setup(service => service.GetArtistTracksAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "42"))
            .Returns(() => { Interlocked.Increment(ref asked); return slow.Task; });
        gateway.Setup(service => service.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "own", 50)).ReturnsAsync([]);
        var timers = new EarlyTimers(clock);
        using var factory = RadioFactory("Jellyfin", gateway, timers);
        using var client = factory.CreateClient();

        var pending = client.GetStringAsync("/Artists/ext-deezer-artist-42/InstantMix?Limit=50&api_key=fixture-key");
        await WaitUntilAsync(() => Volatile.Read(ref asked) == 1);
        clock.Advance(TimeSpan.FromMilliseconds(2699));
        await WaitUntilAsync(() => Volatile.Read(ref asked) == 2);
        // Past the limit for the whole answer, and past what a radio with songs may take after it.
        clock.Advance(TimeSpan.FromMilliseconds(400));
        await WaitUntilAsync(() => timers.Created(TimeSpan.FromSeconds(5)));
        clock.Advance(TimeSpan.FromSeconds(1.5));
        Assert.False(pending.IsCompleted);
        if (answers) slow.SetResult([RadioSong("own", "Own track")]);
        else clock.Advance(TimeSpan.FromSeconds(4));

        var ids = ReadRadioIds(await pending.WaitAsync(TimeSpan.FromSeconds(10)), "Jellyfin", "json", "");
        Assert.Equal(answers ? ["ext-deezer-song-own"] : [], ids);
        Assert.Equal(2, asked);
    }

    // A failed service's radio, for a service song and for a library song with a service copy, was kept as an empty list
    // for ten minutes. It is asked again after a minute, and a complete one is still kept.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task ClientApiV2_AutoplayAsksAFailedRadioAgainAfterAMinute(bool library, bool fails)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow.AddMinutes(-5));
        var seed = AutoplaySeedSong("seedsong", "Seed Song", "Seed Artist", "USSEE1200001");
        var found = AutoplaySeedSong("servicesong", "Service Song", "Service Artist", "USSER1200001");
        var down = fails;
        var asked = 0;
        var gateway = AutoplaySeedGateway([seed, found]);
        gateway.Setup(value => value.GetArtistTracksAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>())).ReturnsAsync([]);
        gateway.Setup(value => value.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(),
            It.IsAny<int>(), It.IsAny<string?>())).ReturnsAsync(new allstarr.Models.Search.SearchResult());
        gateway.Setup(value => value.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seedsong", 200)).ReturnsAsync([]);
        gateway.Setup(value => value.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seedsong", 50)).Returns(() =>
        {
            Interlocked.Increment(ref asked);
            return down ? Task.FromException<List<Song>>(new HttpRequestException("down")) : Task.FromResult<List<Song>>([found]);
        });
        using var factory = AutoplaySeedLibraryFactory(new() { ["seed"] = ["seed", "mixA"] }, services =>
        {
            services.AddSingleton(gateway.Object);
            services.AddSingleton<TimeProvider>(new RecommendationClock(clock));
        });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        foreach (var song in new[] { seed, found })
        {
            await SeedClientDetailsAsync(factory, "listener", song.ExternalId!, personal: false);
            await StoreAutoplaySongAsync(factory, song);
        }
        await SeedAutoplayLibraryAsync(factory, ("seed", "USSEE1200001", null, """{"Deezer":"seedsong"}"""), ("mixA", null, null, "{}"));
        // A request's own deadline is set by the wall clock, so the test clock stays behind it, and the library rows are
        // older still: a song indexed after "now" is not offered yet.
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync())
            await db.LibraryTracks.ExecuteUpdateAsync(rows => rows.SetProperty(row => row.IndexedAt, clock.GetUtcNow().AddHours(-1)));
        var url = $"/allstarr/v1/tracks/{(library ? "seed" : seed.Id)}/autoplay?limit=5";

        var first = AutoplayTitles(JsonNode.Parse(await client.GetStringAsync(url))!);
        Assert.Equal(!fails, first.Contains("Service Song"));
        down = false;
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Contains("Service Song", AutoplayTitles(JsonNode.Parse(await client.GetStringAsync(url))!));
        Assert.Equal(fails ? 2 : 1, asked);
    }

    // The library's own mix taking longer than a page waits emptied the page, though the service's songs were ready, and
    // the library's songs never came. The page now has the service's songs and the next page the library's.
    [Fact]
    public async Task ClientApiV2_AutoplaySlowInstantMixLeavesTheServiceSongsAndArrivesOnALaterPage()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var seed = AutoplaySeedSong("seedsong", "Seed Song", "Seed Artist", "USSEE1200001");
        var found = AutoplaySeedSong("servicesong", "Service Song", "Service Artist", "USSER1200001");
        var gateway = AutoplaySeedGateway([seed, found]);
        gateway.Setup(value => value.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seedsong", It.IsAny<int>())).ReturnsAsync([found]);
        var asked = 0;
        using var mix = new ManualResetEventSlim();
        using var factory = AutoplaySeedLibraryFactory(new() { ["seed"] = ["seed", "mixA", "b", "c"] }, services =>
        {
            services.AddSingleton(gateway.Object);
            services.AddSingleton<TimeProvider>(new RecommendationClock(clock));
        }, () => { Interlocked.Increment(ref asked); mix.Wait(TimeSpan.FromSeconds(20)); });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        await SeedClientDetailsAsync(factory, "listener", "servicesong", personal: false);
        await StoreAutoplaySongAsync(factory, found);
        await SeedAutoplayLibraryAsync(factory, ("seed", "USSEE1200001", null, """{"Deezer":"seedsong"}"""), ("mixA", null, null, "{}"));
        clock.Advance(DateTimeOffset.UtcNow - clock.GetUtcNow() + TimeSpan.FromSeconds(1));
        var user = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener")))!.UserId;
        var routes = factory.Services.GetRequiredService<AutoplaySeedRoutes>();
        const string url = "/allstarr/v1/tracks/seed/autoplay?limit=5";
        try
        {
            var request = client.GetStringAsync(url);
            await WaitUntilAsync(() => Volatile.Read(ref asked) == 1 &&
                routes.TryRemembered($"service-mix:{user:N}:0:seed", out V2AutoplayReader.Candidate[] _));
            clock.Advance(TimeSpan.FromSeconds(1.6));
            var first = JsonNode.Parse(await request.WaitAsync(TimeSpan.FromSeconds(10)))!;
            Assert.Equal(["Service Song"], AutoplayTitles(first));
            mix.Set();
            await WaitUntilAsync(() => routes.TryRemembered($"library-mix:{user:N}:0:seed", out V2AutoplayReader.Candidate[] _));
            var next = JsonNode.Parse(await client.GetStringAsync(url + "&cursor=" + first["next"]!.GetValue<string>()).WaitAsync(TimeSpan.FromSeconds(10)))!;
            Assert.Equal(["Mix Song", "B song", "C song"], AutoplayTitles(next));
            Assert.Equal(1, asked);
        }
        finally { mix.Set(); }
    }

    // A seed that took all of the sources' time to read left them unasked, and the page moved past them, even past a radio
    // already worked out.
    [Fact]
    public async Task ClientApiV2_AutoplaySlowSeedStillReadsTheRadioItHas()
    {
        var setup = await AutoplayDeadlineSetupAsync(radioSlow: false, neighboursSlow: false, probeSlow: false, listed: true);
        using var factory = setup.Factory;
        using var client = setup.Client;
        Assert.Equal(["r1", "r2", "s1", "s2"], AutoplayTitles(JsonNode.Parse(await client.GetStringAsync(AutoplayDeadlinePage(4)))!));
        Assert.True(setup.RadioKnown());

        await using var scope = factory.Services.CreateAsyncScope();
        var principal = (await scope.ServiceProvider.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener")))!;
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        var execution = new ProtocolExecutionContext(ProtocolKind.Jellyfin, principal.BackendInstanceId, "listener", principal, "slow-seed",
            setup.Clock.GetUtcNow().AddSeconds(30), CancellationToken.None);
        var (read, sources) = await scope.ServiceProvider.GetRequiredService<V2TrackReader>().ReadWithSourcesAsync(http, execution, [setup.Seed.Id], false);
        var track = Assert.Single(read.Tracks);
        var (page, _) = await scope.ServiceProvider.GetRequiredService<V2AutoplayReader>().ReadAsync(http, execution, track, sources[track.Id],
            new(setup.Seed.Id, 0, 0, []), 2, requestStarted: setup.Clock.GetUtcNow().AddSeconds(-2));

        Assert.Equal(["r1", "r2"], page.Tracks.Select(item => item.Title));
    }

    private static async Task<IReadOnlyList<string>> IncompleteRadioAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/Items/ext-deezer-song-42/InstantMix?Limit=50&api_key=fixture-key");
        return ReadRadioIds(await response.Content.ReadAsStringAsync(), "Jellyfin", "json", "");
    }

    private static Mock<IProtocolProviderGateway> IncompleteRadioGateway(Func<Task<List<Song>>> similar)
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(service => service.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "42")).ReturnsAsync(RadioSong("42", "Seed"));
        gateway.Setup(service => service.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "42", 50)).Returns(similar);
        gateway.Setup(service => service.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<Song>())).ReturnsAsync(true);
        return gateway;
    }

    // The test clock with timers that fire a millisecond before they are due, on a thread of their own, as real ones can.
    private sealed class EarlyTimers(ManualTimeProvider clock) : TimeProvider
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<TimeSpan> created = new();

        public bool Created(TimeSpan due) => created.Contains(due);

        public override long TimestampFrequency => clock.TimestampFrequency;
        public override long GetTimestamp() => clock.GetTimestamp();
        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (period != Timeout.InfiniteTimeSpan) return TimeProvider.System.CreateTimer(callback, state, dueTime, period);
            created.Enqueue(dueTime);
            var early = dueTime > TimeSpan.FromMilliseconds(1) ? dueTime - TimeSpan.FromMilliseconds(1) : dueTime;
            return clock.CreateTimer(value => ThreadPool.QueueUserWorkItem(_ => callback(value)), state, early, period);
        }
    }
}
