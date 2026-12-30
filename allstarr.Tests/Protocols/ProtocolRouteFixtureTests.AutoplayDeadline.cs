using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Providers.Contracts;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    // A cold service song's first page took 3.9 s: its radio, the neighbours of the other recent songs and the radio's
    // stream checks each used their own wait, one after another. They now share one first answer, 1.25 s after the
    // request came in, and a late radio leaves the seed's similar songs and artist, asked beside it, to fill the page.
    // The test clock only moves when the test moves it, so a page that answers after the clock reached 1.25 s needed
    // no more time than that; the radio, finished in the background, starts the next page.
    [Theory]
    [InlineData("radio")]
    [InlineData("neighbours")]
    [InlineData("playable")]
    [InlineData("all")]
    public async Task ClientApiV2_AutoplayColdServiceSeedAnswersByTheFirstAnswerWhateverIsSlow(string slow)
    {
        var setup = await AutoplayDeadlineSetupAsync(radioSlow: slow is "radio" or "all", neighboursSlow: slow is "neighbours" or "all",
            probeSlow: slow is "playable" or "all", listed: slow is not ("playable" or "all"));
        using var factory = setup.Factory;
        using var client = setup.Client;
        var begun = setup.Clock.GetUtcNow();

        var request = client.GetStringAsync(AutoplayDeadlinePage(4));
        if (slow is "radio" or "all") await setup.RadioStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (slow is "neighbours" or "all") await setup.NeighboursStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (slow == "playable") await setup.ProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // With only the neighbours slow the radio answers, and the page waits for the neighbours, not for the radio.
        if (slow == "neighbours") await WaitUntilAsync(() => setup.RadioKnown());
        setup.Clock.Advance(TimeSpan.FromSeconds(1.25));
        var first = JsonNode.Parse(await request.WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.True(setup.Clock.GetUtcNow() - begun <= TimeSpan.FromSeconds(2.5));
        if (slow == "neighbours")
        {
            Assert.Equal(["r1", "r2", "s1", "s2"], AutoplayTitles(first));
            setup.Neighbours.SetResult([]);
            return;
        }
        Assert.Equal(["s1", "s2", "a1", "a2"], AutoplayTitles(first));
        Assert.True(V2AutoplayReader.TryCursor(setup.Seed.Id, first["next"]!.GetValue<string>(), out var position));
        Assert.Equal(0, position.Source);

        // The radio finishes on its own after the page; the next page reads it from its top, and the songs the first
        // page returned are not repeated.
        setup.Probe.TrySetResult(true);
        setup.Radio.TrySetResult([setup.Songs["r1"], setup.Songs["r2"]]);
        setup.Neighbours.TrySetResult([]);
        await WaitUntilAsync(() => setup.RadioKnown());
        var next = JsonNode.Parse(await client.GetStringAsync(AutoplayDeadlinePage(4) + "&cursor=" + first["next"]!.GetValue<string>())
            .WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.Equal(["r1", "r2"], AutoplayTitles(next));
        Assert.Null(next["next"]);
    }

    // When every source is slow the page still answers by the time sources are due (1.75 s), empty and pointing at the
    // radio still being worked out; once the services answer the following pages complete the list.
    [Fact]
    public async Task ClientApiV2_AutoplayColdServiceSeedWithEverySourceSlowAnswersOnTimeAndTheNextPagesCompleteTheList()
    {
        var setup = await AutoplayDeadlineSetupAsync(radioSlow: true, neighboursSlow: true, probeSlow: false, listed: true, sourcesSlow: true);
        using var factory = setup.Factory;
        using var client = setup.Client;
        var begun = setup.Clock.GetUtcNow();

        var request = client.GetStringAsync(AutoplayDeadlinePage(4));
        await setup.RadioStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await setup.NeighboursStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        setup.Clock.Advance(TimeSpan.FromSeconds(1.25));
        // The page marks the radio late before it goes on to the seed's other sources.
        await WaitUntilAsync(() => setup.RadioLate());
        setup.Clock.Advance(TimeSpan.FromSeconds(0.5));
        var first = JsonNode.Parse(await request.WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.True(setup.Clock.GetUtcNow() - begun <= TimeSpan.FromSeconds(2.5));
        Assert.Empty(AutoplayTitles(first));
        Assert.True(V2AutoplayReader.TryCursor(setup.Seed.Id, first["next"]!.GetValue<string>(), out var position));
        Assert.Equal(0, position.Source);

        setup.Radio.SetResult([setup.Songs["r1"], setup.Songs["r2"]]);
        setup.Similar.SetResult([setup.Songs["s1"], setup.Songs["s2"]]);
        setup.Artist.SetResult([setup.Seed, setup.Songs["a1"], setup.Songs["a2"]]);
        setup.Neighbours.SetResult([]);
        await WaitUntilAsync(() => setup.RadioKnown());
        var second = JsonNode.Parse(await client.GetStringAsync(AutoplayDeadlinePage(4) + "&cursor=" + first["next"]!.GetValue<string>())
            .WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.Equal(["r1", "r2", "s1", "s2"], AutoplayTitles(second));
        var third = JsonNode.Parse(await client.GetStringAsync(AutoplayDeadlinePage(4) + "&cursor=" + second["next"]!.GetValue<string>())
            .WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.Equal(["a1", "a2"], AutoplayTitles(third));
        Assert.Null(third["next"]);
    }

    // A radio song that search would list (its source streams to the listener and it isn't known not to play) joins the
    // autoplay radio without a stream being resolved for it first, so a slow stream check holds nothing up: the page
    // answers without the test clock moving at all.
    [Fact]
    public async Task ClientApiV2_AutoplayRadioTakesListedSongsWithoutResolvingAStream()
    {
        var setup = await AutoplayDeadlineSetupAsync(radioSlow: false, neighboursSlow: false, probeSlow: true, listed: true);
        using var factory = setup.Factory;
        using var client = setup.Client;

        var page = JsonNode.Parse(await client.GetStringAsync(AutoplayDeadlinePage(4)).WaitAsync(TimeSpan.FromSeconds(10)))!;

        Assert.Equal(["r1", "r2", "s1", "s2"], AutoplayTitles(page));
        setup.Gateway.Verify(value => value.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<Song>()), Times.Never());
        setup.Probe.SetResult(true);
    }

    private static string AutoplayDeadlinePage(int limit) =>
        $"/allstarr/v1/tracks/ext-deezer-song-seed/autoplay?limit={limit}&seed=ext-deezer-song-n1";

    private sealed record AutoplayDeadline(ProtocolFactory Factory, HttpClient Client, ManualTimeProvider Clock, Mock<IProtocolProviderGateway> Gateway,
        Song Seed, IReadOnlyDictionary<string, Song> Songs, TaskCompletionSource<List<Song>> Radio, TaskCompletionSource<List<Song>> Neighbours,
        TaskCompletionSource<List<Song>> Similar, TaskCompletionSource<List<Song>> Artist, TaskCompletionSource<bool> Probe,
        TaskCompletionSource RadioStarted, TaskCompletionSource NeighboursStarted, TaskCompletionSource ProbeStarted, Func<bool> RadioKnown, Func<bool> RadioLate);

    // A Deezer seed with a radio (r1, r2), similar songs (s1, s2) and artist songs (a1, a2), and the listener's other
    // recent song n1. Each slow part waits for the test to answer it.
    private static async Task<AutoplayDeadline> AutoplayDeadlineSetupAsync(bool radioSlow, bool neighboursSlow, bool probeSlow, bool listed,
        bool sourcesSlow = false)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var seed = AutoplaySong("seed", "USABC1300001");
        var songs = new[] { "r1", "r2", "s1", "s2", "a1", "a2", "n1" }
            .Select((id, index) => AutoplaySong(id, "USABC13000" + (index + 10).ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .ToDictionary(song => song.ExternalId!);
        Song[] all = [seed, .. songs.Values];
        TaskCompletionSource<T> Pending<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        var radio = Pending<List<Song>>();
        var neighbours = Pending<List<Song>>();
        var similar = Pending<List<Song>>();
        var artist = Pending<List<Song>>();
        var probe = Pending<bool>();
        var radioStarted = Signal();
        var neighboursStarted = Signal();
        var probeStarted = Signal();
        if (!radioSlow) radio.SetResult([songs["r1"], songs["r2"]]);
        if (!neighboursSlow) neighbours.SetResult([]);
        if (!probeSlow) probe.SetResult(true);
        if (!sourcesSlow)
        {
            similar.SetResult([songs["s1"], songs["s2"]]);
            artist.SetResult([seed, songs["a1"], songs["a2"]]);
        }

        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(value => value.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(["deezer"]);
        gateway.Setup(value => value.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>()))
            .ReturnsAsync((ProtocolExecutionContext _, string _, string id) => all.FirstOrDefault(song => song.ExternalId == id));
        gateway.Setup(value => value.GetStoredSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>()))
            .ReturnsAsync((ProtocolExecutionContext _, string _, string id) => all.FirstOrDefault(song => song.ExternalId == id));
        // The radio asks for 50 similar songs, the seed's similar-songs source for 200, and the neighbours for 50 of n1's.
        gateway.Setup(value => value.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", 50))
            .Returns(() => { radioStarted.TrySetResult(); return radio.Task; });
        gateway.Setup(value => value.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", 200)).Returns(() => similar.Task);
        gateway.Setup(value => value.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "n1", It.IsAny<int>()))
            .Returns(() => { neighboursStarted.TrySetResult(); return neighbours.Task; });
        gateway.Setup(value => value.GetArtistTracksAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "artist")).Returns(() => artist.Task);
        gateway.Setup(value => value.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(),
            It.IsAny<int>(), It.IsAny<string?>())).ReturnsAsync(new allstarr.Models.Search.SearchResult());
        gateway.Setup(value => value.ListPlayableSongsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<IReadOnlyList<Song>>()))
            .ReturnsAsync((ProtocolExecutionContext _, IReadOnlyList<Song> offered) => listed ? offered : Array.Empty<Song>());
        gateway.Setup(value => value.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<Song>()))
            .Returns(() => { probeStarted.TrySetResult(); return probe.Task; });
        var factory = ClientDetailsFactory(request => BackendRoute(request) == "/Users/Me"
            ? Json(200, """{"Id":"listener"}""") : throw new InvalidOperationException("Unexpected library request"), services =>
            {
                services.AddSingleton(gateway.Object);
                services.AddSingleton<TimeProvider>(new RecommendationClock(clock));
            });
        var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        await StoreAutoplayServiceSongsAsync(factory, all);
        var user = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener")))!.UserId;
        var routes = factory.Services.GetRequiredService<AutoplaySeedRoutes>();
        var key = $"radio:{user:N}:{seed.Id}";
        return new(factory, client, clock, gateway, seed, songs, radio, neighbours, similar, artist, probe, radioStarted, neighboursStarted, probeStarted,
            () => routes.TryRemembered(key, out V2AutoplayReader.Candidate[] _), () => routes.TryRemembered(key + ":late", out object _));
    }

    // Service songs a track read can show, each with its stored metadata.
    private static async Task StoreAutoplayServiceSongsAsync(ProtocolFactory factory, IEnumerable<Song> songs)
    {
        foreach (var song in songs)
        {
            await SeedClientDetailsAsync(factory, "listener", song.ExternalId!, personal: false);
            await using var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync();
            var snapshot = await db.ExternalMetadataSnapshots.AsNoTracking().SingleAsync(item => item.ResourceKind == "track" && item.ExternalIdHash == CanonicalCatalogKeys.Hash(song.ExternalId!));
            snapshot.Id = Guid.NewGuid();
            snapshot.SnapshotVersion++;
            snapshot.PayloadJson = JsonSerializer.Serialize(song);
            snapshot.PayloadSha256 = CanonicalCatalogKeys.Hash(snapshot.PayloadJson);
            db.ExternalMetadataSnapshots.Add(snapshot);
            await db.SaveChangesAsync();
        }
    }

    // Waits in real time for something the page does on its own, such as a lookup finishing in the background.
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("The autoplay page never reached the expected state.");
            await Task.Delay(10);
        }
    }
}
