using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Core.Artwork;
using allstarr.Core.Caching;
using allstarr.Core.Operations;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Core.Protocols.Jellyfin;
using allstarr.Core.Storage;
using allstarr.Models.Settings;
using allstarr.Services.Jellyfin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace allstarr.Tests;

public sealed partial class VirtualPlaylistProtocolAdapterTests
{
    [Fact]
    public async Task ASecondVisitOnlyReadsTheLibrarySongsThatChanged()
    {
        using var library = new KeptSongLibrary("one", "two", "gone");
        using var cache = new MemoryApplicationCache(new SystemPlatformClock());
        var adapter = KeptSongAdapter(library, cache, LibraryTrack(0, "one"), LibraryTrack(1, "two"), LibraryTrack(2, "gone"));

        var first = await KeptSongRowsAsync(adapter);
        Assert.All(first, row => Assert.Equal("first", row["MediaSources"]![0]!["Name"]!.GetValue<string>()));

        library.Songs["one"] = ("etag-one", "second", Heart: true, Cover: null);
        library.Songs["two"] = ("etag-new", "second", Heart: false, Cover: "cover");
        library.Songs.Remove("gone");
        library.Asked.Clear();
        var second = await KeptSongRowsAsync(adapter);

        // The unchanged song keeps its description, with the heart and the cover as they are now.
        Assert.Equal("first", second[0]["MediaSources"]![0]!["Name"]!.GetValue<string>());
        Assert.True(second[0]["UserData"]!["IsFavorite"]!.GetValue<bool>());
        Assert.False(second[0].ContainsKey("AlbumPrimaryImageTag"));
        Assert.Equal("second", second[1]["MediaSources"]![0]!["Name"]!.GetValue<string>());
        // A song Jellyfin no longer returns isn't shown from what was kept.
        Assert.StartsWith(PlaylistVirtualizationService.UnresolvedItemPrefix, second[2]["Id"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal([("gone,one,two", false), ("two", true)], library.Asked.Select(item => (string.Join(',', item.Ids.Split(',').Order()), item.Full)));
    }

    [Fact]
    public async Task ASecondVisitShowsStreamingSongsAtOnceAndLooksAgainBehindIt()
    {
        var clock = new Mock<IPlatformClock>();
        var now = DateTimeOffset.UtcNow;
        clock.Setup(item => item.UtcNow).Returns(() => now);
        using var cache = new MemoryApplicationCache(clock.Object);
        var album = "Full album";
        var answers = Task.CompletedTask;
        var asked = 0;
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>()))
            .Returns(async (ProtocolExecutionContext _, string provider, string id) =>
            {
                Interlocked.Increment(ref asked);
                await answers;
                if (id == "1") return null;
                var song = ServiceSong(provider, id);
                song.Album = album;
                return song;
            });
        var adapter = new JellyfinVirtualPlaylistProtocolAdapter(new StubVirtualizationService(Model() with { Tracks = [ServiceTrack(0, "deezer"), ServiceTrack(1, "deezer")] }),
            new StubMutationResolver(null), responseBuilder: new JellyfinResponseBuilder(), providerGateway: gateway.Object, readCache: cache, readClock: clock.Object)
        { SongDetailsWait = TimeSpan.FromMinutes(1) };
        async Task<string[]> AlbumsAsync() => [.. (await KeptSongRowsAsync(adapter)).Select(row => row["Album"]!.GetValue<string>())];

        Assert.Equal(["Full album [A]", "Listed album [A]"], await AlbumsAsync());
        Assert.Equal(["Full album [A]", "Listed album [A]"], await AlbumsAsync());
        Assert.Equal(2, asked);

        // Later the service hangs. The page doesn't wait for it, not even for the song it had nothing to say about.
        now = now.AddHours(1);
        album = "Renamed album";
        var hanging = new TaskCompletionSource();
        answers = hanging.Task;
        Assert.Equal(["Full album [A]", "Listed album [A]"], await AlbumsAsync());
        await WaitUntilAsync(() => asked == 4);
        hanging.SetResult();
        for (var tries = 0; (await AlbumsAsync())[0] != "Renamed album [A]" && tries < 100; tries++) await Task.Delay(50);
        Assert.Equal(["Renamed album [A]", "Listed album [A]"], await AlbumsAsync());
    }

    // Apps open it by its Jellyfin id; Allstarr's own pages use the other one.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APlaylistKeptInJellyfinIsReadAgainOnlyWhenItChangedThere(bool byItsJellyfinId)
    {
        var id = byItsJellyfinId ? "0123456789abcdef0123456789abcdef" : ProtocolId;
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new TestDbContextFactory(database.Options);
        var user = FeedReadsTests.User("principal");
        user.BackendInstanceId = "backend";
        await using (var seed = factory.CreateDbContext())
        {
            seed.Users.Add(user);
            await seed.SaveChangesAsync();
        }
        var context = FeedReadsTests.Context(user);
        string? revision = "first";
        var reads = 0;
        var service = new Mock<IPlaylistVirtualizationService>();
        service.Setup(item => item.TargetRevisionAsync(context, id, It.IsAny<CancellationToken>())).ReturnsAsync(() => revision);
        service.Setup(item => item.ReadAsync(context, id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Model() with { TargetPlaylistId = "target", Name = "Read " + ++reads });
        using var cache = new MemoryApplicationCache(new SystemPlatformClock());
        var adapter = new JellyfinVirtualPlaylistProtocolAdapter(service.Object, new StubMutationResolver(null), readContexts: factory, readCache: cache);
        async Task<string?> NameAsync() => (await adapter.ReadPlaylistViewAsync(context, id, default))?.Name;

        Assert.Equal("Read 1", await NameAsync());
        Assert.Equal("Read 1", await NameAsync());
        revision = "second";
        Assert.Equal("Read 2", await NameAsync());
        Assert.Equal("Read 2", await NameAsync());
        // Without a revision nothing says the listener may still open it, so it is read every time.
        revision = null;
        Assert.Equal("Read 3", await NameAsync());
        Assert.Equal("Read 4", await NameAsync());
    }

    [Fact]
    public async Task KeptSongsOfALongPlaylistFitTheCacheAndLeaveWithTheirPlaylist()
    {
        using var cache = new MemoryApplicationCache(new SystemPlatformClock());
        var store = new PlaylistSongStore<JsonObject>(cache, "library:fixture");
        var ids = Enumerable.Range(0, 5000).Select(index => Guid.NewGuid().ToString("N")).ToArray();
        var songs = ids.ToDictionary(id => id, id => new JsonObject { ["Id"] = id, ["Path"] = "/music/" + new string('x', 5000) });

        await store.SaveAsync(songs, ids.ToHashSet());
        Assert.Equal(5000, (await store.LoadAsync(ids)).Count);

        await store.SaveAsync(songs.Take(1), new HashSet<string> { ids[0] });
        Assert.InRange((await store.LoadAsync(ids)).Count, 4000, 4900);
    }

    private static VirtualPlaylistTrack LibraryTrack(int index, string id) =>
        new(index, id, "Song " + id, "Artist", "Album", null, 180_000, null, TrackMatchState.Accepted);

    private static JellyfinVirtualPlaylistProtocolAdapter KeptSongAdapter(KeptSongLibrary library, IApplicationCache cache, params VirtualPlaylistTrack[] tracks)
    {
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(item => item.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(library, disposeHandler: false));
        var proxy = new JellyfinProxyService(clients.Object, Options.Create(new JellyfinSettings { Url = "http://backend.test" }),
            new HttpContextAccessor(), NullLogger<JellyfinProxyService>.Instance, cache,
            new MediaAssetResolver(cache, NullLogger<MediaAssetResolver>.Instance), new ConfigurationBuilder().Build());
        return new(new StubVirtualizationService(Model() with { ProjectionMode = PlaylistProjectionMode.Resolved, Tracks = tracks }), new StubMutationResolver(null),
            proxyService: proxy, responseBuilder: new JellyfinResponseBuilder(), readCache: cache);
    }

    private static async Task<JsonObject[]> KeptSongRowsAsync(JellyfinVirtualPlaylistProtocolAdapter adapter)
    {
        var result = Assert.IsType<JsonResult>(await adapter.ReadItemsAsync(Context(ProtocolKind.Jellyfin), ProtocolId, null, FullQuery(), CancellationToken.None));
        return [.. JsonSerializer.SerializeToNode(result.Value)!["Items"]!.AsArray().Select(row => row!.AsObject())];
    }

    // Answers like Jellyfin: the media sources only when they are asked for, the rest always.
    private sealed class KeptSongLibrary(params string[] ids) : HttpMessageHandler
    {
        public Dictionary<string, (string Etag, string Source, bool Heart, string? Cover)> Songs { get; } =
            ids.ToDictionary(id => id, id => ("etag-" + id, "first", false, (string?)"cover"));
        public List<(string Ids, bool Full)> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = QueryHelpers.ParseQuery(request.RequestUri!.Query);
            var full = query["Fields"].ToString().Contains("MediaSources", StringComparison.Ordinal);
            if (query.ContainsKey("Ids")) lock (Asked) Asked.Add((query["Ids"].ToString(), full));
            var items = query.GetValueOrDefault("Ids").ToString().Split(',').Where(Songs.ContainsKey).Select(id =>
            {
                var (etag, source, heart, cover) = Songs[id];
                var item = new JsonObject
                {
                    ["Id"] = id,
                    ["Type"] = "Audio",
                    ["Name"] = "Song " + id,
                    ["ServerId"] = "fixture",
                    ["Etag"] = etag,
                    ["UserData"] = new JsonObject { ["IsFavorite"] = heart }
                };
                if (cover != null) item["AlbumPrimaryImageTag"] = cover;
                if (full) item["MediaSources"] = new JsonArray(new JsonObject { ["Name"] = source });
                return (JsonNode)item;
            }).ToArray();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(new JsonObject { ["Items"] = new JsonArray(items) }.ToJsonString()) });
        }
    }
}
