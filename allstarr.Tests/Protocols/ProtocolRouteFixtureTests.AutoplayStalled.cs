using System.Text.Json.Nodes;
using allstarr.Providers.Contracts;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Identity;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    // A service song's radio that never answered in time gave an empty page pointing back at the radio, page after page.
    // The radio now goes on in the background within its own budget: a page whose sources all run late answers empty
    // and points at the radio still being worked out, and once the radio has ended with nothing the next page moves on.
    [Fact]
    public async Task ClientApiV2_AutoplayEmptyTimedOutPageMovesPastTheStalledSource()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var seed = AutoplaySong("seed", "USABC1200001");
        var ready = AutoplaySong("ready", "USABC1200002");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var similar = new TaskCompletionSource<List<Song>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(value => value.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(["deezer"]);
        gateway.Setup(value => value.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed")).ReturnsAsync(seed);
        gateway.Setup(value => value.GetStoredSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>()))
            .ReturnsAsync((ProtocolExecutionContext _, string _, string id) => new[] { seed, ready }.Single(song => song.ExternalId == id));
        // The radio's service never answers; the seed's similar songs answer only once the test says so.
        gateway.Setup(value => value.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", 50))
            .Returns(() => { started.TrySetResult(); return new TaskCompletionSource<List<Song>>().Task; });
        gateway.Setup(value => value.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", 200)).Returns(() => similar.Task);
        gateway.Setup(value => value.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(),
            It.IsAny<int>(), It.IsAny<string?>())).ReturnsAsync(new allstarr.Models.Search.SearchResult());
        gateway.Setup(value => value.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<Song>())).ReturnsAsync(true);
        gateway.Setup(value => value.GetArtistTracksAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "artist")).ReturnsAsync([]);
        using var factory = ClientDetailsFactory(request => BackendRoute(request) == "/Users/Me"
            ? Json(200, """{"Id":"listener"}""") : throw new InvalidOperationException("Unexpected library request"), services =>
            {
                services.AddSingleton(gateway.Object);
                services.AddSingleton<TimeProvider>(new RecommendationClock(clock));
            });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        await StoreAutoplayServiceSongsAsync(factory, [seed, ready]);
        var user = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener")))!.UserId;
        var routes = factory.Services.GetRequiredService<AutoplaySeedRoutes>();
        var radio = $"radio:{user:N}:{seed.Id}";

        var request = client.GetStringAsync($"/allstarr/v1/tracks/{seed.Id}/autoplay?limit=5");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(1.25));
        await WaitUntilAsync(() => routes.TryRemembered(radio + ":late", out object _));
        clock.Advance(TimeSpan.FromSeconds(0.5));
        var page = JsonNode.Parse(await request.WaitAsync(TimeSpan.FromSeconds(10)))!;

        Assert.Empty(AutoplayTitles(page));
        Assert.True(V2AutoplayReader.TryCursor(seed.Id, page["next"]!.GetValue<string>(), out var position));
        Assert.Equal(0, position.Source);

        // Asked again while the radio is still running: empty again, with the very same cursor, which stays good until
        // the radio ends.
        routes.Forget(radio + ":late");
        var asked = client.GetStringAsync($"/allstarr/v1/tracks/{seed.Id}/autoplay?limit=5&cursor=" + page["next"]!.GetValue<string>());
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(1.25), TimeSpan.FromSeconds(1.75));
        clock.Advance(TimeSpan.FromSeconds(1.25));
        await WaitUntilAsync(() => routes.TryRemembered(radio + ":late", out object _));
        clock.Advance(TimeSpan.FromSeconds(0.5));
        var again = JsonNode.Parse(await asked.WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.Empty(AutoplayTitles(again));
        Assert.Equal(page["next"]!.GetValue<string>(), again["next"]!.GetValue<string>());
        // The radio's own budget ends with nothing gathered; the next page moves on to the seed's similar songs.
        clock.Advance(TimeSpan.FromSeconds(4));
        await WaitUntilAsync(() => routes.TryRemembered(radio, out V2AutoplayReader.Candidate[] _));
        similar.SetResult([ready]);
        var next = JsonNode.Parse(await client.GetStringAsync($"/allstarr/v1/tracks/{seed.Id}/autoplay?limit=5&cursor=" + page["next"]!.GetValue<string>())
            .WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.Equal(["ready"], AutoplayTitles(next));
        Assert.Null(next["next"]);
    }

    // A service song's radio that ran out of time ended the page with only the seed, which the page leaves out, though
    // the page still had time for the seed's artist. The radio now runs beside the seed's other sources, which fill
    // the page once the radio is late.
    [Fact]
    public async Task ClientApiV2_AutoplayRadioOutOfTimeGoesOnToTheSeedsOtherSources()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var seed = AutoplaySong("seed", "USABC1200001");
        Song[] songs = [seed, AutoplaySong("one", "USABC1200002"), AutoplaySong("two", "USABC1200003"), AutoplaySong("three", "USABC1200004")];
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(value => value.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(["deezer"]);
        gateway.Setup(value => value.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed")).ReturnsAsync(seed);
        gateway.Setup(value => value.GetStoredSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>()))
            .ReturnsAsync((ProtocolExecutionContext _, string _, string id) => songs.Single(song => song.ExternalId == id));
        // The radio's service never answers.
        gateway.Setup(value => value.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", 50))
            .Returns(() => { started.TrySetResult(); return new TaskCompletionSource<List<Song>>().Task; });
        gateway.Setup(value => value.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", 200)).ReturnsAsync([]);
        gateway.Setup(value => value.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(),
            It.IsAny<int>(), It.IsAny<string?>())).ReturnsAsync(new allstarr.Models.Search.SearchResult());
        gateway.Setup(value => value.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<Song>())).ReturnsAsync(true);
        gateway.Setup(value => value.GetArtistTracksAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "artist")).ReturnsAsync(songs.ToList());
        using var factory = ClientDetailsFactory(request => BackendRoute(request) == "/Users/Me"
            ? Json(200, """{"Id":"listener"}""") : throw new InvalidOperationException("Unexpected library request"), services =>
            {
                services.AddSingleton(gateway.Object);
                services.AddSingleton<TimeProvider>(new RecommendationClock(clock));
            });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        await StoreAutoplayServiceSongsAsync(factory, songs);

        var request = client.GetStringAsync($"/allstarr/v1/tracks/{seed.Id}/autoplay?limit=5");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // The radio's first answer is due; the page answers with the seed's artist without the clock moving further.
        clock.Advance(TimeSpan.FromSeconds(1.25));
        var page = JsonNode.Parse(await request.WaitAsync(TimeSpan.FromSeconds(10)))!;

        Assert.Equal(["one", "two", "three"], AutoplayTitles(page));
        gateway.Verify(value => value.GetArtistTracksAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "artist"), Times.AtLeastOnce);
    }
}
