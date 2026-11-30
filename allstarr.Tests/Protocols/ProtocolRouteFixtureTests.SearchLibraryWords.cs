using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Core.Identity;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using allstarr.Models.Subsonic;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    // Library songs have the media server's own 32-character ids.
    private const string WordsLibVertigo = "a1000000000000000000000000000001";
    private const string WordsLibShh = "a1000000000000000000000000000002";
    private const string WordsLibKamakazi = "a1000000000000000000000000000003";
    private const string WordsLibBlueberry = "a1000000000000000000000000000004";
    private const string WordsLibStuck = "a1000000000000000000000000000005";
    private const string WordsLibMona = "a1000000000000000000000000000006";
    private const string WordsKidsVertigo = "b1000000000000000000000000000001";
    private const string WordsGoneVertigo = "a1000000000000000000000000000007";

    private sealed record WordsLibrarySong(string Id, string Library, string Title, string Artist, string Album, long Milliseconds,
        string? Isrc = null, bool Gone = false);

    // The listener's own files. The media server's search only matches part of one field, as Jellyfin's does.
    private static readonly WordsLibrarySong[] WordsLibrary =
    [
        new(WordsLibVertigo, "music", "Vertigo", "Griff", "Vertigo", 179_757),
        new(WordsLibShh, "music", "SHH…DON’T SAY IT", "FLETCHER", "Girl Of My Dreams", 171_000),
        new(WordsLibKamakazi, "music", "Kamakazi", "Lil Mosey", "Northsbest", 139_200),
        new(WordsLibBlueberry, "music", "Blueberry Faygo", "Lil Mosey", "Certified Hitmaker", 162_000, "USUM72000101"),
        new(WordsLibStuck, "music", "Stuck in a Dream", "Lil Mosey", "Certified Hitmaker", 190_000, "USUM71900102"),
        new(WordsLibMona, "music", "Mona Lisa", "Dominic Fike", "Spider-Verse", 136_000, "USUM72300103")
    ];

    private static readonly WordsLibrarySong[] WordsOtherLibraries =
    [
        new(WordsKidsVertigo, "kids", "Vertigo Lullaby", "Griff", "Bedtime", 150_000),
        new(WordsGoneVertigo, "music", "Vertigo Acoustic", "Griff", "Vertigo", 181_000, Gone: true)
    ];

    // These fixtures turn Deezer, Qobuz, Apple Music and Spotify off, and a source that is off never gives way to a library
    // copy, so the service songs come from one that is on.
    private static Song WordsServiceSong(string id, string title, string artist, int seconds, string? isrc = null) => new()
    {
        Id = "ext-squidwtf-song-" + id,
        Title = title,
        Artist = artist,
        Album = title,
        Duration = seconds,
        Isrc = isrc,
        ExternalProvider = "squidwtf",
        ExternalId = id
    };

    // What the services answer, in their order: the same song as a library file comes first in three of them.
    private static List<Song> WordsServiceSongs(string query) => query switch
    {
        "vertigo griff" =>
        [
            WordsServiceSong("vertigo", "Vertigo", "Griff", 180),
            WordsServiceSong("vertigo-2", "Vertigo", "Khalid", 201),
            WordsServiceSong("vertigo-3", "Vertigo", "Snoh Aalegra", 244)
        ],
        "shh don't say it" =>
        [
            WordsServiceSong("dont-say-it", "Don't Say It", "Arlo Day", 190),
            WordsServiceSong("shh", "Shh", "Nightly", 175),
            WordsServiceSong("say-it", "Say It", "Flume", 262)
        ],
        "kamikaze lil mosey" =>
        [
            WordsServiceSong("kamikaze", "Kamikaze", "Lil Mosey", 139),
            WordsServiceSong("blueberry", "Blueberry Faygo", "Lil Mosey", 162, "USUM72000101"),
            WordsServiceSong("stuck", "Stuck in a Dream", "Lil Mosey", 190, "USUM71900102")
        ],
        "mona lisa dominic fike" =>
        [
            WordsServiceSong("mona", "Mona Lisa", "Dominic Fike", 136, "USUM72300103"),
            WordsServiceSong("mona-2", "Mona Lisa", "Lil Wayne", 324)
        ],
        _ => [WordsServiceSong("other", "Something Else", "Somebody", 200)]
    };

    [Fact]
    public async Task Search_FindsTheListenersOwnSongByTitleAndArtistWordsInAnySpellingAndPutsItAheadOfTheServiceCopy()
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<int>(), It.IsAny<string?>()))
            .ReturnsAsync((ProtocolExecutionContext _, string query, int songs, int _, int _, string? _) =>
                new SearchResult { Songs = songs > 0 ? WordsServiceSongs(query) : [] });
        gateway.Setup(item => item.SearchPlaylistsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync([]);
        var fetched = new ConcurrentQueue<string>();
        var songs = WordsLibrary;
        using var factory = ClientApiFactory(request => WordsJellyfin(request, songs, fetched), services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        });
        using var client = CreateClientApiClient(factory);
        await SeedWordsLibraryAsync(factory, songs);
        // Allstarr builds the index of the library's words at start-up; here the first search's own-copy check does it.
        await WordsSearchAsync(client, "something else");

        // A misspelled library title is not guessed: the service's "Kamikaze" stays, and "Kamakazi" is not listed.
        var kamikaze = await WordsSearchAsync(client, "kamikaze lil mosey");
        Assert.Contains("ext-squidwtf-song-kamikaze", kamikaze);
        Assert.DoesNotContain(WordsLibKamakazi, kamikaze);
        Assert.Contains(WordsLibBlueberry, kamikaze);
        Assert.Contains(WordsLibStuck, kamikaze);
        Assert.DoesNotContain("ext-squidwtf-song-blueberry", kamikaze);

        var mona = await WordsSearchAsync(client, "mona lisa dominic fike");
        Assert.Equal(WordsLibMona, mona[0]);
        Assert.DoesNotContain("ext-squidwtf-song-mona", mona);
        Assert.Contains("ext-squidwtf-song-mona-2", mona);

        var shh = await WordsSearchAsync(client, "shh don't say it");
        Assert.Equal(WordsLibShh, shh[0]);
        Assert.Equal(["ext-squidwtf-song-dont-say-it", "ext-squidwtf-song-say-it", "ext-squidwtf-song-shh"],
            shh.Where(id => id.StartsWith("ext-", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray());

        var vertigo = await WordsSearchAsync(client, "vertigo griff");
        Assert.Equal(WordsLibVertigo, vertigo[0]);
        // The service copy of the same song (same title, main artist and length) gives way to the listener's own, as an
        // identifier-matched one does.
        Assert.DoesNotContain("ext-squidwtf-song-vertigo", vertigo);
        Assert.Contains("ext-squidwtf-song-vertigo-2", vertigo);

        // Library songs found by their words are read from the media server in one batch per search. ("SHH…DON’T SAY IT"
        // is found by asking the media server again with the library's own spelling instead.)
        Assert.Contains(fetched, ids => ids.Split(',').Contains(WordsLibMona));
    }

    [Fact]
    public async Task Search_LibrarySongsFoundByTheirWordsFollowTheChosenLibrariesAndLeaveOutSongsGoneFromTheMediaServer()
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<int>(), It.IsAny<string?>()))
            .ReturnsAsync((ProtocolExecutionContext _, string query, int songs, int _, int _, string? _) =>
                new SearchResult { Songs = songs > 0 ? WordsServiceSongs(query) : [] });
        gateway.Setup(item => item.SearchPlaylistsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync([]);
        var fetched = new ConcurrentQueue<string>();
        var songs = WordsLibrary.Concat(WordsOtherLibraries).ToArray();
        using var factory = ClientApiFactory(request => WordsJellyfin(request, songs, fetched), services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        });
        using var client = CreateClientApiClient(factory);
        await SeedWordsLibraryAsync(factory, songs);
        await WordsSearchAsync(client, "something else");

        var all = await WordsSearchAsync(client, "vertigo griff");
        Assert.Contains(WordsLibVertigo, all);
        Assert.Contains(WordsKidsVertigo, all);
        Assert.DoesNotContain(WordsGoneVertigo, all);

        using (var choose = new HttpRequestMessage(HttpMethod.Patch, "/allstarr/v2/me/preferences"))
        {
            choose.Content = JsonContent.Create(new { libraries = new { selected = new[] { "music" } } });
            choose.Headers.Authorization = new("Bearer", "listener-token");
            using var chosen = await client.SendAsync(choose);
            Assert.True(chosen.IsSuccessStatusCode, await chosen.Content.ReadAsStringAsync());
        }
        fetched.Clear();
        var narrowed = await WordsSearchAsync(client, "vertigo griff");
        Assert.Equal(WordsLibVertigo, narrowed[0]);
        Assert.DoesNotContain(WordsKidsVertigo, narrowed);
        Assert.DoesNotContain(fetched, ids => ids.Contains(WordsKidsVertigo, StringComparison.Ordinal));
        Assert.DoesNotContain(fetched, ids => ids.Contains(WordsGoneVertigo, StringComparison.Ordinal));
    }

    [Fact]
    public async Task SearchStream_ClientApiFindsTheListenersOwnSongByTitleAndArtistWordsInAnySpelling()
    {
        var gateway = SearchV2Gateway();
        gateway.Setup(item => item.StreamSearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProtocolExecutionContext _, string query, int _, bool songs, bool _, bool _, bool _,
                Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task> write, CancellationToken token) =>
            {
                await write("deezer", new() { Songs = songs ? WordsServiceSongs(query) : [] }, [], token);
                await write("qobuz", new(), [], token);
                return (IReadOnlyList<string>)[];
            });
        var fetched = new ConcurrentQueue<string>();
        var library = WordsLibrary;
        using var factory = ClientDetailsFactory(request => WordsJellyfin(request, library, fetched), services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        });
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        await SeedWordsLibraryAsync(factory, library);
        async Task<JsonNode[]> SongsAsync(string query)
        {
            using var response = await client.GetAsync("/allstarr/v2/search?types=songs&q=" + Uri.EscapeDataString(query));
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, text);
            return SearchV2Lines(text)[^1]["sections"]!["songs"]!.AsArray().Select(hit => hit!["track"]!).ToArray();
        }
        await SongsAsync("something else");

        var vertigo = (await SongsAsync("vertigo griff"))[0];
        Assert.Equal("Vertigo", vertigo["title"]!.GetValue<string>());
        Assert.False(vertigo["isExternal"]!.GetValue<bool>());
        var shh = (await SongsAsync("shh don't say it"))[0];
        Assert.Equal("SHH…DON’T SAY IT", shh["title"]!.GetValue<string>());
        Assert.False(shh["isExternal"]!.GetValue<bool>());
    }

    private static async Task<string[]> WordsSearchAsync(HttpClient client, string query)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "/Users/listener/Items?SearchTerm=" + Uri.EscapeDataString(query) + "&IncludeItemTypes=Audio&Recursive=true&Limit=20");
        request.Headers.Add("X-Emby-Token", "listener-token");
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("Items").EnumerateArray().Select(item => item.GetProperty("Id").GetString()!).ToArray();
    }

    private static HttpResponseMessage WordsJellyfin(HttpRequestMessage request, IReadOnlyList<WordsLibrarySong> songs,
        ConcurrentQueue<string> fetched)
    {
        switch (request.RequestUri!.AbsolutePath)
        {
            case "/Users/Me": return Json(200, """{"Id":"listener"}""");
            case "/System/Info/Public": return Json(200, """{"Id":"native-server"}""");
            case "/UserViews":
                return Json(200, """{"Items":[{"Id":"music","Name":"Music","CollectionType":"music"},{"Id":"kids","Name":"Kids","CollectionType":"music"}]}""");
        }
        var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
        IEnumerable<WordsLibrarySong> found = [];
        if (query.TryGetValue("Ids", out var ids))
        {
            fetched.Enqueue(ids.ToString());
            var wanted = ids.ToString().Split(',');
            found = songs.Where(song => wanted.Contains(song.Id));
        }
        else if (query.TryGetValue("SearchTerm", out var term) && request.RequestUri.AbsolutePath.EndsWith("/Items", StringComparison.Ordinal))
        {
            var library = query.TryGetValue("ParentId", out var parent) ? parent.ToString() : null;
            found = songs.Where(song => !song.Gone && (library == null || song.Library == library) &&
                song.Title.Contains(term.ToString(), StringComparison.OrdinalIgnoreCase));
        }
        var items = found.Select(song => new Dictionary<string, object?>
        {
            ["Id"] = song.Id,
            ["Type"] = "Audio",
            ["Name"] = song.Title,
            ["Artists"] = new[] { song.Artist },
            ["AlbumArtist"] = song.Artist,
            ["Album"] = song.Album,
            ["RunTimeTicks"] = song.Milliseconds * TimeSpan.TicksPerMillisecond
        }).ToArray();
        return Json(200, JsonSerializer.Serialize(new { Items = items, TotalRecordCount = items.Length, StartIndex = 0 }));
    }

    private static async Task SeedWordsLibraryAsync(ProtocolFactory factory, IEnumerable<WordsLibrarySong> songs)
    {
        var owner = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener", "listener")))!.UserId;
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync();
        foreach (var song in songs)
            db.LibraryTracks.Add(new()
            {
                Id = Guid.NewGuid(),
                OwnerUserId = owner,
                Protocol = "jellyfin",
                BackendInstanceId = "primary",
                BackendLibraryId = song.Library,
                BackendItemId = song.Id,
                FilePath = "/music/" + song.Id + ".flac",
                Title = song.Title,
                Artist = song.Artist,
                Album = song.Album,
                AlbumArtist = song.Artist,
                DurationMilliseconds = song.Milliseconds,
                Isrc = song.Isrc,
                IndexedAt = song.Gone ? LibraryTrackRecord.Gone : DateTimeOffset.UtcNow,
                SourceModifiedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
        await db.SaveChangesAsync();
    }
}
