using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    // Whether the listener is an administrator is asked at each answer, so a test can change it between two.
    private static Task<TwinClient> AlbumLinksClientAsync(Mock<IProtocolProviderGateway> gateway, IReadOnlyList<Song> songs, Func<bool>? administrator = null,
        string libraryAlbums = TwinLibraryAlbum, Action<IServiceCollection>? configure = null, string librarySongs = $"{FirstSong},{BonusSong}")
    {
        // Work without a listener's request reads the media server with the saved credentials.
        var permissions = new Mock<IBackendLibraryPermissionSource>();
        permissions.Setup(item => item.CreateRequestAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new HttpRequestMessage { Headers = { { "Authorization", "Bearer listener-token" } } });
        var access = new Mock<IBackendLibraryAccessResolver>();
        access.Setup(item => item.ResolveUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid owner, CancellationToken _) => new BackendLibraryAccessContext(
                new(ProtocolKind.Jellyfin, "primary", "listener", new(owner, "jellyfin", "primary", "listener", "Listener", administrator?.Invoke() == true),
                    "fixture", DateTimeOffset.UtcNow.AddMinutes(1), default), new(true, ["music"])));
        access.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(new BackendLibraryAccess(true, ["music"]));
        return TwinClientAsync(gateway, songs, configure: services =>
        {
            UseMemoryCache(services);
            services.RemoveAll<IBackendLibraryAccessResolver>();
            services.AddSingleton(access.Object);
            services.RemoveAll<IBackendLibraryPermissionSource>();
            services.AddSingleton(permissions.Object);
            configure?.Invoke(services);
        }, libraryAlbums: libraryAlbums, librarySongs: librarySongs);
    }

    private static async Task<JsonObject> AnswerAlbumAsync(TwinClient twins, string service, bool? same, string library = "album1")
    {
        var path = $"/allstarr/v1/albums/{library}/links/{service}";
        using var response = same is { } value ? await twins.Client.PutAsJsonAsync(path, new { same = value }) : await twins.Client.DeleteAsync(path);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        return JsonNode.Parse(text)!.AsObject();
    }

    private static string[] LinkIds(JsonObject body, string list) => [.. body[list]!.AsArray().Select(item => item!["aliases"]![0]!.GetValue<string>())];

    [Fact]
    public async Task ClientApiV2_AlbumLinksSameProvesAReleaseItsSongsDoNot()
    {
        var songs = TwinSongs("deezer", sameSongs: false);
        songs[0].Title = "Stored song";
        var gateway = TwinGateway([TwinAlbum("deezer", "7", songs)], "deezer");
        using var twins = await AlbumLinksClientAsync(gateway, songs);
        Assert.Equal(["ext-deezer-album-7"], CouldBeIds(await ReadAlbumAsync(twins, "album1")));

        var before = await ReadAlbumAsync(twins, "album1/links");
        Assert.Empty(before["links"]!.AsArray());
        Assert.Empty(before["notSame"]!.AsArray());
        var candidate = Assert.Single(before["candidates"]!.AsArray())!.AsObject();
        Assert.Equal(V2Ids.Album("ext-deezer-album-7"), candidate["id"]!.GetValue<string>());
        Assert.Equal("Stored album", candidate["title"]!.GetValue<string>());
        Assert.Equal("Stored artist", candidate["artist"]!.GetValue<string>());
        Assert.Equal(2020, candidate["year"]!.GetValue<int>());
        Assert.Equal(4, candidate["songCount"]!.GetValue<int>());
        Assert.NotNull(candidate["artwork"]);
        Assert.Equal("deezer", candidate["provider"]!["id"]!.GetValue<string>());
        Assert.Equal("Same title and artist. Has 1 of the 2 songs here.", candidate["reason"]!.GetValue<string>());
        Assert.Equal("""[{"title":"Bonus song","durationMs":150000}]""", candidate["onlyHere"]!.ToJsonString());
        Assert.Equal(3, candidate["onlyThere"]!.AsArray().Count);

        // Native and older ids both name the two albums.
        var answered = await AnswerAlbumAsync(twins, V2Ids.Album("ext-deezer-album-7"), true, V2Ids.Album("album1"));
        var link = Assert.Single(answered["links"]!.AsArray())!.AsObject();
        Assert.Equal(("fix", "you"), (link["by"]!.GetValue<string>(), link["scope"]!.GetValue<string>()));
        Assert.Empty(answered["candidates"]!.AsArray());

        // The album page follows at once, also when the search no longer finds the release.
        SetSearch(gateway);
        var body = await ReadAlbumAsync(twins, "album1");
        Assert.Equal(["album1", "ext-deezer-album-7"], VersionIds(body));
        Assert.Equal("fix", body["serviceAlbum"]!["by"]!.GetValue<string>());
        Assert.False(body.ContainsKey("couldBe"), body.ToJsonString());
        // Every song that is none of the library's: all but "Stored song".
        Assert.Equal([(1, 2), (2, 1), (2, 2)], body["missingSongs"]!.AsArray().Select(song => (song!["disc"]!.GetValue<int>(), song["track"]!.GetValue<int>())).ToArray());

        // From the service's side the library album is the one it is.
        var service = await ReadAlbumAsync(twins, "ext-deezer-album-7");
        Assert.Equal(("album1", "fix"), (service["libraryAlbum"]!["libraryId"]!.GetValue<string>(), service["libraryAlbum"]!["by"]!.GetValue<string>()));
        Assert.False(service.ContainsKey("couldBe"), service.ToJsonString());
        Assert.Equal(["album1", "ext-deezer-album-7"], VersionIds(service));

        // Taken back, the songs decide again.
        Assert.Empty((await AnswerAlbumAsync(twins, "ext-deezer-album-7", null))["links"]!.AsArray());
        Assert.Equal(["album1"], VersionIds(await ReadAlbumAsync(twins, "album1")));
        Assert.False((await ReadAlbumAsync(twins, "ext-deezer-album-7")).ContainsKey("libraryAlbum"));
    }

    [Fact]
    public async Task ClientApiV2_AlbumLinksNotTheSameRemovesAProvenReleaseAndItsMissingSongs()
    {
        var songs = TwinSongs("deezer");
        var gateway = TwinGateway([TwinAlbum("deezer", "7", songs), TwinAlbum("qobuz", "3", TwinSongs("qobuz"))], "deezer", "qobuz");
        using var twins = await AlbumLinksClientAsync(gateway, songs);
        Assert.Equal(["album1", "ext-deezer-album-7", "ext-qobuz-album-3"], VersionIds(await ReadAlbumAsync(twins, "album1")));

        // The answer names the Deezer extension's id of the same release.
        var answered = await AnswerAlbumAsync(twins, "ext-spotiflac-deezer-album-deezer:7", false);
        Assert.Equal(["ext-qobuz-album-3"], LinkIds(answered, "links"));
        Assert.Equal("titles", answered["links"]![0]!["by"]!.GetValue<string>());
        Assert.False(answered["links"]![0]!.AsObject().ContainsKey("scope"));
        Assert.Equal(["ext-spotiflac-deezer-album-deezer:7"], LinkIds(answered, "notSame"));
        Assert.Equal("you", answered["notSame"]![0]!["scope"]!.GetValue<string>());
        Assert.Empty(answered["candidates"]!.AsArray());

        var body = await ReadAlbumAsync(twins, "album1");
        Assert.Equal(["album1", "ext-qobuz-album-3"], VersionIds(body));
        Assert.Equal("ext-qobuz-album-3", body["serviceAlbum"]!["aliases"]![0]!.GetValue<string>());
        Assert.Equal("qobuz", body["missingSongsFrom"]!["id"]!.GetValue<string>());

        // With no other service nothing is left of it, and its own page names no library album.
        await AnswerAlbumAsync(twins, "ext-qobuz-album-3", false);
        body = await ReadAlbumAsync(twins, "album1");
        Assert.Equal(["album1"], VersionIds(body));
        Assert.All(["serviceAlbum", "couldBe", "missingSongs"], name => Assert.False(body.ContainsKey(name), body.ToJsonString()));
        var service = await ReadAlbumAsync(twins, "ext-deezer-album-7");
        Assert.All(["libraryAlbum", "couldBe", "versions"], name => Assert.False(service.ContainsKey(name), service.ToJsonString()));

        await AnswerAlbumAsync(twins, "ext-deezer-album-7", null);
        Assert.Equal(["album1", "ext-deezer-album-7"], VersionIds(await ReadAlbumAsync(twins, "album1")));
    }

    [Fact]
    public async Task ClientApiV2_AlbumLinksOneAnsweredEditionOfTwoIsTheServicesVersion()
    {
        Song[] songs = [.. TwinSongs("deezer"), .. SecondEdition()];
        var gateway = TwinGateway([TwinAlbum("deezer", "7", songs[..4]), TwinAlbum("deezer", "8", songs[4..])], "deezer");
        using var twins = await AlbumLinksClientAsync(gateway, songs);
        Assert.Equal(["album1", "ext-deezer-album-7"], VersionIds(await ReadAlbumAsync(twins, "album1")));
        Assert.Empty(LinkIds(await ReadAlbumAsync(twins, "album1/links"), "candidates"));

        Assert.Empty((await AnswerAlbumAsync(twins, "ext-deezer-album-8", true))["candidates"]!.AsArray());
        var body = await ReadAlbumAsync(twins, "album1");
        Assert.Equal(["album1", "ext-deezer-album-8"], VersionIds(body));
        Assert.Equal("fix", body["serviceAlbum"]!["by"]!.GetValue<string>());
        Assert.Empty(CouldBeIds(body));
        Assert.Equal(2, body["missingSongs"]!.AsArray().Count);

        // Both answered the same leaves the choice as it was, and both answers can still be seen and taken back.
        Assert.Equal(["ext-deezer-album-7", "ext-deezer-album-8"], LinkIds(await AnswerAlbumAsync(twins, "ext-deezer-album-7", true), "links").Order(StringComparer.Ordinal));
        Assert.Equal(["album1", "ext-deezer-album-7"], VersionIds(await ReadAlbumAsync(twins, "album1")));
    }

    [Fact]
    public async Task ClientApiV2_AlbumLinksKeepAnAnsweredReleaseItsServiceCannotGive()
    {
        var songs = TwinSongs("deezer");
        var gateway = TwinGateway([TwinAlbum("deezer", "7", songs)], "deezer");
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "7")).ThrowsAsync(new HttpRequestException("down"));
        SetSearch(gateway);
        using var twins = await AlbumLinksClientAsync(gateway, songs);
        await AnswerAlbumAsync(twins, "ext-deezer-album-7", true);
        var body = await ReadAlbumAsync(twins, "album1");
        Assert.Equal(["album1", "ext-deezer-album-7"], VersionIds(body));
        Assert.Equal("Stored album", body["serviceAlbum"]!["title"]!.GetValue<string>());
        Assert.False(body.ContainsKey("missingSongs"), body.ToJsonString());
    }

    [Fact]
    public async Task ClientApiV2_AlbumLinksAHouseholdAnswerIsTakenBackByAnAdministratorOnly()
    {
        var songs = TwinSongs("deezer");
        var administrator = true;
        using var twins = await AlbumLinksClientAsync(TwinGateway([TwinAlbum("deezer", "7", songs)], "deezer"), songs, () => administrator);
        Assert.Equal("household", (await AnswerAlbumAsync(twins, "ext-deezer-album-7", false))["notSame"]![0]!["scope"]!.GetValue<string>());

        administrator = false;
        using var refused = await twins.Client.DeleteAsync("/allstarr/v1/albums/album1/links/ext-deezer-album-7");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("household_fix", JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());
        // Their own answer wins for them, and is theirs to take back.
        Assert.Equal("you", (await AnswerAlbumAsync(twins, "ext-deezer-album-7", true))["links"]![0]!["scope"]!.GetValue<string>());
        Assert.Equal("household", (await AnswerAlbumAsync(twins, "ext-deezer-album-7", null))["notSame"]![0]!["scope"]!.GetValue<string>());

        administrator = true;
        var cleared = await AnswerAlbumAsync(twins, "ext-deezer-album-7", null);
        Assert.Empty(cleared["notSame"]!.AsArray());
        Assert.Equal(["ext-deezer-album-7"], LinkIds(cleared, "links"));
    }

    [Theory]
    [InlineData("album1", "not-a-service-album", true, HttpStatusCode.BadRequest)]
    [InlineData("album1", "ext-deezer-artist-1", true, HttpStatusCode.BadRequest)]
    [InlineData("ext-deezer-album-2", "ext-deezer-album-7", true, HttpStatusCode.NotFound)]
    [InlineData("album9", "ext-deezer-album-7", true, HttpStatusCode.NotFound)]
    [InlineData("album1", "ext-deezer-album-7", false, HttpStatusCode.Unauthorized)]
    public async Task ClientApiV2_AlbumLinksNeedALibraryAlbumAServiceAlbumAndAListener(string library, string service, bool signedIn, HttpStatusCode expected)
    {
        var songs = TwinSongs("deezer");
        using var twins = await AlbumLinksClientAsync(TwinGateway([TwinAlbum("deezer", "7", songs)], "deezer"), songs);
        if (!signedIn) twins.Client.DefaultRequestHeaders.Authorization = null;
        using var response = await twins.Client.PutAsJsonAsync($"/allstarr/v1/albums/{library}/links/{service}", new { same = true });
        Assert.Equal(expected, response.StatusCode);
    }

    [Theory]
    // Two library albums hold the service album: either answer about one of them settles which it is.
    [InlineData("album2", true, "album2", "fix")]
    [InlineData("album2", false, "album1", "titles")]
    public async Task ClientApiV2_AlbumLinksTellTwoLibraryAlbumsOfAServiceAlbumApart(string answered, bool same, string library, string by)
    {
        var songs = TwinSongs("deezer");
        using var twins = await AlbumLinksClientAsync(TwinGateway([TwinAlbum("deezer", "7", songs)], "deezer"), songs, libraryAlbums: TwinLibraryAlbum + "," + OwnSecondAlbum);
        Assert.Equal(2, (await ReadAlbumAsync(twins, "ext-deezer-album-7"))["couldBe"]!.AsArray().Count);
        await AnswerAlbumAsync(twins, "ext-deezer-album-7", same, answered);
        var body = await ReadAlbumAsync(twins, "ext-deezer-album-7");
        Assert.Equal((library, by), (body["libraryAlbum"]!["libraryId"]!.GetValue<string>(), body["libraryAlbum"]!["by"]!.GetValue<string>()));
        Assert.False(body.ContainsKey("couldBe"), body.ToJsonString());
    }
}
