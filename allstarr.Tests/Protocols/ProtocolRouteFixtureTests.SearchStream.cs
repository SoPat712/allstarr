using System.Net;
using System.Text.Json.Nodes;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using allstarr.Models.Subsonic;
using allstarr.Services.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task ClientApiV2_SearchAcceptsASingleLetterLabelsSourcesJoinsProvenCopiesAndTerminates()
    {
        var batches = new List<(string, SearchResult)>
        {
            ("deezer", new SearchResult
            {
                Songs = [new Song { Id = "ext-deezer-song-one", ExternalProvider = "deezer", ExternalId = "one",
                    Title = "Visible", Artist = "Artist", Album = "Release", Duration = 200 }],
                Albums = [new Album { Id = "ext-deezer-album-owned", Title = "Owned", Artist = "Artist" }],
                Artists = [new Artist { Id = "ext-deezer-artist-owned", Name = "Owned artist" }]
            }),
            ("qobuz", new SearchResult
            {
                Songs = [new Song { Id = "ext-qobuz-song-two", ExternalProvider = "qobuz", ExternalId = "two",
                    Title = "Visible", Artist = "Artist", Album = "Release", Duration = 200 }]
            })
        };
        const string library = """{"Items":[{"Id":"native-album","Type":"MusicAlbum","Name":"Owned","AlbumArtist":"Artist","Artists":["Artist"]},{"Id":"native-artist","Type":"MusicArtist","Name":"Owned artist"}]}""";

        var lines = await ReadSearchStreamLinesAsync(new(), [], "a", 20, nativeItemsJson: library, batches: batches, late: ["slow"]);

        var final = lines[^1];
        Assert.True(final["done"]!.GetValue<bool>());
        Assert.Equal("slow", Assert.Single(final["late"]!.AsArray())!.GetValue<string>());
        // Qobuz's copy of the same song is no row of its own: it joins Deezer's, which lists both.
        var song = Assert.Single(final["sections"]!["songs"]!.AsArray())!;
        Assert.Equal(V2Ids.TrackSource("ext-deezer-song-one"), song["id"]!.GetValue<string>());
        Assert.Equal("track", song["kind"]!.GetValue<string>());
        Assert.Equal(SearchRelevanceRanker.ScoreSong("a", "Visible", "Artist", "Release", durationSeconds: 200),
            song["score"]!.GetValue<double>());
        Assert.Equal([("deezer", V2Ids.TrackSource("ext-deezer-song-one")), ("qobuz", V2Ids.TrackSource("ext-qobuz-song-two"))],
            song["alsoOn"]!.AsArray().Select(part => (part!["source"]!.GetValue<string>(), part["id"]!.GetValue<string>())));
        // The library's album names Deezer's copy of it, and its same-named artist doesn't hide Deezer's; every hit names its source.
        var albums = final["sections"]!["albums"]!.AsArray();
        var artists = final["sections"]!["artists"]!.AsArray();
        var album = Assert.Single(albums)!;
        Assert.Equal(V2Ids.Album("native-album"), album["id"]!.GetValue<string>());
        Assert.Equal([V2Ids.Album("native-album"), V2Ids.Album("ext-deezer-album-owned")],
            album["alsoOn"]!.AsArray().Select(part => part!["id"]!.GetValue<string>()));
        Assert.Contains(artists, hit => hit!["id"]!.GetValue<string>() == V2Ids.Artist("native-artist"));
        var deezer = new[]
        {
            song,
            album["alsoOn"]![1]!,
            Assert.Single(artists, hit => hit!["id"]!.GetValue<string>() == V2Ids.Artist("ext-deezer-artist-owned"))!
        };
        Assert.All(deezer, hit => Assert.Equal("deezer", hit["source"]!.GetValue<string>()));
        Assert.All(deezer, hit => Assert.False(string.IsNullOrWhiteSpace(hit["sourceName"]!.GetValue<string>())));
    }

    [Fact]
    public async Task ClientApiV2_SearchScoresAndStablyRanksEveryKindTogether()
    {
        const string query = "say now";
        var songs = new[] { "Brick By Brick", "Supermarket", "Met my match" }.Select((title, index) => new Song
        {
            Id = $"ext-deezer-song-{index}",
            ExternalProvider = "deezer",
            ExternalId = index.ToString(),
            Title = title,
            Artist = "Say Now",
            Duration = 200
        }).ToList();
        var album = new Album { Id = "ext-deezer-album-release", Title = "Release", Artist = "Say Now" };
        var artists = new[] { "Now", "Say When", "Say Now" }.Select((name, index) =>
            new Artist { Id = $"ext-deezer-artist-{index}", Name = name }).ToList();
        var playlist = new ExternalPlaylist { Id = "ext-deezer-playlist-list", Name = "Say Now", CuratorName = "Curator", Provider = "deezer" };

        var lines = await ReadSearchStreamLinesAsync(new() { Songs = songs, Albums = [album], Artists = artists }, [playlist], query, 20);

        var rows = lines[^1]["items"]!.AsArray().Select(row => row!).ToArray();
        Assert.Equal(8, rows.Length);
        var scores = rows.Select(row => row["score"]!.GetValue<double>()).ToArray();
        Assert.Equal(scores.OrderDescending(), scores);
        Assert.All(rows, row => Assert.True(row["score"] is JsonValue value && value.TryGetValue<double>(out _)));
        double Score(string id) => rows.Single(row => row["id"]!.GetValue<string>() == id)["score"]!.GetValue<double>();
        foreach (var song in songs)
            Assert.Equal(SearchRelevanceRanker.ScoreSong(query, song), Score(V2Ids.TrackSource(song.Id)));
        Assert.Equal(SearchRelevanceRanker.ScoreAlbum(query, album), Score(V2Ids.Album(album.Id)));
        Assert.Equal(SearchRelevanceRanker.Score(query, playlist.Name, playlist.CuratorName), Score(V2Ids.Playlist(playlist.Id)));
        foreach (var artist in artists)
            Assert.Equal(SearchRelevanceRanker.Score(query, artist.Name), Score(V2Ids.Artist(artist.Id)));
        Assert.Equal(songs.Select(song => V2Ids.TrackSource(song.Id)), rows.Where(row => row["kind"]!.GetValue<string>() == "track")
            .Select(row => row["id"]!.GetValue<string>()));
        var lastSong = Array.FindLastIndex(rows, row => row["kind"]!.GetValue<string>() == "track");
        Assert.All(artists.Take(2), artist => Assert.True(lastSong < Array.FindIndex(rows,
            row => row["id"]!.GetValue<string>() == V2Ids.Artist(artist.Id))));
    }

    [Fact]
    public async Task ClientApiV2_SearchCapsEachKindIncludingPlaylists()
    {
        var result = new SearchResult
        {
            Songs = Enumerable.Range(0, 4).Select(index => new Song
            {
                Id = $"ext-deezer-song-{index}",
                ExternalProvider = "deezer",
                ExternalId = index.ToString(),
                Title = $"Track {index}",
                Artist = "Artist",
                Duration = 200
            }).ToList(),
            Albums = Enumerable.Range(0, 4).Select(index => new Album
            { Id = $"ext-deezer-album-{index}", Title = $"Album {index}", Artist = "Artist" }).ToList(),
            Artists = Enumerable.Range(0, 4).Select(index => new Artist
            { Id = $"ext-deezer-artist-{index}", Name = $"Artist {index}" }).ToList()
        };
        var playlists = Enumerable.Range(0, 4).Select(index => new ExternalPlaylist
        { Id = $"ext-deezer-playlist-{index}", Name = $"Playlist {index}", Provider = "deezer" }).ToArray();

        var lines = await ReadSearchStreamLinesAsync(result, playlists, "a", 2);

        var final = lines[^1];
        var rows = final["sections"]!.AsObject().SelectMany(section => section.Value!.AsArray()).OfType<JsonNode>().ToArray();
        Assert.Equal(8, rows.Length);
        foreach (var kind in new[] { "track", "album", "artist", "playlist" })
            Assert.Equal(2, rows.Count(row => row["kind"]!.GetValue<string>() == kind));
        Assert.All(final["sections"]!["playlists"]!.AsArray(), row => Assert.NotNull(row!["playlist"]));
        Assert.True(final["items"]!.AsArray().Count <= 2);
    }

    [Fact]
    public async Task ClientApiV2_SearchUsesCompleteSectionsAndAnExactArtistTop()
    {
        var artist = new Artist { Id = "ext-deezer-artist-exact", Name = "Say Now" };
        var id = V2Ids.Artist(artist.Id);
        var lines = await ReadSearchStreamLinesAsync(new() { Artists = [artist] }, [], "say now", 20);
        Assert.NotEmpty(lines);
        Assert.Equal(Enumerable.Range(1, lines.Length), lines.Select(line => line["revision"]!.GetValue<int>()));
        Assert.All(lines, line => Assert.NotNull(line["items"]));
        Assert.All(lines.Where(line => line["top"] != null), line =>
        {
            Assert.Equal(id, Assert.Single(line["items"]!.AsArray())!["id"]!.GetValue<string>());
            Assert.Equal("deezer", Assert.Single(line["providers"]!.AsArray())!.GetValue<string>());
            Assert.Equal(id, line["top"]!["id"]!.GetValue<string>());
            Assert.Equal(id, Assert.Single(line["sections"]!["artists"]!.AsArray())!["id"]!.GetValue<string>());
        });
        Assert.Equal(id, lines[^1]["top"]!["id"]!.GetValue<string>());
        Assert.True(lines[^1]["done"]!.GetValue<bool>());
        Assert.Empty(lines[^1]["late"]!.AsArray());
    }

    [Fact]
    public async Task ClientApiV2_SearchListsASongLinkedServiceArtistOnTheLibraryArtist()
    {
        var libraryItemsJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            Items = new object[] { new { Id = "lib-artist-juice", Name = "Juice WRLD", Type = "MusicArtist" } }
        });
        var result = new SearchResult
        {
            Artists =
            [
                new Artist { Id = "ext-deezer-artist-same", Name = "Juice WRLD", ExternalProvider = "deezer", ExternalId = "same" },
                new Artist { Id = "ext-deezer-artist-999", Name = "Juice WRLD 999", ExternalProvider = "deezer", ExternalId = "999" },
                new Artist { Id = "ext-deezer-artist-namesake", Name = "Juice WRLD", ExternalProvider = "deezer", ExternalId = "namesake" }
            ]
        };
        var links = new Mock<ILibraryArtistLinks>();
        links.Setup(item => item.ReadSavedAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, IReadOnlyList<LibraryArtistLink>> { ["Juice WRLD"] = [new("deezer", "same")] });

        var lines = await ReadSearchStreamLinesAsync(result, [], "juice wrld", 20, nativeItemsJson: libraryItemsJson,
            artistLinks: links.Object);

        var final = lines[^1];
        var artists = final["sections"]!["artists"]!.AsArray();
        // Matched songs prove Deezer's Juice WRLD is the library's, so it rides on the library artist instead of its own hit.
        Assert.DoesNotContain(artists, item => item!["id"]!.GetValue<string>() == V2Ids.Artist("ext-deezer-artist-same"));
        Assert.DoesNotContain(final["items"]!.AsArray(), item => item!["id"]!.GetValue<string>() == V2Ids.Artist("ext-deezer-artist-same"));
        var library = Assert.Single(artists, item => item!["id"]!.GetValue<string>() == V2Ids.Artist("lib-artist-juice"))!;
        // One combined hit: labelled Allstarr, with the library artist and then the service in alsoOn.
        Assert.Equal("allstarr", library["source"]!.GetValue<string>());
        var parts = library["artist"]!["alsoOn"]!.AsArray();
        Assert.Equal(2, parts.Count);
        Assert.Equal("jellyfin", parts[0]!["source"]!.GetValue<string>());
        Assert.Equal(V2Ids.Artist("lib-artist-juice"), parts[0]!["id"]!.GetValue<string>());
        var alsoOn = parts[1]!;
        Assert.Equal("deezer", alsoOn["source"]!.GetValue<string>());
        Assert.Equal(V2Ids.Artist("ext-deezer-artist-same"), alsoOn["id"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(alsoOn["sourceName"]!.GetValue<string>()));
        Assert.Contains(artists, item => item!["id"]!.GetValue<string>() == V2Ids.Artist("ext-deezer-artist-999"));
        // Another act of the same name that nothing ties stays in the results: the tied one never stands for it.
        var namesake = Assert.Single(artists, item => item!["id"]!.GetValue<string>() == V2Ids.Artist("ext-deezer-artist-namesake"))!;
        Assert.Equal(V2Ids.Artist("lib-artist-juice"), Assert.Single(namesake["artist"]!["namesakes"]!.AsArray())!["id"]!.GetValue<string>());
        links.Verify(item => item.RequestAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ClientApiV2_SearchNamesTheLibraryArtistAnUnlinkedServiceArtistSharesANameWith()
    {
        var libraryItemsJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            Items = new object[] { new { Id = "lib-artist-saynow", Name = "say now", Type = "MusicArtist" } }
        });
        var result = new SearchResult
        {
            Artists =
            [
                new Artist { Id = "ext-deezer-artist-saynow", Name = "Say Now", ExternalProvider = "deezer", ExternalId = "saynow" },
                new Artist { Id = "ext-deezer-artist-other", Name = "Say Now See", ExternalProvider = "deezer", ExternalId = "other" }
            ]
        };

        var lines = await ReadSearchStreamLinesAsync(result, [], "say now", 20, nativeItemsJson: libraryItemsJson);

        var artists = lines[^1]["sections"]!["artists"]!.AsArray().Select(item => item!).ToArray();
        JsonArray Namesakes(string id) => artists.Single(item => item["id"]!.GetValue<string>() == V2Ids.Artist(id))["artist"]!["namesakes"]!.AsArray();
        // No songs tie them yet, so both stay and the service hit names the library artist an app can offer "Same artist?" for.
        var namesake = Assert.Single(Namesakes("ext-deezer-artist-saynow"))!;
        Assert.Equal(V2Ids.Artist("lib-artist-saynow"), namesake["id"]!.GetValue<string>());
        Assert.Equal("say now", namesake["name"]!.GetValue<string>());
        Assert.Empty(Namesakes("ext-deezer-artist-other"));
        Assert.Empty(Namesakes("lib-artist-saynow"));
    }

    [Fact]
    public async Task ClientApiV2_SearchShowsOneStreamingArtistPerNameLabelledAllstarr()
    {
        Artist SayNow(string provider, string id = "saynow") => new()
        {
            Id = $"ext-{provider}-artist-{id}",
            Name = "Say Now",
            ExternalProvider = provider,
            ExternalId = id
        };
        var batches = new List<(string, SearchResult)>
        {
            ("deezer", new SearchResult { Artists = [SayNow("deezer")] }),
            // Apple has two same-named accounts; an app gets one Apple entry, not two.
            ("applemusic", new SearchResult { Artists = [SayNow("applemusic"), SayNow("applemusic", "reupload")] }),
            ("qobuz", new SearchResult { Artists = [SayNow("qobuz")] })
        };

        var lines = await ReadSearchStreamLinesAsync(new(), [], "say now", 20, batches: batches);

        var row = Assert.Single(lines[^1]["sections"]!["artists"]!.AsArray())!;
        Assert.Equal(V2Ids.Artist("ext-deezer-artist-saynow"), row["id"]!.GetValue<string>());
        Assert.Equal("allstarr", row["source"]!.GetValue<string>());
        Assert.Equal("Allstarr", row["sourceName"]!.GetValue<string>());
        Assert.Equal([("deezer", V2Ids.Artist("ext-deezer-artist-saynow")), ("applemusic", V2Ids.Artist("ext-applemusic-artist-saynow")),
                ("qobuz", V2Ids.Artist("ext-qobuz-artist-saynow"))],
            row["artist"]!["alsoOn"]!.AsArray().Select(part => (part!["source"]!.GetValue<string>(), part["id"]!.GetValue<string>())));
    }

    [Fact]
    public async Task ClientApiV2_SearchOmittedLimitDefaultsToForty()
    {
        var lines = await ReadSearchStreamLinesAsync(new(), [], "a", 40, omitLimit: true);
        Assert.NotEmpty(lines);
        Assert.True(lines[^1]["done"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ClientApiV2_SearchIncludesLibraryArtistTopSongsAndAlbums()
    {
        const string query = "juice wrld";
        var libraryArtist = new { Id = "lib-artist-juice", Name = "Juice WRLD", Type = "MusicArtist" };
        var libraryAlbum = new { Id = "lib-album-goodbye", Name = "Goodbye & Good Riddance", AlbumArtist = "Juice WRLD", Artists = new[] { "Juice WRLD" }, Type = "MusicAlbum" };
        var librarySong = new { Id = "lib-song-lucid", Name = "Lucid Dreams", Artist = "Juice WRLD", Album = "Goodbye & Good Riddance", RunTimeTicks = 2390000000L, Type = "Audio" };
        var libraryItemsJson = System.Text.Json.JsonSerializer.Serialize(new { Items = new object[] { libraryArtist, libraryAlbum, librarySong } });

        var lookalikes = new SearchResult
        {
            Artists =
            [
                new Artist { Id = "ext-deezer-artist-same", Name = "Juice WRLD" },
                new Artist { Id = "ext-deezer-artist-baby", Name = "BABY juice WRLD [A]" },
                new Artist { Id = "ext-deezer-artist-999", Name = "Juice WRLD 999" },
                new Artist { Id = "ext-deezer-artist-type", Name = "Juice WRLD Type Beat" },
                new Artist { Id = "ext-deezer-artist-dj", Name = "DJ Juice Wrld" }
            ],
            Albums =
            [
                new Album { Id = "ext-deezer-album-tribute", Title = "Juice WRLD Tribute", Artist = "Tribute Band" }
            ],
            Songs =
            [
                new Song { Id = "ext-deezer-song-tribute", ExternalProvider = "deezer", ExternalId = "tribute",
                    Title = "Juice WRLD Tribute Song", Artist = "Tribute Band", Duration = 200 }
            ]
        };

        var lines = await ReadSearchStreamLinesAsync(lookalikes, [], query, 20, nativeItemsJson: libraryItemsJson);
        Assert.NotEmpty(lines);
        var final = lines[^1];
        Assert.True(final["done"]!.GetValue<bool>());

        Assert.Equal(V2Ids.Artist("lib-artist-juice"), final["top"]!["id"]!.GetValue<string>());
        Assert.Equal(100, final["top"]!["score"]!.GetValue<double>());

        var artistsSection = final["sections"]!["artists"]!.AsArray();
        Assert.Equal(V2Ids.Artist("lib-artist-juice"), artistsSection[0]!["id"]!.GetValue<string>());
        Assert.True(artistsSection.Count > 1);
        // A service artist with the library artist's name is its own hit, labelled with where it came from.
        var sameName = Assert.Single(artistsSection, item => item!["id"]!.GetValue<string>() == V2Ids.Artist("ext-deezer-artist-same"))!;
        Assert.Equal("deezer", sameName["source"]!.GetValue<string>());
        Assert.Equal("jellyfin", artistsSection[0]!["source"]!.GetValue<string>());
        Assert.Equal("Jellyfin", artistsSection[0]!["sourceName"]!.GetValue<string>());
        Assert.All(final["items"]!.AsArray(), item => Assert.False(string.IsNullOrWhiteSpace(item!["sourceName"]?.GetValue<string>())));

        var albumsSection = final["sections"]!["albums"]!.AsArray();
        Assert.Contains(albumsSection, item => item!["id"]!.GetValue<string>() == V2Ids.Album("lib-album-goodbye"));

        static bool IsLibrarySong(JsonNode? item) => item!["track"]?["libraryItemId"]?.GetValue<string>() == "lib-song-lucid";
        Assert.Contains(final["sections"]!["songs"]!.AsArray(), item => IsLibrarySong(item));

        var items = final["items"]!.AsArray();
        Assert.Contains(items, item => item!["id"]!.GetValue<string>() == V2Ids.Artist("lib-artist-juice"));
        Assert.Contains(items, item => item!["id"]!.GetValue<string>() == V2Ids.Album("lib-album-goodbye"));
        Assert.Contains(items, item => IsLibrarySong(item));
        var scores = items.Select(item => item!["score"]!.GetValue<double>()).ToArray();
        // Answers that come in together are sorted by score. When one is later (a busy computer), a row already listed
        // keeps its place unless the newcomer beats it by five points.
        if (lines.Length == 1) Assert.Equal(scores.OrderDescending(), scores);
        else Assert.All(Enumerable.Range(1, scores.Length - 1), index => Assert.True(scores[index] - scores[..index].Min() <= 5));
    }

    [Fact]
    public async Task ClientApiV2_SearchSlowLibraryDoesNotDelayFirstExternalSnapshot()
    {
        var releaseLibrary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var lookalikes = new SearchResult
        {
            Artists = [new Artist { Id = "ext-deezer-artist-fast", Name = "Fast External" }]
        };

        var gateway = V2BatchGateway();
        gateway.Setup(item => item.GetProviderOrder(It.IsAny<allstarr.Providers.Contracts.ProviderCapabilityKind>()))
            .Returns(["deezer", "qobuz"]);
        gateway.Setup(item => item.StreamSearchAsync(It.IsAny<ProtocolExecutionContext>(), "fast", 20, true, true, true, true,
                It.IsAny<Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProtocolExecutionContext _, string _, int _, bool _, bool _, bool _, bool _,
                Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task> write, CancellationToken token) =>
            {
                await write("deezer", lookalikes, [], token);
                await write("qobuz", new SearchResult(), [], token);
                return (IReadOnlyList<string>)[];
            });

        using var factory = SearchV2Factory(gateway, _ =>
        {
            try { releaseLibrary.Task.Wait(TimeSpan.FromSeconds(5)); }
            catch (Exception) { }
            return Json(200, """{"Items":[{"Id":"lib-artist-slow","Name":"Fast External","Type":"MusicArtist"}]}""");
        });

        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");

        using var response = await client.GetAsync("/allstarr/v1/search?q=fast&limit=20", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var stream = await response.Content.ReadAsStreamAsync();
        using var reader = new System.IO.StreamReader(stream);

        var firstLine = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(firstLine);
        var firstSnapshot = JsonNode.Parse(firstLine)!;
        Assert.Equal(1, firstSnapshot["revision"]!.GetValue<int>());
        Assert.False(firstSnapshot["done"]!.GetValue<bool>());
        Assert.Equal(V2Ids.Artist("ext-deezer-artist-fast"), firstSnapshot["top"]!["id"]!.GetValue<string>());

        releaseLibrary.TrySetResult();

        var secondLine = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(secondLine);
        var secondSnapshot = JsonNode.Parse(secondLine)!;
        Assert.Equal(2, secondSnapshot["revision"]!.GetValue<int>());
        Assert.Equal(V2Ids.Artist("lib-artist-slow"), secondSnapshot["top"]!["id"]!.GetValue<string>());
        Assert.True(secondSnapshot["done"]!.GetValue<bool>());
    }

    private static async Task<JsonNode[]> ReadSearchStreamLinesAsync(SearchResult result,
        IReadOnlyList<ExternalPlaylist> playlists, string query, int limit, bool omitLimit = false,
        string? nativeItemsJson = null, ILibraryArtistLinks? artistLinks = null,
        IReadOnlyList<(string Provider, SearchResult Result)>? batches = null, IReadOnlyList<string>? late = null)
    {
        var gateway = V2BatchGateway();
        gateway.Setup(item => item.StreamSearchAsync(It.IsAny<ProtocolExecutionContext>(), query, limit, true, true, true, true,
                It.IsAny<Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProtocolExecutionContext _, string _, int _, bool _, bool _, bool _, bool _,
                Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task> write, CancellationToken token) =>
            {
                foreach (var (provider, batch) in batches ?? [("deezer", result)])
                    await write(provider, batch, provider == "deezer" ? playlists : [], token);
                return late ?? (IReadOnlyList<string>)[];
            });
        using var factory = SearchV2Factory(gateway, _ => Json(200, nativeItemsJson ?? """{"Items":[]}"""), services =>
        {
            if (artistLinks == null) return;
            services.RemoveAll<ILibraryArtistLinks>();
            services.AddSingleton(artistLinks);
        });
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        using var response = await client.GetAsync($"/allstarr/v1/search?q={Uri.EscapeDataString(query)}" +
            (omitLimit ? "" : $"&limit={limit}"));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        Assert.Equal("application/x-ndjson", response.Content.Headers.ContentType!.MediaType);
        gateway.Verify(item => item.StreamSearchAsync(It.IsAny<ProtocolExecutionContext>(), query, limit, true, true, true, true,
            It.IsAny<Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task>>(), It.IsAny<CancellationToken>()), Times.Once);
        return SearchV2Lines(text);
    }
}
