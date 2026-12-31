using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using allstarr.Core.Caching;
using allstarr.Providers.Contracts;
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
        public IServiceProvider Services => factory.Services;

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
        Mock<IProtocolProviderGateway> gateway, IReadOnlyList<Song> songs, ProviderUseMode deezerMode = ProviderUseMode.Automatic,
        Action<IServiceCollection>? configure = null, string libraryAlbums = TwinLibraryAlbum, string librarySongs = $"{FirstSong},{BonusSong}",
        bool cleanOnly = false)
    {
        var factory = ClientDetailsFactory(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/Users/Me") return Json(200, """{"Id":"listener"}""");
            if (request.RequestUri.AbsolutePath == "/UserViews") return Json(200, """{"Items":[]}""");
            var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
            if (query.ContainsKey("parentId") && query.GetValueOrDefault("includeItemTypes") == "Audio") return Json(200, $$"""{"Items":[{{librarySongs}}]}""");
            if (query.GetValueOrDefault("includeItemTypes") != "MusicAlbum") return Json(200, V2LibrarySong);
            return Json(200, $$"""{"Items":[{{libraryAlbums}}]}""");
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
            configure?.Invoke(services);
            if (deezerMode == ProviderUseMode.Automatic && !cleanOnly) return;
            var policies = new Mock<IEffectiveProviderPolicyResolver>();
            policies.Setup(service => service.ResolveForUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid user, CancellationToken _) => new EffectiveProviderPolicySnapshot(
                    ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty, ImmutableHashSet<string>.Empty, AudioQualityPolicy.DefaultStep, 0.07)
                {
                    UserId = user,
                    ProviderModes = ImmutableDictionary<string, ProviderUseMode>.Empty.Add("deezer", deezerMode),
                    Preferences = new(cleanOnly ? "CleanOnly" : "All")
                });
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

    // The listener's sources in search order, those named in cooling paused after failures.
    private static void SetSources(Mock<IProtocolProviderGateway> gateway, string[] order, params string[] cooling) =>
        gateway.Setup(item => item.GetAlbumSourcesAsync(It.IsAny<ProtocolExecutionContext>()))
            .ReturnsAsync((ProtocolExecutionContext context) => order.Where(source => context.Policy?.IsAutomatic(source) != false)
                .Select(source => new ProtocolAlbumSource(source, true, !cooling.Contains(source))).ToArray());

    private static void SetSearch(Mock<IProtocolProviderGateway> gateway, params Album[] albums) =>
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<int>(), It.IsAny<string?>()))
            .ReturnsAsync(() => new SearchResult
            {
                Albums = [.. albums.Select(album => new Album
                {
                    Id = album.Id, Title = album.Title, Artist = album.Artist, ExternalProvider = album.ExternalProvider, ExternalId = album.ExternalId
                })]
            });

    private static void UseMemoryCache(IServiceCollection services)
    {
        services.RemoveAll<IApplicationCache>();
        services.AddSingleton<IApplicationCache>(new TestMemoryApplicationCache());
    }

    private static async Task<JsonObject> ReadAlbumAsync(TwinClient twins, string id, string query = "")
    {
        using var response = await twins.Client.GetAsync($"/allstarr/v1/albums/{id}{query}");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        return JsonNode.Parse(text)!.AsObject();
    }

    private static Mock<IProtocolProviderGateway> TwinGateway(IReadOnlyList<Album> albums, params string[] order)
    {
        var gateway = V2BatchGateway();
        gateway.Setup(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(order);
        SetSources(gateway, order);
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

    [Fact]
    public async Task ClientApiV2_MissingSongsAreListedWhenTheirServiceNeverAnswersAboutEachSong()
    {
        var gateway = TwinGateway([TwinAlbum("deezer", "7", TwinSongs("deezer"))], "deezer");
        gateway.Setup(item => item.GetStoredSongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync((Song?)null);
        gateway.Setup(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new TaskCompletionSource<Song?>().Task);
        using var twins = await TwinClientAsync(gateway, []);

        foreach (var (path, list, titles) in new[]
                 {
                     ("album1", "missingSongs", new[] { "Second song", "Another song" }),
                     ("ext-deezer-album-7?include=tracks", "tracks", TwinSongs("deezer").Select(song => song.Title).ToArray())
                 })
        {
            using var response = await twins.Client.GetAsync($"/allstarr/v1/albums/{path}");
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
            Assert.Equal(titles, body[list]!.AsArray().Select(song => song!["title"]!.GetValue<string>()));
        }
        gateway.Verify(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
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

    [Fact]
    public async Task ClientApiV2_ASameTitledReleaseWithoutTheLibrarysSongsIsNeverTheServiceAlbum()
    {
        // The service also has a one-song release of the same title and artist, listed first: a single of another of
        // the album's songs. Only the album that holds the library's songs is its twin.
        var album = TwinSongs("deezer");
        Song[] single = [TwinSong("deezer", "s1", "Second song", 180, 1, 1, 9)];
        var gateway = TwinGateway([TwinAlbum("deezer", "8", single), TwinAlbum("deezer", "7", album)], "deezer");
        using var twins = await TwinClientAsync(gateway, [.. album, .. single]);

        using var response = await twins.Client.GetAsync("/allstarr/v1/albums/album1");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        var body = JsonNode.Parse(text)!.AsObject();
        Assert.Equal(V2Ids.Album("ext-deezer-album-7"), body["serviceAlbum"]!["id"]!.GetValue<string>());
        Assert.Equal(4, body["serviceAlbum"]!["songCount"]!.GetValue<int>());
        Assert.Equal(2, body["missingSongs"]!.AsArray().Count);
        Assert.False(body.ContainsKey("couldBe"), text);
        // Nor is it a version to switch to: the library album and the album itself are.
        Assert.Equal(["album1", "ext-deezer-album-7"], Versions(body).Select(version => version.PageId).ToArray());
    }

    // Each version as an app opens it: by libraryId, else by its ext- alias.
    private static (string PageId, string Source, bool IsLibrary, int? SongCount, bool Current, bool Available)[] Versions(JsonObject body) =>
        [.. body["versions"]!.AsArray().Select(version => (
            version!["libraryId"]?.GetValue<string>() ?? version["aliases"]![0]!.GetValue<string>(),
            version["provider"]!["id"]!.GetValue<string>(), version["libraryId"] != null, version["songCount"]?.GetValue<int>(),
            version["current"]!.GetValue<bool>(), version["available"]!.GetValue<bool>()))];

    [Fact]
    public async Task ClientApiV2_AnAlbumListsEachSourcesReleaseOfItToSwitchBetween()
    {
        // The library holds two songs of a four-song album both services have whole; deezer comes first for the listener.
        // Qobuz's stored line says five songs, but its page lists the four it has.
        var deezer = TwinSongs("deezer");
        var qobuz = TwinAlbum("qobuz", "3", TwinSongs("qobuz"));
        qobuz.SongCount = 5;
        var gateway = TwinGateway([qobuz, TwinAlbum("deezer", "7", deezer)], "deezer", "qobuz");
        using var twins = await TwinClientAsync(gateway, deezer);

        using var library = await twins.Client.GetAsync("/allstarr/v1/albums/album1");
        var text = await library.Content.ReadAsStringAsync();
        Assert.True(library.StatusCode == HttpStatusCode.OK, text);
        var body = JsonNode.Parse(text)!.AsObject();
        Assert.Equal(
            [("album1", "jellyfin", true, 2, true, true), ("ext-deezer-album-7", "deezer", false, 4, false, true), ("ext-qobuz-album-3", "qobuz", false, 4, false, true)],
            Versions(body));
        var first = body["versions"]![0]!.AsObject();
        Assert.Equal(V2Ids.Album("album1"), first["id"]!.GetValue<string>());
        Assert.Equal("/allstarr/v1/providers/jellyfin/icon", first["provider"]!["iconUrl"]?.GetValue<string>());
        Assert.Equal("Stored album", first["title"]!.GetValue<string>());
        Assert.Equal(2020, first["year"]!.GetValue<int>());
        var second = body["versions"]![1]!.AsObject();
        Assert.Equal(V2Ids.Album("ext-deezer-album-7"), second["id"]!.GetValue<string>());
        Assert.Equal("/allstarr/v1/providers/deezer/icon?variant=glyph", second["provider"]!["glyphUrl"]!.GetValue<string>());
        // A version is the serviceAlbum object, which is still named.
        Assert.Equal(V2Ids.Album("ext-deezer-album-7"), body["serviceAlbum"]!["id"]!.GetValue<string>());
        Assert.Equal("titles", second["by"]!.GetValue<string>());

        // Each service album lists the same versions, itself the current one.
        foreach (var (id, at) in new[] { ("ext-deezer-album-7", 1), ("ext-qobuz-album-3", 2) })
        {
            using var service = await twins.Client.GetAsync($"/allstarr/v1/albums/{V2Ids.Album(id)}?include=tracks");
            var serviceText = await service.Content.ReadAsStringAsync();
            Assert.True(service.StatusCode == HttpStatusCode.OK, serviceText);
            var versions = Versions(JsonNode.Parse(serviceText)!.AsObject());
            Assert.Equal(["album1", "ext-deezer-album-7", "ext-qobuz-album-3"], versions.Select(version => version.PageId).ToArray());
            Assert.Equal(at, Array.FindIndex(versions, version => version.Current));
            Assert.Single(versions, version => version.Current);
            Assert.Equal(4, versions[at].SongCount);
        }
    }

    [Theory]
    [InlineData("album1")]
    [InlineData("ext-qobuz-album-3")]
    public async Task ClientApiV2_OpeningAnAlbumJoinsItsSongsCopiesOnEveryRelease(string opened)
    {
        // The same four songs, one of them another recording at the second service.
        var deezer = TwinSongs("deezer");
        Song[] qobuz =
        [
            TwinSong("qobuz", "q1", "Stored song", 201, 1, 1, 1),
            TwinSong("qobuz", "q2", "Second song", 180, 1, 2, 2),
            TwinSong("qobuz", "q3", "Bonus song", 150, 2, 1, 3),
            TwinSong("qobuz", "q4", "Another song", 200, 2, 2, 14)
        ];
        var gateway = TwinGateway([TwinAlbum("qobuz", "3", qobuz), TwinAlbum("deezer", "7", deezer)], "deezer", "qobuz");
        var joined = new List<string>();
        gateway.Setup(item => item.RememberAlbumCopies(It.IsAny<ProtocolExecutionContext>(), It.IsAny<IReadOnlyList<IReadOnlyList<Song>>>()))
            .Callback((ProtocolExecutionContext _, IReadOnlyList<IReadOnlyList<Song>> songs) =>
                joined.AddRange(songs.Select(copies => string.Join("+", copies.Select(song => song.ExternalId)))));
        using var twins = await TwinClientAsync(gateway, deezer, configure: UseMemoryCache);

        // The service album's page takes the other release as stored, so the library album's page reads it first.
        await ReadAlbumAsync(twins, V2Ids.Album("album1"));
        gateway.Setup(item => item.GetStoredAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "7")).ReturnsAsync(TwinAlbum("deezer", "7", deezer));
        joined.Clear();
        await ReadAlbumAsync(twins, V2Ids.Album(opened), "?include=tracks");

        Assert.Equal(["t1+q1", "t2+q2", "t3+q3"], joined);
    }

    [Fact]
    public async Task ClientApiV2_OpeningAnAlbumTiesItsSongsToTheOnlyServiceThatHasIt()
    {
        var deezer = TwinSongs("deezer");
        var gateway = TwinGateway([TwinAlbum("deezer", "7", deezer)], "deezer");
        var joined = new List<string>();
        gateway.Setup(item => item.RememberAlbumCopies(It.IsAny<ProtocolExecutionContext>(), It.IsAny<IReadOnlyList<IReadOnlyList<Song>>>()))
            .Callback((ProtocolExecutionContext _, IReadOnlyList<IReadOnlyList<Song>> songs) =>
                joined.AddRange(songs.Select(copies => string.Join("+", copies.Select(song => song.ExternalId)))));
        using var twins = await TwinClientAsync(gateway, []);

        await ReadAlbumAsync(twins, V2Ids.Album("album1"));

        // The two songs the library has, and not the two it lacks.
        Assert.Equal(["t1", "t3"], joined);
    }

    // What is stored of a song is often a search row, or the single it came out as first.
    [Fact]
    public async Task ClientApiV2_AnAlbumsSongsHaveTheirPlaceAndLengthOnThatAlbum()
    {
        var deezer = TwinSongs("deezer");
        var stored = TwinSongs("deezer").Select((song, index) =>
        {
            song.DiscNumber = null;
            song.Track = index == 0 ? 1 : index == 3 ? 7 : null;
            if (index == 1) song.Duration = null;
            return song;
        }).ToArray();
        using var twins = await TwinClientAsync(TwinGateway([TwinAlbum("deezer", "7", deezer)], "deezer"), stored);
        // So have the songs the library's album lacks.
        Assert.Equal([180_000, 200_000], (await ReadAlbumAsync(twins, V2Ids.Album("album1")))["missingSongs"]!.AsArray().Select(track => track!["durationMs"]?.GetValue<long>() ?? 0));

        var body = await ReadAlbumAsync(twins, V2Ids.Album("ext-deezer-album-7"), "?include=tracks");

        Assert.Equal([(1, 1, 200_000), (1, 2, 180_000), (2, 1, 150_000), (2, 2, 200_000)], body["tracks"]!.AsArray().Select(track =>
            (track!["disc"]?.GetValue<int>(), track["track"]?.GetValue<int>(), track["durationMs"]?.GetValue<long>())).Select(place => (place.Item1 ?? 0, place.Item2 ?? 0, place.Item3 ?? 0)));
    }

    [Fact]
    public async Task ClientApiV2_AnAlbumKeepsItsVersionsWhenAServiceMissesTheWaitOrCoolsDown()
    {
        // Both services were proven once. Then deezer misses the search, then its album can't be read either, and later it
        // cools down after failures: it keeps its place, and the album stays deezer's while deezer is well.
        var deezer = TwinSongs("deezer");
        var qobuz = TwinAlbum("qobuz", "3", TwinSongs("qobuz"));
        var gateway = TwinGateway([qobuz, TwinAlbum("deezer", "7", deezer)], "deezer", "qobuz");
        var cache = new TestMemoryApplicationCache();
        using var twins = await TwinClientAsync(gateway, deezer, configure: services => services.AddSingleton<IApplicationCache>(cache));

        var first = await ReadAlbumAsync(twins, "album1");
        Assert.Equal(["album1", "ext-deezer-album-7", "ext-qobuz-album-3"], Versions(first).Select(version => version.PageId).ToArray());
        // A restart keeps what was proven.
        var kept = cache.GetKeysByPattern("*:album-twins:*").ToArray();
        Assert.NotEmpty(kept);
        Assert.All(kept, key => Assert.True(ApplicationCachePayloadPolicy.IsRestartSafe(key), key));

        SetSearch(gateway, qobuz);
        var missed = await ReadAlbumAsync(twins, "album1");
        Assert.Equal(Versions(first), Versions(missed));
        Assert.True(JsonNode.DeepEquals(first["serviceAlbum"], missed["serviceAlbum"]), missed.ToJsonString());
        Assert.Equal(2, missed["missingSongs"]!.AsArray().Count);

        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "7"))
            .ThrowsAsync(new HttpRequestException("The service is unavailable."));
        var failing = await ReadAlbumAsync(twins, "album1");
        Assert.Equal(Versions(first), Versions(failing));
        Assert.True(JsonNode.DeepEquals(first["serviceAlbum"], failing["serviceAlbum"]), failing.ToJsonString());
        // Its songs can't be read, so the missing ones come from the next service, which is named with them.
        Assert.Equal(2, failing["missingSongs"]!.AsArray().Count);
        Assert.Equal("qobuz", failing["missingSongsFrom"]!["id"]!.GetValue<string>());

        SetSources(gateway, ["deezer", "qobuz"], cooling: "deezer");
        var cooled = await ReadAlbumAsync(twins, "album1");
        Assert.Equal(
            [("album1", true), ("ext-deezer-album-7", false), ("ext-qobuz-album-3", true)],
            Versions(cooled).Select(version => (version.PageId, version.Available)).ToArray());
        Assert.Equal(V2Ids.Album("ext-qobuz-album-3"), cooled["serviceAlbum"]!["id"]!.GetValue<string>());

        // A source turned off drops out, and is listed again at once when it is turned back on.
        SetSources(gateway, ["qobuz"]);
        Assert.Equal(["album1", "ext-qobuz-album-3"], Versions(await ReadAlbumAsync(twins, "album1")).Select(version => version.PageId).ToArray());
        SetSources(gateway, ["deezer", "qobuz"]);
        Assert.Equal(Versions(first), Versions(await ReadAlbumAsync(twins, "album1")));
    }

    [Theory]
    [InlineData("deezer", "spotiflac-deezer")]
    [InlineData("spotiflac-deezer", "deezer")]
    public async Task ClientApiV2_AServiceReadByTwoSourcesIsOneVersionNamedByTheSourceListedFirst(string first, string second)
    {
        // The built-in Deezer calls the album "7" and the extension "deezer:7". The search lists them in either order.
        string Id(string source) => source == "deezer" ? "7" : "deezer:7";
        var firstId = Id(first);
        var songs = TwinSongs("deezer");
        var albums = new[] { TwinAlbum(second, Id(second), songs), TwinAlbum(first, firstId, songs) };
        var gateway = TwinGateway([albums[0]], first, second);
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), first, firstId)).ReturnsAsync(albums[1]);
        SetSearch(gateway, albums);
        using var twins = await TwinClientAsync(gateway, songs, configure: UseMemoryCache);

        var both = await ReadAlbumAsync(twins, "album1");
        Assert.Equal(["album1", albums[1].Id], Versions(both).Select(version => version.PageId).ToArray());
        Assert.Equal(albums[1].Id, both["serviceAlbum"]!["aliases"]![0]!.GetValue<string>());

        // Only the other source answers, and the first cools down: the album is the same one, and still opens through the other.
        SetSearch(gateway, albums[0]);
        SetSources(gateway, [first, second], cooling: first);
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), first, firstId))
            .ThrowsAsync(new ProtocolProviderUnavailableException(new ProviderError(ProviderErrorKind.TransientFailure)));
        var one = await ReadAlbumAsync(twins, "album1");
        Assert.Equal(Versions(both), Versions(one));
        Assert.True(JsonNode.DeepEquals(both["serviceAlbum"], one["serviceAlbum"]), one.ToJsonString());

        // Opened by the second source's id, that album is the service's version and the current one.
        var opened = await ReadAlbumAsync(twins, V2Ids.Album(albums[0].Id), "?include=tracks");
        Assert.Equal([("album1", false), (albums[0].Id, true)], Versions(opened).Select(version => (version.PageId, version.Current)).ToArray());
        Assert.Equal(4, opened["tracks"]!.AsArray().Count);
        Assert.Equal(4, opened["album"]!["songCount"]!.GetValue<int>());
    }

    [Fact]
    public async Task ClientApiV2_ATruncatedSongListNeitherRejectsNorForgetsTheRightRelease()
    {
        // The album has four songs. The service's stored copy was cut to its first one, so the album is asked for again.
        var songs = TwinSongs("deezer");
        Album Cut(int from, int count)
        {
            var album = TwinAlbum("deezer", "7", songs[from..(from + count)]);
            album.SongCount = 4;
            return album;
        }
        var gateway = TwinGateway([TwinAlbum("deezer", "7", songs)], "deezer");
        gateway.Setup(item => item.GetStoredAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "7")).ReturnsAsync(() => Cut(0, 1));
        using var twins = await TwinClientAsync(gateway, songs, configure: UseMemoryCache);
        var whole = await ReadAlbumAsync(twins, "album1");
        Assert.Equal(4, whole["serviceAlbum"]!["songCount"]!.GetValue<int>());
        Assert.Equal(2, whole["missingSongs"]!.AsArray().Count);

        // The service itself answers with a cut list holding none of the library's songs: it proves nothing either way.
        gateway.Setup(item => item.GetStoredAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "7")).ReturnsAsync((Album?)null);
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "7")).ReturnsAsync(() => Cut(1, 1));
        var cut = await ReadAlbumAsync(twins, "album1");
        // It is still the album, counting the one song its page lists now.
        Assert.Equal(1, cut["serviceAlbum"]!["songCount"]!.GetValue<int>());
        cut["serviceAlbum"]!["songCount"] = 4;
        Assert.True(JsonNode.DeepEquals(whole["serviceAlbum"], cut["serviceAlbum"]), cut.ToJsonString());

        // Never proven before, the same list is only an album it could be, and says why. One library song on it is no
        // proof either: the other may not be among the songs left out.
        using var fresh = await TwinClientAsync(gateway, songs, configure: UseMemoryCache);
        var could = await ReadAlbumAsync(fresh, "album1");
        Assert.False(could.ContainsKey("serviceAlbum"), could.ToJsonString());
        Assert.Equal("Same title and artist. Only 1 of its 4 songs could be read.", could["couldBe"]![0]!["reason"]!.GetValue<string>());
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "7")).ReturnsAsync(() => Cut(0, 1));
        Assert.False((await ReadAlbumAsync(fresh, "album1")).ContainsKey("serviceAlbum"));
        // The library's songs all on it do prove it, whatever else the service left out.
        Song[] both = [songs[0], songs[2]];
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "7")).ReturnsAsync(() =>
        {
            var album = TwinAlbum("deezer", "7", both);
            album.SongCount = 4;
            return album;
        });
        var proven = await ReadAlbumAsync(fresh, "album1");
        Assert.Equal(V2Ids.Album("ext-deezer-album-7"), proven["serviceAlbum"]!["id"]!.GetValue<string>());

        // The whole album without the library's songs does take the proof back.
        var others = TwinAlbum("deezer", "7", TwinSongs("deezer", sameSongs: false));
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "7")).ReturnsAsync(others);
        var gone = await ReadAlbumAsync(fresh, "album1");
        Assert.False(gone.ContainsKey("serviceAlbum"), gone.ToJsonString());
        Assert.Equal(["album1"], Versions(gone).Select(version => version.PageId).ToArray());
    }

    [Fact]
    public async Task ClientApiV2_AServiceAlbumThatIsNoLibraryAlbumListsNoVersions()
    {
        var songs = TwinSongs("deezer", sameSongs: false);
        var gateway = TwinGateway([TwinAlbum("deezer", "7", songs)], "deezer");
        using var twins = await TwinClientAsync(gateway, songs);

        using var response = await twins.Client.GetAsync($"/allstarr/v1/albums/{V2Ids.Album("ext-deezer-album-7")}");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        Assert.False(JsonNode.Parse(text)!.AsObject().ContainsKey("versions"), text);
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

    // Another edition of the album on the same service, with every library song too.
    private static Song[] SecondEdition() =>
    [
        TwinSong("deezer", "u1", "Stored song", 200, 1, 1, 31), TwinSong("deezer", "u2", "Second song", 180, 1, 2, 32),
        TwinSong("deezer", "u3", "Bonus song", 150, 2, 1, 33), TwinSong("deezer", "u4", "Another song", 200, 2, 2, 34)
    ];

    private static string[] VersionIds(JsonObject body) => [.. Versions(body).Select(item => item.PageId)];

    // The last search is too old: a read starts another one behind it, for the reads after it.
    private static async Task SearchAgainAsync(TwinClient twins, TestMemoryApplicationCache cache)
    {
        const string searched = "*:album-twins:*:searched";
        foreach (var key in cache.GetKeysByPattern(searched).ToArray()) await cache.DeleteAsync(key);
        await ReadAlbumAsync(twins, "album1");
        for (var wait = 0; wait < 100 && !cache.GetKeysByPattern(searched).Any(); wait++) await Task.Delay(50);
        Assert.NotEmpty(cache.GetKeysByPattern(searched));
    }

    private static string[] CouldBeIds(JsonObject body) =>
        body["couldBe"] is { } offered ? [.. offered.AsArray().Select(item => item!["aliases"]![0]!.GetValue<string>())] : [];

    [Theory]
    // The library's "Stored album" has two songs. Listed as title, explicit (null when unsaid) and songs; the first is album 7.
    [InlineData("Stored album (Deluxe Edition)", null, 4, "Stored album", null, 4, "8")]
    [InlineData("Stored album", false, 4, "Stored album - EP", true, 4, "8")]
    [InlineData("Stored album", null, 4, "Stored album", null, 3, "8")]
    [InlineData("Stored album", false, 3, "Stored album", null, 4, "8")]
    [InlineData("Stored album", true, 4, "Stored album", true, 4, "7")]
    [InlineData("Stored album", true, 4, "Stored album", false, 4, "8", true)]
    public async Task ClientApiV2_OfAServicesTwoEditionsTheOneClosestToTheLibrarysIsItsVersion(string firstTitle, bool? firstExplicit, int firstSongs,
        string secondTitle, bool? secondExplicit, int secondSongs, string expected, bool cleanOnly = false)
    {
        // Every song both sides have is in the first three.
        Album Edition(string id, Song[] songs, string title, bool? isExplicit)
        {
            var album = TwinAlbum("deezer", id, songs);
            (album.Title, album.IsExplicit) = (title, isExplicit);
            return album;
        }
        var first = Edition("7", TwinSongs("deezer")[..firstSongs], firstTitle, firstExplicit);
        var second = Edition("8", SecondEdition()[..secondSongs], secondTitle, secondExplicit);
        var gateway = TwinGateway([first, second, TwinAlbum("qobuz", "3", TwinSongs("qobuz"))], "deezer", "qobuz");
        using var twins = await TwinClientAsync(gateway, [.. first.Songs, .. second.Songs], configure: UseMemoryCache, cleanOnly: cleanOnly);
        for (var read = 0; read < 2; read++)
        {
            var body = await ReadAlbumAsync(twins, "album1");
            Assert.Equal(["album1", "ext-deezer-album-" + expected, "ext-qobuz-album-3"], VersionIds(body));
            Assert.False(body.ContainsKey("couldBe"), body.ToJsonString());
            // Read again with the service cooling down, it is still the one.
            SetSources(gateway, ["deezer", "qobuz"], cooling: "deezer");
            SetSearch(gateway);
            foreach (var id in new[] { "7", "8" })
                gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", id)).ThrowsAsync(new HttpRequestException("down"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClientApiV2_AServicesTwoEditionsReadTheSameWhicheverCameFirst(bool secondFirst)
    {
        var songs = TwinSongs("deezer");
        var first = TwinAlbum("deezer", "7", songs);
        var second = TwinAlbum("deezer", "8", SecondEdition());
        var gateway = TwinGateway([first, second], "deezer");
        var cache = new TestMemoryApplicationCache();
        using var twins = await TwinClientAsync(gateway, [.. songs, .. SecondEdition()], configure: services => services.AddSingleton<IApplicationCache>(cache));
        SetSearch(gateway, secondFirst ? second : first);
        Assert.Equal(["album1", secondFirst ? second.Id : first.Id], VersionIds(await ReadAlbumAsync(twins, "album1")));

        // Both seen once, it is always the same one, also when a later search misses it.
        foreach (var found in new Album[][] { [first, second], [second], [first], [] })
        {
            SetSearch(gateway, found);
            await SearchAgainAsync(twins, cache);
            var body = await ReadAlbumAsync(twins, "album1");
            Assert.Equal(["album1", first.Id], VersionIds(body));
            Assert.Equal(2, body["missingSongs"]!.AsArray().Count);
        }
        // It turns out not to be the album: the other is.
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "7"))
            .ReturnsAsync(TwinAlbum("deezer", "7", TwinSongs("deezer", sameSongs: false)));
        Assert.Equal(["album1", second.Id], VersionIds(await ReadAlbumAsync(twins, "album1")));
    }

    [Fact]
    public async Task ClientApiV2_ALibraryAlbumWithASongOfItsOwnIsStillTheServicesAlbum()
    {
        // Two of the library's three songs are on it. The third is there too, spelt another way, so it isn't missing here.
        const string misspelt = """{"Id":"spelt","Name":"Secnd song","Type":"Audio","Artists":["Stored artist"],"ArtistItems":[{"Name":"Stored artist","Id":"artist1"}],"RunTimeTicks":1800000000}""";
        var songs = TwinSongs("deezer");
        using var twins = await TwinClientAsync(TwinGateway([TwinAlbum("deezer", "7", songs)], "deezer"), songs, librarySongs: $"{FirstSong},{BonusSong},{misspelt}");

        var body = await ReadAlbumAsync(twins, "album1");
        Assert.Equal("titles", body["serviceAlbum"]!["by"]!.GetValue<string>());
        Assert.Contains("ext-deezer-song-t4", Assert.Single(body["missingSongs"]!.AsArray())!["aliases"]!.AsArray().Select(alias => alias!.GetValue<string>()));
        var page = await ReadAlbumAsync(twins, V2Ids.Album("ext-deezer-album-7"));
        Assert.Equal("album1", page["libraryAlbum"]!["libraryId"]!.GetValue<string>());
    }

    [Fact]
    public async Task ClientApiV2_AServiceAlbumPageWaitsOnASlowSearchOnlyOnce()
    {
        var songs = TwinSongs("deezer");
        var qobuz = TwinAlbum("qobuz", "3", TwinSongs("qobuz"));
        var gateway = TwinGateway([TwinAlbum("deezer", "7", songs), qobuz], "deezer", "qobuz");
        var searches = 0;
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>()))
            .Returns(async () =>
            {
                Interlocked.Increment(ref searches);
                await Task.Delay(TimeSpan.FromSeconds(5));
                return new SearchResult { Albums = [qobuz] };
            });
        using var twins = await TwinClientAsync(gateway, songs, configure: UseMemoryCache);
        var page = V2Ids.Album("ext-deezer-album-7");
        Assert.Equal(["album1", "ext-deezer-album-7"], VersionIds(await ReadAlbumAsync(twins, page, "?include=tracks")));

        // The next pages answer from what was proven while the services are searched once behind them, and then list what
        // that search found.
        for (var read = 0; read < 2; read++)
        {
            var watch = Stopwatch.StartNew();
            Assert.Equal("ext-deezer-album-7", VersionIds(await ReadAlbumAsync(twins, page, "?include=tracks"))[1]);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"The page waited {watch.Elapsed} on a search.");
        }
        Assert.Equal(2, searches);
        string[] listed = [];
        for (var attempt = 0; attempt < 40 && listed.Length < 3; attempt++)
        {
            await Task.Delay(500);
            listed = VersionIds(await ReadAlbumAsync(twins, page, "?include=tracks"));
        }
        Assert.Equal(["album1", "ext-deezer-album-7", "ext-qobuz-album-3"], listed);
        Assert.Equal(2, searches);

        // Nor does it wait on another service's album it already knows.
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "3"))
            .Returns(async () => { await Task.Delay(TimeSpan.FromSeconds(5)); return qobuz; });
        var again = Stopwatch.StartNew();
        Assert.Equal(listed, VersionIds(await ReadAlbumAsync(twins, page, "?include=tracks")));
        Assert.True(again.Elapsed < TimeSpan.FromSeconds(2), $"The page waited {again.Elapsed} on another service.");
    }

    [Fact]
    public async Task ClientApiV2_ALibraryAlbumPageWaitsOnASlowSearchOnlyOnce()
    {
        var songs = TwinSongs("deezer");
        var deezer = TwinAlbum("deezer", "7", songs);
        var qobuz = TwinAlbum("qobuz", "3", TwinSongs("qobuz"));
        var gateway = TwinGateway([deezer, qobuz], "deezer", "qobuz");
        var searches = 0;
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>()))
            .Returns(async () =>
            {
                Interlocked.Increment(ref searches);
                await Task.Delay(TimeSpan.FromSeconds(5));
                return new SearchResult { Albums = [deezer, qobuz] };
            });
        using var twins = await TwinClientAsync(gateway, songs, configure: UseMemoryCache);
        Assert.False((await ReadAlbumAsync(twins, "album1", "?include=tracks")).ContainsKey("serviceAlbum"));
        // The search that ran out of time goes on behind that page, not behind the next one.
        for (var wait = 0; wait < 100 && Volatile.Read(ref searches) < 2; wait++) await Task.Delay(20);
        Assert.Equal(2, searches);

        async Task<JsonObject> SoonAsync()
        {
            var watch = Stopwatch.StartNew();
            var body = await ReadAlbumAsync(twins, "album1", "?include=tracks");
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"The page waited {watch.Elapsed} on a search.");
            return body;
        }
        await SoonAsync();
        var found = await SoonAsync();
        for (var attempt = 0; attempt < 40 && !found.ContainsKey("serviceAlbum"); attempt++)
        {
            await Task.Delay(500);
            found = await SoonAsync();
        }
        Assert.Equal(["album1", "ext-deezer-album-7", "ext-qobuz-album-3"], VersionIds(found));
        Assert.Equal(2, found["missingSongs"]!.AsArray().Count);
        Assert.Equal(2, searches);
    }

    [Fact]
    public async Task ClientApiV2_AnAlbumWithoutALibrarySongIsNotProvenByItsCutShortList()
    {
        // The whole album has a live take of the library's "Bonus song", so it isn't the library's album. Cut to the song
        // they share, it can't say so.
        var songs = TwinSongs("deezer", sameSongs: false);
        songs[0] = TwinSong("deezer", "t1", "Stored song", 200, 1, 1, 1);
        var cut = TwinAlbum("deezer", "7", songs[..1]);
        cut.SongCount = 4;
        var gateway = TwinGateway([TwinAlbum("deezer", "7", songs)], "deezer");
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "7")).ReturnsAsync(cut);
        using var twins = await TwinClientAsync(gateway, songs, configure: UseMemoryCache);
        var partial = await ReadAlbumAsync(twins, "album1");
        Assert.False(partial.ContainsKey("serviceAlbum"), partial.ToJsonString());
        Assert.Equal("Same title and artist. Only 1 of its 4 songs could be read.", partial["couldBe"]![0]!["reason"]!.GetValue<string>());
        var page = await ReadAlbumAsync(twins, V2Ids.Album("ext-deezer-album-7"), "?include=tracks");
        Assert.False(page.ContainsKey("libraryAlbum"), page.ToJsonString());

        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "7")).ReturnsAsync(TwinAlbum("deezer", "7", songs));
        var whole = await ReadAlbumAsync(twins, "album1");
        Assert.False(whole.ContainsKey("serviceAlbum"), whole.ToJsonString());
    }

    [Fact]
    public async Task ClientApiV2_MissingSongsNameTheirServiceAndNeverComeWithoutAServiceAlbum()
    {
        var deezer = TwinSongs("deezer");
        var gateway = TwinGateway([TwinAlbum("qobuz", "3", TwinSongs("qobuz")), TwinAlbum("deezer", "7", deezer)], "deezer", "qobuz");
        using var twins = await TwinClientAsync(gateway, deezer, configure: UseMemoryCache);
        string[] Read(JsonObject body) => [body["serviceAlbum"]!["provider"]!["id"]!.GetValue<string>(), body["missingSongsFrom"]!["id"]!.GetValue<string>(),
            body["missingSongs"]![0]!["aliases"]!.AsArray().Select(alias => alias!.GetValue<string>()).First(alias => alias.StartsWith("ext-", StringComparison.Ordinal)).Split('-')[1]];

        var same = await ReadAlbumAsync(twins, "album1");
        Assert.Equal(["deezer", "deezer", "deezer"], Read(same));
        Assert.True(JsonNode.DeepEquals(same["serviceAlbum"]!["provider"], same["missingSongsFrom"]), same.ToJsonString());

        // Deezer's album can't be read: it is still the album, and Qobuz's copies fill its gaps.
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "7")).ThrowsAsync(new HttpRequestException("down"));
        var other = await ReadAlbumAsync(twins, "album1");
        Assert.Equal(["deezer", "qobuz", "qobuz"], Read(other));
        Assert.Equal([(1, 2), (2, 2)], other["missingSongs"]!.AsArray().Select(song => (song!["disc"]!.GetValue<int>(), song["track"]!.GetValue<int>())));

        // Neither can be read, then neither is available though Qobuz's songs are stored: no songs, and no name for them.
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "3")).ThrowsAsync(new HttpRequestException("down"));
        var none = await ReadAlbumAsync(twins, "album1");
        Assert.True(none.ContainsKey("serviceAlbum"), none.ToJsonString());
        Assert.False(none.ContainsKey("missingSongs") || none.ContainsKey("missingSongsFrom"), none.ToJsonString());
        SetSources(gateway, ["deezer", "qobuz"], "deezer", "qobuz");
        gateway.Setup(item => item.GetStoredAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "3")).ReturnsAsync(TwinAlbum("qobuz", "3", TwinSongs("qobuz")));
        var cooling = await ReadAlbumAsync(twins, "album1");
        Assert.Equal(["album1", "ext-deezer-album-7", "ext-qobuz-album-3"], VersionIds(cooling));
        Assert.False(cooling.ContainsKey("serviceAlbum") || cooling.ContainsKey("missingSongs") || cooling.ContainsKey("missingSongsFrom"), cooling.ToJsonString());
    }

    [Fact]
    public async Task ClientApiV2_MissingSongsAreTheOnesTheServicesAgreeOnAndNotTheFirstServices()
    {
        var deezer = TwinSongs("deezer").Append(TwinSong("deezer", "t5", "Older single", 190, 2, 3, 5)).ToArray();
        var tidal = TwinSongs("tidal").Select((song, index) => { song.ExternalId = $"w{index + 1}"; return song; }).ToArray();
        var gateway = TwinGateway([TwinAlbum("deezer", "7", deezer), TwinAlbum("qobuz", "3", TwinSongs("qobuz")), TwinAlbum("tidal", "5", tidal)],
            "deezer", "qobuz", "tidal");
        using var twins = await TwinClientAsync(gateway, deezer);

        var body = await ReadAlbumAsync(twins, "album1");

        Assert.Equal("deezer", body["serviceAlbum"]!["provider"]!["id"]!.GetValue<string>());
        Assert.Equal("qobuz", body["missingSongsFrom"]!["id"]!.GetValue<string>());
        Assert.Equal([(1, 2), (2, 2)], body["missingSongs"]!.AsArray().Select(song => (song!["disc"]!.GetValue<int>(), song["track"]!.GetValue<int>())));
    }

    [Theory]
    [InlineData("deezer", "house-deezer")]
    [InlineData("house-deezer", "deezer")]
    public async Task ClientApiV2_AnExtensionNamedLikeAnotherServiceSaysSoInThatAnswerOnly(string first, string second)
    {
        const string extension = "house-deezer";
        var deezer = TwinSongs("deezer");
        Song[] own = [.. TwinSongs("deezer").Select(song =>
        {
            song.Id = $"ext-{extension}-song-{song.ExternalId}";
            song.ExternalProvider = extension;
            return song;
        })];
        var gateway = TwinGateway([TwinAlbum("deezer", "7", deezer), TwinAlbum(extension, "70", own)], first, second);
        void Named(IServiceCollection services)
        {
            UseMemoryCache(services);
            services.AddProviderDescriptor(new ProviderDescriptor(extension, "Deezer", "Fixture provider", ProviderOrigin.Extension, "1", "1",
                [new(ProviderCapabilityKind.Metadata, ProviderCapabilitySupportState.ConfiguredOnly, ProviderAccountRequirement.None, "1")],
                new ProviderPermissionDescriptor(), entryPoint: "index.js"));
        }
        using var twins = await TwinClientAsync(gateway, deezer, configure: Named);
        string Name(string provider) => provider == extension ? "Deezer (extension)" : "Deezer";
        var body = await ReadAlbumAsync(twins, "album1");
        Assert.Equal([(first, Name(first)), (second, Name(second))], body["versions"]!.AsArray().Skip(1)
            .Select(item => (item!["provider"]!["id"]!.GetValue<string>(), item["provider"]!["name"]!.GetValue<string>())));
        Assert.Equal(Name(first), body["serviceAlbum"]!["provider"]!["name"]!.GetValue<string>());
        Assert.Equal(Name(first), body["missingSongsFrom"]!["name"]!.GetValue<string>());

        // Alone in an answer, the extension goes by its own name.
        SetSources(gateway, [extension]);
        var alone = await ReadAlbumAsync(twins, "album1");
        Assert.Equal("Deezer", Assert.Single(alone["versions"]!.AsArray().Skip(1))!["provider"]!["name"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClientApiV2_EveryVersionCountsTheSongsItsOwnPageLists(bool cleanOnly)
    {
        // Every song of the first service's album carries the album's barcode, two of its places are one recording and one
        // song is explicit; the second service lists one song twice. A clean-only listener's albums leave the explicit one out.
        Album Six(string provider, string id)
        {
            Song[] songs =
            [
                .. TwinSongs(provider), TwinSong(provider, "x5", "Fifth song", 210, 2, 3, provider == "deezer" ? 5 : 15),
                TwinSong(provider, "x6", "Sixth song", 220, 2, 4, provider == "deezer" ? 6 : 16)
            ];
            foreach (var song in songs)
            {
                song.Upc = provider == "deezer" ? "191404113950" : null;
                song.AlbumId = $"ext-{provider}-album-{id}";
                song.ExplicitContentLyrics = song.Title == "Fifth song" ? 1 : 0;
            }
            if (provider == "deezer") songs[1].Id = songs[3].Id = "ext-allstarr-song-0199a468-3ac7-799c-8f10-914282c0e604";
            else songs = [.. songs, songs[5]];
            return TwinAlbum(provider, id, songs);
        }
        var policy = new EffectiveProviderPolicySnapshot(ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty,
            ImmutableHashSet<string>.Empty, AudioQualityPolicy.DefaultStep, 0.07)
        { Preferences = new(cleanOnly ? "CleanOnly" : "All") };
        var gateway = TwinGateway([TwinAlbum("deezer", "7", TwinSongs("deezer")), TwinAlbum("qobuz", "3", TwinSongs("qobuz"))], "deezer", "qobuz");
        void Give(string provider, string id, bool answers)
        {
            Album Read()
            {
                var album = Six(provider, id);
                Core.Music.ServiceAlbumReads.KeepAllowed(album, policy);
                return album;
            }
            gateway.Setup(item => item.GetStoredAlbumAsync(It.IsAny<ProtocolExecutionContext>(), provider, id)).ReturnsAsync(Read);
            var asked = gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), provider, id));
            if (answers) asked.ReturnsAsync(Read);
            else asked.ThrowsAsync(new ProtocolProviderUnavailableException(new ProviderError(ProviderErrorKind.TransientFailure)));
        }
        var policies = new Mock<IEffectiveProviderPolicyResolver>();
        policies.Setup(service => service.ResolveForUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid user, CancellationToken _) => policy with { UserId = user });
        policies.Setup(service => service.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(policy);
        using var twins = await TwinClientAsync(gateway, Six("deezer", "7").Songs.DistinctBy(song => song.ExternalId).ToArray(), configure: services =>
        {
            UseMemoryCache(services);
            services.RemoveAll<IEffectiveProviderPolicyResolver>();
            services.AddSingleton(policies.Object);
        });
        foreach (var answers in new[] { true, false })
        {
            Give("deezer", "7", answers);
            Give("qobuz", "3", answers);
            foreach (var page in new[] { "album1", V2Ids.Album("ext-deezer-album-7"), V2Ids.Album("ext-qobuz-album-3") })
            {
                var versions = Versions(await ReadAlbumAsync(twins, page, "?include=tracks"));
                Assert.Equal(["album1", "ext-deezer-album-7", "ext-qobuz-album-3"], versions.Select(version => version.PageId));
                foreach (var version in versions.Where(version => !version.IsLibrary))
                    foreach (var scope in new[] { "parentId", "AlbumIds" })
                    {
                        var opened = JsonNode.Parse(await twins.Client.GetStringAsync(
                            $"/Items?userId=listener&{scope}={version.PageId}&includeItemTypes=Audio&recursive=true&api_key=listener-token"))!;
                        Assert.Equal((version.PageId, cleanOnly ? 5 : 6), (version.PageId, version.SongCount));
                        Assert.Equal((page, version.PageId, version.SongCount), (page, version.PageId, opened["Items"]!.AsArray().Count));
                        Assert.Equal(version.SongCount, opened["TotalRecordCount"]!.GetValue<int>());
                    }
            }
        }
    }

    [Fact]
    public async Task ClientApiV2_AnAlbumsVersionsStayTheSameWhileServicesGoUpAndDown()
    {
        var deezer = TwinSongs("deezer");
        var seven = TwinAlbum("deezer", "7", deezer);
        var three = TwinAlbum("qobuz", "3", TwinSongs("qobuz"));
        var gateway = TwinGateway([three, seven], "deezer", "qobuz");
        using var twins = await TwinClientAsync(gateway, deezer, configure: UseMemoryCache);
        string[] expected = ["album1", "ext-deezer-album-7", "ext-qobuz-album-3"];
        Assert.Equal(expected, VersionIds(await ReadAlbumAsync(twins, "album1")));
        void State(Album album, string state)
        {
            var setup = gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), album.ExternalProvider!, album.ExternalId!));
            if (state == "slow") setup.Returns(async () => { await Task.Delay(4000); return album; });
            else if (state == "up") setup.ReturnsAsync(album);
            else if (state == "gone") setup.ReturnsAsync((Album?)null);
            else setup.ThrowsAsync(new ProtocolProviderUnavailableException(new ProviderError(ProviderErrorKind.TransientFailure)));
        }
        foreach (var first in new[] { "down", "slow", "up", "gone" })
            foreach (var second in new[] { "up", "down", "slow" })
                foreach (var cooling in new[] { false, true })
                {
                    State(seven, first);
                    State(three, second);
                    SetSources(gateway, ["deezer", "qobuz"], cooling ? "deezer" : "none");
                    SetSearch(gateway, [.. new[] { (seven, first), (three, second) }.Where(item => item.Item2 == "up").Select(item => item.Item1)]);
                    foreach (var page in new[] { "album1", V2Ids.Album("ext-qobuz-album-3") })
                    {
                        // A service page needs its own service to answer.
                        if (page != "album1" && second != "up") continue;
                        var body = await ReadAlbumAsync(twins, page);
                        Assert.True(expected.SequenceEqual(VersionIds(body)), $"{first}/{second}/{cooling}/{page}: {body.ToJsonString()}");
                        Assert.Equal(body.ContainsKey("missingSongs"), body.ContainsKey("missingSongsFrom"));
                        if (page != "album1") continue;
                        var named = body["serviceAlbum"]!["aliases"]![0]!.GetValue<string>();
                        Assert.True(Versions(body).Single(item => item.PageId == named).Available, body.ToJsonString());
                    }
                }
    }
}
