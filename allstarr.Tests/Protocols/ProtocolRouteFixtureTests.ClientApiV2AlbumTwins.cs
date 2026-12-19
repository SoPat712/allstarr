using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using allstarr.Core.Capabilities;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    // The library holds "Stored song" and "Bonus song" of a four-song album; each service lists all four.
    private const string TwinLibraryAlbum = """{"Id":"album1","Name":"Stored album","Type":"MusicAlbum","AlbumArtist":"Stored artist","AlbumArtists":[{"Name":"Stored artist","Id":"artist1"}],"ChildCount":2,"ProductionYear":2020}""";

    private static Song TwinSong(string provider, string id, string title, int seconds, int disc, int track, int isrc) => new()
    {
        Id = $"ext-{provider}-song-{id}",
        Title = title,
        Artist = "Stored artist",
        ArtistId = $"ext-{provider}-artist-9",
        Album = "Stored album",
        AlbumId = provider == "deezer" ? "ext-deezer-album-7" : "ext-qobuz-album-3",
        Duration = seconds,
        DiscNumber = disc,
        Track = track,
        Isrc = $"QZTWN26{isrc:D5}",
        Container = "flac",
        ExternalProvider = provider,
        ExternalId = id
    };

    private static Song[] TwinSongs(string provider, bool sameSongs = true)
    {
        var (prefix, first) = provider == "deezer" ? ("t", 1) : ("q", 11);
        return sameSongs
            ?
            [
                TwinSong(provider, prefix + "1", "Stored song", 200, 1, 1, first),
                TwinSong(provider, prefix + "2", "Second song", 180, 1, 2, first + 1),
                TwinSong(provider, prefix + "3", "Bonus song", 150, 2, 1, first + 2),
                TwinSong(provider, prefix + "4", "Another song", 200, 2, 2, first + 3)
            ]
            :
            [
                TwinSong(provider, prefix + "1", "Other song", 200, 1, 1, first),
                TwinSong(provider, prefix + "2", "Second song", 180, 1, 2, first + 1),
                TwinSong(provider, prefix + "3", "Bonus song (Live)", 150, 2, 1, first + 2),
                TwinSong(provider, prefix + "4", "Another song", 200, 2, 2, first + 3)
            ];
    }

    private sealed class TwinClient(ProtocolFactory factory, HttpClient client, ProviderIconFiles icons) : IDisposable
    {
        public HttpClient Client { get; } = client;

        public void Dispose()
        {
            Client.Dispose();
            icons.Dispose();
            factory.Dispose();
        }
    }

    private static Album TwinAlbum(string provider, string id, Song[] songs) => new()
    {
        Id = $"ext-{provider}-album-{id}",
        Title = "Stored album",
        Artist = "Stored artist",
        ArtistId = $"ext-{provider}-artist-9",
        Year = 2020,
        SongCount = songs.Length,
        Songs = [.. songs],
        ExternalProvider = provider,
        ExternalId = id
    };

    // Service songs are seeded as the listener's deezer songs, so only deezer's are passed here.
    private static async Task<TwinClient> TwinClientAsync(
        Mock<IProtocolProviderGateway> gateway, IReadOnlyList<Song> songs, ProviderUseMode deezerMode = ProviderUseMode.Automatic)
    {
        var factory = ClientDetailsFactory(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/Users/Me") return Json(200, """{"Id":"listener"}""");
            if (request.RequestUri.AbsolutePath == "/UserViews") return Json(200, """{"Items":[]}""");
            var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
            if (query.ContainsKey("parentId") && query.GetValueOrDefault("includeItemTypes") == "Audio") return Json(200, $$"""{"Items":[{{FirstSong}},{{BonusSong}}]}""");
            if (query.GetValueOrDefault("includeItemTypes") != "MusicAlbum") return Json(200, V2LibrarySong);
            return Json(200, $$"""{"Items":[{{TwinLibraryAlbum}}]}""");
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
            if (deezerMode == ProviderUseMode.Automatic) return;
            var policies = new Mock<IEffectiveProviderPolicyResolver>();
            policies.Setup(service => service.ResolveForUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid user, CancellationToken _) => new EffectiveProviderPolicySnapshot(
                    ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty, ImmutableHashSet<string>.Empty, AudioQualityPolicy.DefaultStep, 0.07)
                { UserId = user, ProviderModes = ImmutableDictionary<string, ProviderUseMode>.Empty.Add("deezer", deezerMode) });
            services.RemoveAll<IEffectiveProviderPolicyResolver>();
            services.AddSingleton(policies.Object);
        });
        var icons = new ProviderIconFiles();
        var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        foreach (var song in songs)
            await SeedV2DetailsAsync(factory, "listener", song.ExternalId!, personal: true, song);
        return new(factory, client, icons);
    }

    private static Mock<IProtocolProviderGateway> TwinGateway(IReadOnlyList<Album> albums, params string[] order)
    {
        var gateway = V2BatchGateway();
        gateway.Setup(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(order);
        var songs = albums.SelectMany(album => album.Songs).ToDictionary(song => (song.ExternalProvider!, song.ExternalId!));
        gateway.Setup(item => item.GetStoredSongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync((ProtocolExecutionContext _, string provider, string id) => songs.GetValueOrDefault((provider, id)));
        gateway.Setup(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync((ProtocolExecutionContext _, string provider, string id) => songs.GetValueOrDefault((provider, id)));
        // A search lists albums without their songs; the album itself has them.
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<int>(), It.IsAny<string?>()))
            .ReturnsAsync(() => new SearchResult
            {
                Albums = [.. albums.Select(album => new Album
                {
                    Id = album.Id, Title = album.Title, Artist = album.Artist, ExternalProvider = album.ExternalProvider, ExternalId = album.ExternalId
                })]
            });
        foreach (var album in albums)
        {
            gateway.Setup(item => item.GetStoredAlbumAsync(It.IsAny<ProtocolExecutionContext>(), album.ExternalProvider!, album.ExternalId!)).ReturnsAsync((Album?)null);
            gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), album.ExternalProvider!, album.ExternalId!)).ReturnsAsync(album);
        }
        return gateway;
    }

    [Fact]
    public async Task ClientApiV2_ALibraryAlbumNamesItsServiceAlbumAndTheSongsItLacks()
    {
        // Both services hold the whole album; the listener's first service gives it, whichever the search listed first.
        var deezer = TwinSongs("deezer");
        var qobuz = TwinSongs("qobuz");
        var gateway = TwinGateway([TwinAlbum("qobuz", "3", qobuz), TwinAlbum("deezer", "7", deezer)], "deezer", "qobuz");
        using var twins = await TwinClientAsync(gateway, deezer);
        var client = twins.Client;

        using var response = await client.GetAsync("/allstarr/v1/albums/album1");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        var body = JsonNode.Parse(text)!.AsObject();
        // The library album itself is as the library gives it.
        Assert.Equal(V2Ids.Album("album1"), body["album"]!["id"]!.GetValue<string>());
        Assert.False(body["album"]!["isExternal"]!.GetValue<bool>());
        Assert.False(body.ContainsKey("libraryAlbum"), text);
        Assert.False(body.ContainsKey("couldBe"), text);

        var twin = body["serviceAlbum"]!.AsObject();
        Assert.Equal(V2Ids.Album("ext-deezer-album-7"), twin["id"]!.GetValue<string>());
        Assert.Equal("deezer", twin["provider"]!["id"]!.GetValue<string>());
        Assert.Equal("Stored album", twin["title"]!.GetValue<string>());
        Assert.Equal(2020, twin["year"]!.GetValue<int>());
        Assert.Equal(4, twin["songCount"]!.GetValue<int>());
        Assert.Equal("titles", twin["by"]!.GetValue<string>());
        Assert.False(twin.ContainsKey("libraryId"), text);
        Assert.Equal("ext-deezer-album-7", Assert.Single(twin["aliases"]!.AsArray())!.GetValue<string>());
        Assert.False(twin.ContainsKey("reason"), text);

        // The songs the library lacks, in album order, each with its place on the service album.
        var missing = body["missingSongs"]!.AsArray();
        // ("Second song" and "Another song"; the seeded track details give every song one stored title, so the ids say which.)
        Assert.Equal(2, missing.Count);
        Assert.Equal([(1, 2), (2, 2)], missing.Select(song => (song!["disc"]!.GetValue<int>(), song["track"]!.GetValue<int>())).ToArray());
        Assert.All(missing, song => Assert.True(song!["isExternal"]!.GetValue<bool>()));
        Assert.All(missing, song => Assert.True(V2Ids.TryDecode(song!["id"]!.GetValue<string>(), V2IdKind.Track, out _)));
        Assert.Contains("ext-deezer-song-t2", missing[0]!["aliases"]!.AsArray().Select(alias => alias!.GetValue<string>()));
        Assert.Contains("ext-deezer-song-t4", missing[1]!["aliases"]!.AsArray().Select(alias => alias!.GetValue<string>()));

        // Asking for the library's songs too says the same, and leaves those rows as the library's.
        using var withTracks = await client.GetAsync("/allstarr/v1/albums/album1?include=tracks");
        var full = JsonNode.Parse(await withTracks.Content.ReadAsStringAsync())!.AsObject();
        Assert.True(JsonNode.DeepEquals(body["serviceAlbum"], full["serviceAlbum"]), full.ToJsonString());
        Assert.True(JsonNode.DeepEquals(body["missingSongs"], full["missingSongs"]), full.ToJsonString());
        Assert.All(full["tracks"]!.AsArray(), track => Assert.False(track!["isExternal"]!.GetValue<bool>()));

        // A service album's read is unchanged: it names its library album and never a service album of its own.
        using var service = await client.GetAsync($"/allstarr/v1/albums/{V2Ids.Album("ext-deezer-album-7")}");
        var serviceText = await service.Content.ReadAsStringAsync();
        Assert.True(service.StatusCode == HttpStatusCode.OK, serviceText);
        var serviceBody = JsonNode.Parse(serviceText)!.AsObject();
        Assert.Equal("album1", serviceBody["libraryAlbum"]!["libraryId"]!.GetValue<string>());
        Assert.Equal("titles", serviceBody["libraryAlbum"]!["by"]!.GetValue<string>());
        Assert.False(serviceBody["libraryAlbum"]!.AsObject().ContainsKey("provider"), serviceText);
        Assert.False(serviceBody.ContainsKey("serviceAlbum"), serviceText);
        Assert.False(serviceBody.ContainsKey("missingSongs"), serviceText);
    }

    [Theory]
    // Only some of the library's songs are on it, or none: it could be the album, so nothing is streamed in its place.
    [InlineData(true, "Same title and artist. Has 1 of the 2 songs here.")]
    [InlineData(false, "Same title and artist. 2 songs here, 4 there.")]
    public async Task ClientApiV2_ALibraryAlbumOnlyLikeAServiceAlbumIsOfferedAsOneItCouldBe(bool sharesOne, string reason)
    {
        var songs = TwinSongs("deezer", sameSongs: false);
        if (sharesOne) songs[0].Title = "Stored song";
        var gateway = TwinGateway([TwinAlbum("deezer", "7", songs)], "deezer");
        using var twins = await TwinClientAsync(gateway, songs);
        var client = twins.Client;

        using var response = await client.GetAsync("/allstarr/v1/albums/album1");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        var body = JsonNode.Parse(text)!.AsObject();
        Assert.False(body.ContainsKey("serviceAlbum"), text);
        Assert.False(body.ContainsKey("missingSongs"), text);
        var could = Assert.Single(body["couldBe"]!.AsArray())!.AsObject();
        Assert.Equal(V2Ids.Album("ext-deezer-album-7"), could["id"]!.GetValue<string>());
        Assert.Equal("deezer", could["provider"]!["id"]!.GetValue<string>());
        Assert.Equal(4, could["songCount"]!.GetValue<int>());
        Assert.Equal(reason, could["reason"]!.GetValue<string>());
        Assert.Equal("ext-deezer-album-7", Assert.Single(could["aliases"]!.AsArray())!.GetValue<string>());
        Assert.False(could.ContainsKey("by"), text);
    }

    [Theory]
    // A service slower than the wait, one that fails, an album it can't give, or a source the listener uses only by
    // hand: the album reads as the library has it, without waiting on the service.
    [InlineData("slow")]
    [InlineData("search fails")]
    [InlineData("album fails")]
    [InlineData("manual only")]
    public async Task ClientApiV2_ALibraryAlbumReadsWithoutItsServiceAlbumWhenNoServiceAnswers(string trouble)
    {
        var songs = TwinSongs("deezer");
        var album = TwinAlbum("deezer", "7", songs);
        var gateway = TwinGateway([album], "deezer");
        if (trouble == "slow")
            gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(),
                    It.IsAny<int>(), It.IsAny<string?>()))
                .Returns(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(8));
                    return new SearchResult { Albums = [album] };
                });
        if (trouble == "search fails")
            gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(),
                    It.IsAny<int>(), It.IsAny<string?>()))
                .ThrowsAsync(new HttpRequestException("The service is unavailable."));
        if (trouble == "album fails")
            gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "7"))
                .ThrowsAsync(new HttpRequestException("The service is unavailable."));
        using var twins = await TwinClientAsync(gateway, songs,
            trouble == "manual only" ? ProviderUseMode.ManualOnly : ProviderUseMode.Automatic);
        var client = twins.Client;

        var watch = Stopwatch.StartNew();
        using var response = await client.GetAsync("/allstarr/v1/albums/album1");
        watch.Stop();
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(7), $"The read waited {watch.Elapsed} on the service.");
        var body = JsonNode.Parse(text)!.AsObject();
        Assert.Equal(V2Ids.Album("album1"), body["album"]!["id"]!.GetValue<string>());
        Assert.False(body.ContainsKey("serviceAlbum"), text);
        Assert.False(body.ContainsKey("couldBe"), text);
        Assert.False(body.ContainsKey("missingSongs"), text);
        if (trouble == "manual only")
            gateway.Verify(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never());
    }
}
