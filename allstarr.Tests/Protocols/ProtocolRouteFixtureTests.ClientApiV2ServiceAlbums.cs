using System.Text.Json.Nodes;
using allstarr.Core.Caching;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    // Reads the album as an app does: again while it says the services are still being searched.
    private static async Task<JsonObject> ReadSettledAlbumAsync(TwinClient twins, string id, string query = "")
    {
        for (var wait = 0; wait < 200; wait++)
        {
            var body = await ReadAlbumAsync(twins, id, query);
            if (!body.ContainsKey("versionsPending")) return body;
            Assert.False(body.ContainsKey("versions"), body.ToJsonString());
            await Task.Delay(50);
        }
        throw new TimeoutException("The search for the album's other releases never ended.");
    }

    [Fact]
    public async Task ClientApiV2_AnAlbumOnlyServicesHaveListsEachOnesReleaseAfterTheFirstRead()
    {
        var deezer = TwinSongs("deezer");
        var qobuz = TwinSongs("qobuz");
        // The last song has another code on each service, so it stays two recordings and still counts for the album.
        for (var song = 0; song < 3; song++) qobuz[song].Isrc = deezer[song].Isrc;
        var gateway = TwinGateway([TwinAlbum("qobuz", "3", qobuz), TwinAlbum("deezer", "7", deezer)], "deezer", "qobuz");
        IReadOnlyList<IReadOnlyList<Song>> joined = [];
        gateway.Setup(item => item.RememberAlbumCopies(It.IsAny<ProtocolExecutionContext>(), It.IsAny<IReadOnlyList<IReadOnlyList<Song>>>()))
            .Callback((ProtocolExecutionContext _, IReadOnlyList<IReadOnlyList<Song>> songs) => joined = songs);
        using var twins = await TwinClientAsync(gateway, deezer, configure: UseMemoryCache, libraryAlbums: "");

        // The album itself doesn't wait for the other services.
        var first = await ReadAlbumAsync(twins, "ext-deezer-album-7", "?include=tracks");
        Assert.True(first["versionsPending"]!.GetValue<bool>());
        Assert.False(first.ContainsKey("versions"), first.ToJsonString());
        Assert.Equal(4, first["tracks"]!.AsArray().Count);

        var body = await ReadSettledAlbumAsync(twins, "ext-deezer-album-7");
        Assert.Equal([("ext-deezer-album-7", "deezer", false, 4, true, true), ("ext-qobuz-album-3", "qobuz", false, 4, false, true)], Versions(body));
        Assert.Equal(V2Ids.Album("ext-qobuz-album-3"), body["versions"]![1]!["id"]!.GetValue<string>());
        Assert.Equal("songs", body["versions"]![1]!["by"]!.GetValue<string>());
        Assert.All(["libraryAlbum", "serviceAlbum", "couldBe"], name => Assert.False(body.ContainsKey(name), body.ToJsonString()));
        Assert.Equal(["Stored song", "Second song", "Bonus song"], joined.Select(copies => copies[0].Title));
        Assert.All(joined, copies => Assert.Equal(["deezer", "qobuz"], copies.Select(song => song.ExternalProvider)));

        // The other release lists the same, itself the current one, and a paused service keeps its place.
        SetSources(gateway, ["deezer", "qobuz"], "deezer");
        Assert.Equal([("ext-deezer-album-7", "deezer", false, 4, false, false), ("ext-qobuz-album-3", "qobuz", false, 4, true, true)],
            Versions(await ReadSettledAlbumAsync(twins, "ext-qobuz-album-3")));

        // A service the listener no longer plays from automatically drops out.
        SetSources(gateway, ["qobuz"]);
        Assert.False((await ReadAlbumAsync(twins, "ext-qobuz-album-3")).ContainsKey("versions"));
    }

    [Fact]
    public async Task ClientApiV2_AServiceAlbumOnlyNamedLikeAnotherIsNoVersionOfItAndIsNotSearchedForAgain()
    {
        // Qobuz has an album of that name with other songs, and a single named after the album.
        var songs = TwinSongs("deezer");
        var single = TwinAlbum("qobuz", "4", [TwinSong("qobuz", "s1", "Stored song", 200, 1, 1, 1)]);
        var gateway = TwinGateway([TwinAlbum("deezer", "7", songs), TwinAlbum("qobuz", "3", TwinSongs("qobuz", sameSongs: false)), single], "deezer", "qobuz");
        using var twins = await TwinClientAsync(gateway, songs, configure: UseMemoryCache, libraryAlbums: "");

        for (var read = 0; read < 3; read++)
            Assert.False((await ReadSettledAlbumAsync(twins, "ext-deezer-album-7")).ContainsKey("versions"));
        gateway.Verify(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(),
            It.IsAny<int>(), It.IsAny<string?>()), Times.Once());
    }

    [Fact]
    public async Task ClientApiV2_AFailedSearchForAnAlbumsReleasesEndsTheWaitAndKeepsWhatWasFound()
    {
        var songs = TwinSongs("deezer");
        var cache = new TestMemoryApplicationCache();
        var gateway = TwinGateway([TwinAlbum("deezer", "7", songs), TwinAlbum("qobuz", "3", TwinSongs("qobuz"))], "deezer", "qobuz");
        using var twins = await TwinClientAsync(gateway, songs, configure: services =>
        {
            services.RemoveAll<IApplicationCache>();
            services.AddSingleton<IApplicationCache>(cache);
        }, libraryAlbums: "");
        Assert.Equal(["ext-deezer-album-7", "ext-qobuz-album-3"], VersionIds(await ReadSettledAlbumAsync(twins, "ext-deezer-album-7")));

        // Time to look again, and the services don't answer: what was found stays, without a wait.
        var key = Assert.Single(cache.GetKeysByPattern("*:album-twins:*:versions"));
        var found = await cache.GetAsync<V2LibraryAlbums.ServiceVersions>(key);
        await cache.SetAsync(key, found! with { Again = default });
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(),
            It.IsAny<int>(), It.IsAny<string?>())).ThrowsAsync(new HttpRequestException());
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "3")).ThrowsAsync(new HttpRequestException());
        Assert.Equal(["ext-deezer-album-7", "ext-qobuz-album-3"], VersionIds(await ReadAlbumAsync(twins, "ext-deezer-album-7")));
        for (var wait = 0; wait < 100 && (await cache.GetAsync<V2LibraryAlbums.ServiceVersions>(key))!.Again == default; wait++) await Task.Delay(50);
        // Sooner than a search that every service answered.
        Assert.InRange((await cache.GetAsync<V2LibraryAlbums.ServiceVersions>(key))!.Again, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(11));
        Assert.Equal(["ext-deezer-album-7", "ext-qobuz-album-3"], VersionIds(await ReadAlbumAsync(twins, "ext-deezer-album-7")));

        // Never found before, a failed search is an answer as well.
        await cache.DeleteAsync(key);
        Assert.False((await ReadSettledAlbumAsync(twins, "ext-deezer-album-7")).ContainsKey("versions"));
    }
}
