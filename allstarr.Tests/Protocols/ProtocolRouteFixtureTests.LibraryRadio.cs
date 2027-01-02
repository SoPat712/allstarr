using System.Collections.Immutable;
using System.Text.Json.Nodes;
using allstarr.Core.Identity;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Providers.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    private static readonly string[] LibraryMix = ["seed", "mixA", "b", "c", "d", "e"];

    [Fact]
    public async Task LibrarySongRadio_KeepsJellyfinsFirstSongAndMixesInNewMusicOnce()
    {
        var gateway = LibraryRadioGateway(
            AutoplaySeedSong("ownedsong", "Owned Song", "Other Artist", "USOWN1200001"),
            AutoplaySeedSong("mixcopy", "Mix Song", "Mix artist", "USMIX1200001"),
            AutoplaySeedSong("fresh", "Fresh Song", "Fresh Artist", "USFRE1200001"));
        using var factory = AutoplaySeedLibraryFactory(new() { ["seed"] = LibraryMix }, services => services.AddSingleton(gateway.Object));
        using var client = await LibraryRadioClientAsync(factory);
        await SeedAutoplayLibraryAsync(factory, ("owned1", "USOWN1200001", null, "{}"));

        var body = JsonNode.Parse(await client.GetStringAsync("/Items/seed/InstantMix?limit=6"))!;

        Assert.Equal(["seed", "owned1", "mixA", "ext-deezer-song-fresh", "b", "c"], ReadRadioIds(body.ToJsonString(), "Jellyfin", "json", ""));
        Assert.Equal("""{"Id":"seed","Type":"Audio","Name":"Seed Song","Artists":["Seed artist"],"ArtistItems":[{"Id":"artist-seed","Name":"Seed artist"}],"OfficialRating":"Clean"}""",
            body["Items"]![0]!.ToJsonString());
    }

    [Fact]
    public async Task LibrarySongRadio_StartsFromWhatTheLibraryKnowsWhenItsServiceCannotReadTheSong()
    {
        var gateway = LibraryRadioGateway(AutoplaySeedSong("fresh", "Fresh Song", "Fresh Artist", "USFRE1200001"));
        gateway.Setup(value => value.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seedsong"))
            .ThrowsAsync(new HttpRequestException("The service needs a sign-in."));
        using var factory = AutoplaySeedLibraryFactory(new() { ["seed"] = LibraryMix }, services => services.AddSingleton(gateway.Object));
        using var client = await LibraryRadioClientAsync(factory);

        Assert.Equal(["seed", "ext-deezer-song-fresh", "mixA", "b", "c", "d"],
            ReadRadioIds(await client.GetStringAsync("/Items/seed/InstantMix?limit=6"), "Jellyfin", "json", ""));
    }

    [Fact]
    public async Task LibrarySongRadio_SlowServiceLeavesJellyfinsMixAndIsAskedAgainNextTime()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var gateway = LibraryRadioGateway();
        var similar = new TaskCompletionSource<List<Song>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Setup(value => value.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seedsong", It.IsAny<int>()))
            .Returns(() => { started.TrySetResult(); return similar.Task; });
        using var factory = AutoplaySeedLibraryFactory(new() { ["seed"] = LibraryMix }, services =>
        {
            services.AddSingleton(gateway.Object);
            services.AddSingleton<TimeProvider>(new RecommendationClock(clock));
        });
        using var client = await LibraryRadioClientAsync(factory);

        var request = client.GetStringAsync("/Items/seed/InstantMix?limit=6");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(2.5));
        Assert.Equal(LibraryMix, ReadRadioIds(await request.WaitAsync(TimeSpan.FromSeconds(10)), "Jellyfin", "json", ""));

        similar.SetResult([AutoplaySeedSong("fresh", "Fresh Song", "Fresh Artist", "USFRE1200001")]);
        var next = await client.GetStringAsync("/Items/seed/InstantMix?limit=6").WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["seed", "ext-deezer-song-fresh", "mixA", "b", "c", "d"], ReadRadioIds(next, "Jellyfin", "json", ""));
    }

    [Fact]
    public async Task LibraryMix_WaitsForABusyJellyfinInsteadOfComingOutEmpty()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var asked = new ManualResetEventSlim();
        using var answers = new ManualResetEventSlim();
        using var factory = AutoplaySeedLibraryFactory(new() { ["seed"] = LibraryMix }, services =>
        {
            services.AddSingleton(LibraryRadioGateway().Object);
            services.AddSingleton<TimeProvider>(new RecommendationClock(clock));
        }, onMix: () =>
        {
            asked.Set();
            answers.Wait(TimeSpan.FromSeconds(10));
        });
        using var client = await LibraryRadioClientAsync(factory);

        var request = Task.Run(() => client.GetStringAsync("/Items/seed/InstantMix?limit=6"));
        Assert.True(asked.Wait(TimeSpan.FromSeconds(10)));
        clock.Advance(TimeSpan.FromSeconds(8));
        answers.Set();

        Assert.Equal(LibraryMix, ReadRadioIds(await request.WaitAsync(TimeSpan.FromSeconds(10)), "Jellyfin", "json", ""));
    }

    [Fact]
    public async Task LibrarySongRadio_WithoutAServiceIsJellyfinsOwnMix()
    {
        var gateway = LibraryRadioGateway(AutoplaySeedSong("fresh", "Fresh Song", "Fresh Artist", "USFRE1200001"));
        gateway.Setup(value => value.GetProviderOrder(ProviderCapabilityKind.Metadata)).Returns([]);
        using var factory = AutoplaySeedLibraryFactory(new() { ["seed"] = LibraryMix }, services => services.AddSingleton(gateway.Object));
        using var client = await LibraryRadioClientAsync(factory);

        Assert.Equal(LibraryMix, ReadRadioIds(await client.GetStringAsync("/Items/seed/InstantMix?limit=6"), "Jellyfin", "json", ""));
    }

    // Feishin's radio asks for similar songs, and for the instant mix only when there are none.
    [Theory]
    [InlineData("Items")]
    [InlineData("Songs")]
    public async Task LibrarySongRadio_MixesNewMusicIntoJellyfinsSimilarSongs(string route)
    {
        var gateway = LibraryRadioGateway(AutoplaySeedSong("fresh", "Fresh Song", "Fresh Artist", "USFRE1200001"));
        using var factory = AutoplaySeedLibraryFactory([], services => services.AddSingleton(gateway.Object), similar: ["mixA", "b", "c", "d"]);
        using var client = await LibraryRadioClientAsync(factory);

        Assert.Equal(["mixA", "ext-deezer-song-fresh", "b", "c"],
            ReadRadioIds(await client.GetStringAsync($"/{route}/seed/Similar?limit=4"), "Jellyfin", "json", ""));
    }

    [Fact]
    public async Task LibrarySongRadio_LeavesSimilarSongsEmptyWhenJellyfinHasNone()
    {
        var gateway = LibraryRadioGateway(AutoplaySeedSong("fresh", "Fresh Song", "Fresh Artist", "USFRE1200001"));
        using var factory = AutoplaySeedLibraryFactory([], services => services.AddSingleton(gateway.Object));
        using var client = await LibraryRadioClientAsync(factory);

        Assert.Empty(ReadRadioIds(await client.GetStringAsync("/Items/seed/Similar?limit=4"), "Jellyfin", "json", ""));
    }

    [Theory]
    [InlineData("getSimilarSongs", "similarSongs", "json")]
    [InlineData("getSimilarSongs2", "similarSongs2", "xml")]
    public async Task LibrarySongRadio_MixesNewMusicIntoTheSubsonicServersSongs(string method, string element, string format)
    {
        var native = format == "json"
            ? $$$$"""{"subsonic-response":{"status":"ok","version":"1.16.1","{{{{element}}}}":{"song":[{"id":"one","title":"One","artist":"A","future":"kept"},{"id":"two","title":"Two","artist":"B"},{"id":"three","title":"Three","artist":"C"},{"id":"four","title":"Four","artist":"D"}]}}}"""
            : $"""<subsonic-response xmlns="http://subsonic.org/restapi" status="ok" version="1.16.1"><{element}><song id="one" title="One" artist="A" future="kept"/><song id="two" title="Two" artist="B"/><song id="three" title="Three" artist="C"/><song id="four" title="Four" artist="D"/></{element}></subsonic-response>""";
        using var factory = SubsonicLibraryRadioFactory(() => format == "xml" ? Xml(native) : Json(200, native));
        using var client = await LibraryRadioClientAsync(factory, "Subsonic");

        var body = await client.GetStringAsync($"/rest/{method}.view?u=fixture&p=fixture-password&v=1.16.1&c=fixture&f={format}&id=seed&count=4");

        Assert.Equal(["one", "ext-deezer-song-fresh", "two", "ext-deezer-song-newer"], ReadRadioIds(body, "Subsonic", format, element));
        Assert.Contains(format == "json" ? "\"future\":\"kept\"" : "future=\"kept\"", body);
    }

    [Fact]
    public async Task LibrarySongRadio_PassesOnTheSubsonicServersError()
    {
        const string failed = """{"subsonic-response":{"status":"failed","version":"1.16.1","error":{"code":70,"message":"Song not found"}}}""";
        using var factory = SubsonicLibraryRadioFactory(() => Json(200, failed));
        using var client = await LibraryRadioClientAsync(factory, "Subsonic");

        Assert.Equal(failed, await client.GetStringAsync("/rest/getSimilarSongs.view?u=fixture&p=fixture-password&v=1.16.1&c=fixture&f=json&id=seed"));
    }

    private static Mock<IProtocolProviderGateway> LibraryRadioGateway(params Song[] similar)
    {
        var gateway = AutoplaySeedGateway([AutoplaySeedSong("seedsong", "Seed Song", "Seed Artist", "USSEE1200001"), .. similar]);
        gateway.Setup(value => value.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seedsong", It.IsAny<int>()))
            .ReturnsAsync([.. similar]);
        return gateway;
    }

    private static ProtocolFactory SubsonicLibraryRadioFactory(Func<HttpResponseMessage> similarSongs)
    {
        var policies = new Mock<IEffectiveProviderPolicyResolver>();
        policies.Setup(service => service.ResolveForUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid user, CancellationToken _) => new EffectiveProviderPolicySnapshot(
                ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty, ImmutableHashSet<string>.Empty, AudioQualityPolicy.DefaultStep, 0.07)
            { UserId = user });
        return new ProtocolFactory("Subsonic", request => RadioAuthenticationResponse(request) ?? similarSongs(), services =>
        {
            services.RemoveAll<IEffectiveProviderPolicyResolver>();
            services.AddSingleton(policies.Object);
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(LibraryRadioGateway(
                AutoplaySeedSong("fresh", "Fresh Song", "Fresh Artist", "USFRE1200001"),
                AutoplaySeedSong("newer", "Newer Song", "Newer Artist", "USNEW1200001")).Object);
        });
    }

    // A signed-in listener whose library has the song "seed", tagged with its id at the service.
    private static async Task<HttpClient> LibraryRadioClientAsync(ProtocolFactory factory, string backend = "Jellyfin")
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        factory.Services.GetRequiredService<DurableStorageState>().Set(DurableStorageReadiness.Ready);
        var listener = backend == "Jellyfin" ? "listener" : "fixture";
        var owner = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new(backend, listener)))!.UserId;
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync();
        db.LibraryTracks.Add(new()
        {
            Id = Guid.NewGuid(),
            OwnerUserId = owner,
            Protocol = backend.ToLowerInvariant(),
            BackendInstanceId = "primary",
            BackendLibraryId = "library-open",
            BackendItemId = "seed",
            Title = "Seed Song",
            Artist = "Seed artist",
            ProviderIdsJson = """{"Deezer":"seedsong"}""",
            IndexedAt = DateTimeOffset.UtcNow,
            Revision = 1
        });
        await db.SaveChangesAsync();
        return client;
    }
}
