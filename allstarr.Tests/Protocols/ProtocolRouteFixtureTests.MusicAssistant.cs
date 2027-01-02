using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;

namespace allstarr.Tests;

// Replays the requests Music Assistant's Jellyfin provider (through aiojellyfin 0.14) and OpenSubsonic provider (through
// py-opensonic 11) send in normal use, and checks the fields their parsers index directly are still present. A missing
// field there is a KeyError or a failed decode in Music Assistant, so each list below is "must not disappear".
public sealed partial class ProtocolRouteFixtureTests
{
    private const string MusicAssistantAuthorization =
        "MediaBrowser Client=\"Music Assistant\", Device=\"ma-host\", DeviceId=\"0f4c2a\", Version=\"2.6.0\", Token=\"fixture-key\"";

    private const string MusicAssistantTrack =
        """{"Id":"native-track","Name":"Oblivion","Type":"Audio","MediaType":"Audio","ImageTags":{"Primary":"tag"},"CanDownload":true,"ArtistItems":[{"Id":"native-artist","Name":"Grimes"}],"AlbumId":"native-album","Album":"Visions","ProviderIds":{"MusicBrainzTrack":"fixture-mbid"},"RunTimeTicks":2510000000,"IndexNumber":3,"ParentIndexNumber":1,"MediaSources":[{"Id":"native-track","Container":"flac"}],"MediaStreams":[{"Type":"Audio","Codec":"flac","Channels":2,"SampleRate":44100,"BitDepth":16}],"UserData":{"IsFavorite":false}}""";
    private const string MusicAssistantAlbum =
        """{"Id":"native-album","Name":"Visions","Type":"MusicAlbum","ImageTags":{"Primary":"tag"},"ProviderIds":{"MusicBrainzAlbum":"fixture-mbid"},"AlbumArtist":"Grimes","AlbumArtists":[{"Id":"native-artist","Name":"Grimes"}],"ProductionYear":2012,"SortName":"Visions"}""";
    private const string MusicAssistantArtist =
        """{"Id":"native-artist","Name":"Grimes","Type":"MusicArtist","ImageTags":{},"ProviderIds":{"MusicBrainzArtist":"fixture-mbid"},"SortName":"Grimes"}""";
    private const string MusicAssistantPlaylist =
        """{"Id":"native-playlist","Name":"Evening","Type":"Playlist","MediaType":"Audio","ImageTags":{}}""";

    public static TheoryData<string, string, string, string> MusicAssistantJellyfinReads => new()
    {
        // media folders: a bare /Items listing the root folders; Music Assistant keeps "music" and "playlists"
        { "/Items", """{"Items":[{"Id":"music-library","Name":"Music","Type":"CollectionFolder","CollectionType":"music","ImageTags":{}},{"Id":"playlists-library","Name":"Playlists","Type":"ManualPlaylistsFolder","CollectionType":"playlists","ImageTags":{}}],"TotalRecordCount":2}""", "/Items", "Id,Name,CollectionType" },
        { "/Artists?recursive=true&parentId=music-library&enableUserData=true&fields=Overview,ProviderIds,SortName&limit=100&startIndex=0",
            "{\"Items\":[" + MusicAssistantArtist + "],\"TotalRecordCount\":1}", "/Artists", "Id,Name,ImageTags,ProviderIds" },
        { "/Items?includeItemTypes=MusicAlbum&recursive=true&parentId=music-library&enableUserData=true&fields=Overview,ProviderIds,SortName&limit=100&startIndex=0",
            "{\"Items\":[" + MusicAssistantAlbum + "],\"TotalRecordCount\":1}", "/Items", "Id,Name,ImageTags,ProviderIds,AlbumArtists" },
        { "/Items?includeItemTypes=Audio&recursive=true&parentId=music-library&enableUserData=true&fields=ProviderIds,CanDownload,SortName,MediaSources,MediaStreams&limit=100&startIndex=0",
            "{\"Items\":[" + MusicAssistantTrack + "],\"TotalRecordCount\":1}", "/Items", "Id,Name,ImageTags,CanDownload,ArtistItems,ProviderIds,MediaStreams" },
        { "/Items?includeItemTypes=Playlist&recursive=true&parentId=playlists-library&enableUserData=true&limit=100&startIndex=0",
            "{\"Items\":[" + MusicAssistantPlaylist + "],\"TotalRecordCount\":1}", "/Items", "Id,Name,ImageTags" },
        // album tracks and artist albums: the parent's id is the parentId
        { "/Items?includeItemTypes=Audio&recursive=true&parentId=native-album&enableUserData=true&fields=ProviderIds,CanDownload,SortName,MediaSources,MediaStreams",
            "{\"Items\":[" + MusicAssistantTrack + "],\"TotalRecordCount\":1}", "/Items", "Id,Name,ImageTags,CanDownload,ArtistItems,ProviderIds" },
        { "/Items?includeItemTypes=MusicAlbum&recursive=true&parentId=native-artist&fields=Overview,ProviderIds,SortName&enableUserData=true",
            "{\"Items\":[" + MusicAssistantAlbum + "],\"TotalRecordCount\":1}", "/Items", "Id,Name,ImageTags,ProviderIds" },
        { "/Playlists/native-playlist/Items?includeItemTypes=Audio&recursive=true&enableUserData=true&fields=ProviderIds,CanDownload,SortName,MediaSources,MediaStreams&limit=100&startIndex=0",
            "{\"Items\":[" + MusicAssistantTrack + "],\"TotalRecordCount\":1}", "/Playlists/native-playlist/Items", "Id,Name,ImageTags,CanDownload,ArtistItems,ProviderIds" },
        { "/Items/native-track/Similar?limit=25&fields=ProviderIds,CanDownload,SortName,MediaSources,MediaStreams",
            "{\"Items\":[" + MusicAssistantTrack + "],\"TotalRecordCount\":1}", "/Items/native-track/Similar", "Id,Name,ImageTags,CanDownload,ArtistItems,ProviderIds" },
        // single items, fetched through the user path
        { "/Users/user-1/Items/native-track?Fields=Path,Genres,SortName,Studios,ProviderIds,ParentId,MediaSources,PrimaryImageAspectRatio",
            MusicAssistantTrack, "/Users/user-1/Items/native-track", "Id,Name,Type,ImageTags,CanDownload,ArtistItems,ProviderIds" },
        { "/Users/user-1/Items/native-album?Fields=Path,Genres,SortName,Studios,ProviderIds,ParentId,MediaSources,PrimaryImageAspectRatio",
            MusicAssistantAlbum, "/Users/user-1/Items/native-album", "Id,Name,Type,ImageTags,ProviderIds,AlbumArtists" },
        { "/Users/user-1/Items/native-artist?Fields=Path,Genres,SortName,Studios,ProviderIds,ParentId,MediaSources,PrimaryImageAspectRatio",
            MusicAssistantArtist, "/Users/user-1/Items/native-artist", "Id,Name,Type,ImageTags,ProviderIds" },
        { "/Playlists/native-playlist/Users/user-1", """{"Users":[],"CanEdit":true}""", "/Playlists/native-playlist/Users/user-1", "CanEdit" },
        { "/System/Info/Public", """{"ServerName":"Fixture","Version":"10.11.2","ProductName":"Jellyfin Server","Id":"fixture-server"}""", "/System/Info/Public", "Version" }
    };

    [Theory]
    [MemberData(nameof(MusicAssistantJellyfinReads))]
    public async Task MusicAssistantJellyfinReadKeepsTheFieldsItsParserRequires(string path, string backendBody, string upstreamPath, string required)
    {
        var observed = new List<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            if (request.RequestUri!.AbsolutePath == "/Users/Me") return Json(200, """{"Id":"user-1","Name":"Fixture User"}""");
            // Single items are asked for as Items/{id}?userId=; the expected paths name the app's older route.
            observed.Add(request.RequestUri.AbsolutePath);
            observed.Add(BackendRoute(request));
            // Allstarr checks library access for a single item through an id lookup before relaying it.
            if (request.RequestUri.AbsolutePath == "/Items" && request.RequestUri.Query.Contains("ids=", StringComparison.OrdinalIgnoreCase) &&
                !backendBody.StartsWith("{\"Items\"", StringComparison.Ordinal))
                return Json(200, "{\"Items\":[" + backendBody + "],\"TotalRecordCount\":1}");
            return Json(200, backendBody);
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("Authorization", MusicAssistantAuthorization);
        request.Headers.TryAddWithoutValidation("User-Agent", "Music Assistant/2.6.0");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(upstreamPath, observed);
        var text = await response.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(text);
        if (path == "/Items")
            Assert.Equal(["music", "playlists"], body.RootElement.GetProperty("Items").EnumerateArray()
                .Select(item => item.GetProperty("CollectionType").GetString()));
        var items = body.RootElement.TryGetProperty("Items", out var list) ? list.EnumerateArray().ToArray() : [body.RootElement];
        Assert.NotEmpty(items);
        if (body.RootElement.TryGetProperty("Items", out _))
            Assert.True(body.RootElement.TryGetProperty("TotalRecordCount", out _));
        foreach (var item in items)
            foreach (var field in required.Split(','))
                Assert.True(item.TryGetProperty(field, out _), $"{path} lost {field}");
    }

    [Fact]
    public async Task MusicAssistantJellyfinStreamsArtworkAndWritesPassThrough()
    {
        var observed = new List<(string Method, string Path)>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/Users/Me") return Json(200, """{"Id":"user-1","Name":"Fixture User"}""");
            observed.Add((request.Method.Method, path));
            if (path == "/Items" && request.Method == HttpMethod.Get)
            {
                // Before a picture or a stream is relayed, the item is looked up by its id.
                var track = JsonNode.Parse(MusicAssistantTrack)!;
                if (QueryHelpers.ParseQuery(request.RequestUri.Query).TryGetValue("ids", out var id)) track["Id"] = id.ToString();
                return Json(200, "{\"Items\":[" + track.ToJsonString() + "],\"TotalRecordCount\":1}");
            }
            if (path == "/Audio/native-track/universal")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.ASCII.GetBytes("fLaC-fixture")) { Headers = { ContentType = new("audio/flac") } } };
            if (path.StartsWith("/Items/native-album/Images/", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47]) { Headers = { ContentType = new("image/png") } } };
            if (path is "/Users/user-1/FavoriteItems/native-track" or "/UserFavoriteItems/native-track")
                return Json(200, """{"IsFavorite":true,"Key":"native-track","ItemId":"native-track"}""");
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        using var client = factory.CreateClient();

        // The stream and image URLs carry the token as apiKey, as Music Assistant builds them.
        using var stream = await client.GetAsync("/Audio/native-track/universal?userId=user-1&deviceId=0f4c2a&maxStreamingBitrate=140000000&container=ogg,flac,mp3,aac,mpeg,alac,wav,aiff,wma,asf,m4a,m4b,dsf,opus,wv&apiKey=fixture-key");
        Assert.Equal(HttpStatusCode.OK, stream.StatusCode);
        Assert.Equal("fLaC-fixture", await stream.Content.ReadAsStringAsync());
        using var image = await client.GetAsync("/Items/native-album/Images/Primary?apiKey=fixture-key");
        Assert.Equal(HttpStatusCode.OK, image.StatusCode);
        Assert.Equal([0x89, 0x50, 0x4E, 0x47], await image.Content.ReadAsByteArrayAsync());

        // Favorites reach current Jellyfin on its user-less favorites route; playlist edits keep their path.
        foreach (var (method, path, upstream) in new[]
        {
            (HttpMethod.Post, "/Users/user-1/FavoriteItems/native-track", "/UserFavoriteItems/native-track"),
            (HttpMethod.Delete, "/Users/user-1/FavoriteItems/native-track", "/UserFavoriteItems/native-track"),
            (HttpMethod.Post, "/Playlists/native-playlist/Items?ids=native-track&userId=user-1", "/Playlists/native-playlist/Items"),
            (HttpMethod.Delete, "/Playlists/native-playlist/Items?entryIds=entry-1", "/Playlists/native-playlist/Items"),
            (HttpMethod.Post, "/Playlists/native-playlist/Items/entry-1/Move/0", "/Playlists/native-playlist/Items/entry-1/Move/0")
        })
        {
            using var write = new HttpRequestMessage(method, path);
            write.Headers.TryAddWithoutValidation("Authorization", MusicAssistantAuthorization);
            using var response = await client.SendAsync(write);
            Assert.True(response.IsSuccessStatusCode, $"{method} {path} answered {(int)response.StatusCode}");
            Assert.Contains((method.Method, upstream), observed);
        }
    }

    // py-opensonic always sends f=json, v=1.16.1, c=Music Assistant and the .view suffix, and prefers an API key.
    private const string MusicAssistantSubsonicAuth = "apiKey=fixture-key&f=json&v=1.16.1&c=Music%20Assistant";
    private const string SubsonicChild = """{"id":"native-song","isDir":false,"title":"Oblivion","album":"Visions","albumId":"native-album","artist":"Grimes","artistId":"native-artist","coverArt":"al-native-album","duration":251,"track":3,"discNumber":1,"contentType":"audio/flac","suffix":"flac","musicBrainzId":"fixture-mbid","type":"music"}""";
    private const string SubsonicAlbum = """{"id":"native-album","name":"Visions","artist":"Grimes","artistId":"native-artist","coverArt":"al-native-album","songCount":1,"duration":251,"created":"2012-01-31T00:00:00Z","year":2012""";
    private const string SubsonicPlaylist = """{"id":"native-playlist","name":"Evening","songCount":1,"duration":251,"created":"2026-01-01T00:00:00Z","changed":"2026-01-02T00:00:00Z","owner":"fixture-user","public":false""";

    public static TheoryData<string, string, string, string> MusicAssistantSubsonicReads => new()
    {
        { "getArtists", "", """{"artists":{"ignoredArticles":"The","index":[{"name":"G","artist":[{"id":"native-artist","name":"Grimes","albumCount":1}]}]}}""", "artists.index[].artist[]:id,name" },
        { "getAlbumList2", "&type=alphabeticalByArtist&size=200&offset=0", "{\"albumList2\":{\"album\":[" + SubsonicAlbum + "}]}}", "albumList2.album[]:id,name,songCount,duration,created" },
        { "search3", "&query=&artistCount=0&albumCount=0&songCount=200&songOffset=0", "{\"searchResult3\":{\"song\":[" + SubsonicChild + "]}}", "searchResult3.song[]:id,isDir,title" },
        { "search3", "&query=Oblivion&artistCount=20&artistOffset=0&albumCount=20&albumOffset=0&songCount=20&songOffset=0", "{\"searchResult3\":{\"song\":[" + SubsonicChild + "]}}", "searchResult3.song[]:id,isDir,title" },
        { "getAlbum", "&id=native-album", "{\"album\":" + SubsonicAlbum + ",\"song\":[" + SubsonicChild + "]}}", "album:id,name,songCount,duration,created" },
        { "getAlbumInfo2", "&id=native-album", """{"albumInfo":{"notes":"Fixture notes"}}""", "albumInfo:notes" },
        { "getArtist", "&id=native-artist", """{"artist":{"id":"native-artist","name":"Grimes","albumCount":1,"album":[]}}""", "artist:id,name" },
        { "getArtistInfo2", "&id=native-artist&count=20&includeNotPresent=false", """{"artistInfo2":{"biography":"Fixture biography"}}""", "artistInfo2:biography" },
        { "getTopSongs", "&artist=Grimes&count=50", "{\"topSongs\":{\"song\":[" + SubsonicChild + "]}}", "topSongs.song[]:id,isDir,title" },
        { "getSong", "&id=native-song", "{\"song\":" + SubsonicChild + "}", "song:id,isDir,title" },
        { "getPlaylists", "", "{\"playlists\":{\"playlist\":[" + SubsonicPlaylist + "}]}}", "playlists.playlist[]:id,name,songCount,duration,created,changed" },
        { "getPlaylist", "&id=native-playlist", "{\"playlist\":" + SubsonicPlaylist + ",\"entry\":[" + SubsonicChild + "]}}", "playlist:id,name,songCount,duration,created,changed" },
        { "getStarred2", "", "{\"starred2\":{\"song\":[" + SubsonicChild + "]}}", "starred2.song[]:id,isDir,title" },
        { "getSimilarSongs", "&id=native-song&count=25", "{\"similarSongs\":{\"song\":[" + SubsonicChild + "]}}", "similarSongs.song[]:id,isDir,title" },
        { "getAlbumList2", "&type=newest&size=10", "{\"albumList2\":{\"album\":[" + SubsonicAlbum + "}]}}", "albumList2.album[]:id,name,songCount,duration,created" }
    };

    [Theory]
    [MemberData(nameof(MusicAssistantSubsonicReads))]
    public async Task MusicAssistantSubsonicReadKeepsTheFieldsItsDecoderRequires(string method, string query, string payload, string required)
    {
        var observed = new List<string>();
        using var factory = new ProtocolFactory("Subsonic", request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            observed.Add(path);
            return path switch
            {
                "/rest/ping.view" => Json(200, """{"subsonic-response":{"status":"ok","version":"1.16.1","openSubsonic":true}}"""),
                "/rest/tokenInfo.view" => Json(200, """{"subsonic-response":{"status":"ok","version":"1.16.1","openSubsonic":true,"tokenInfo":{"username":"fixture-user"}}}"""),
                _ => Json(200, "{\"subsonic-response\":{\"status\":\"ok\",\"version\":\"1.16.1\",\"openSubsonic\":true," + payload[1..] + "}")
            };
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/rest/{method}.view?{MusicAssistantSubsonicAuth}{query}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = body.RootElement.GetProperty("subsonic-response");
        Assert.Equal("ok", root.GetProperty("status").GetString());
        var (selector, fields) = (required.Split(':')[0], required.Split(':')[1].Split(','));
        var nodes = Select(root, selector).ToArray();
        Assert.NotEmpty(nodes);
        foreach (var node in nodes)
            foreach (var field in fields)
                Assert.True(node.TryGetProperty(field, out _), $"{method} lost {field}");
        Assert.Contains(observed, path => path == $"/rest/{method}" || path == $"/rest/{method}.view");
    }

    [Fact]
    public async Task MusicAssistantSubsonicStartupStreamCoverArtAndWritesWork()
    {
        var observed = new List<string>();
        using var factory = new ProtocolFactory("Subsonic", request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith(".view", StringComparison.Ordinal)) path = path[..^5];
            observed.Add(path);
            return path switch
            {
                "/rest/tokenInfo" => Json(200, """{"subsonic-response":{"status":"ok","version":"1.16.1","tokenInfo":{"username":"fixture-user"}}}"""),
                "/rest/getOpenSubsonicExtensions" => Json(200, """{"subsonic-response":{"status":"ok","version":"1.16.1","openSubsonic":true,"openSubsonicExtensions":[{"name":"apiKeyAuthentication","versions":[1]}]}}"""),
                "/rest/stream" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.ASCII.GetBytes("fLaC-fixture")) { Headers = { ContentType = new("audio/flac") } } },
                "/rest/getCoverArt" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47]) { Headers = { ContentType = new("image/png") } } },
                "/rest/getPlaylists" => Json(200, "{\"subsonic-response\":{\"status\":\"ok\",\"version\":\"1.16.1\",\"playlists\":{\"playlist\":[" + SubsonicPlaylist + "}]}}}"),
                _ => Json(200, """{"subsonic-response":{"status":"ok","version":"1.16.1","openSubsonic":true}}""")
            };
        });
        using var client = factory.CreateClient();

        using var ping = await client.GetAsync($"/rest/ping.view?{MusicAssistantSubsonicAuth}");
        Assert.Equal("ok", JsonDocument.Parse(await ping.Content.ReadAsStringAsync()).RootElement.GetProperty("subsonic-response").GetProperty("status").GetString());
        using var extensions = JsonDocument.Parse(await client.GetStringAsync($"/rest/getOpenSubsonicExtensions.view?{MusicAssistantSubsonicAuth}"));
        var names = extensions.RootElement.GetProperty("subsonic-response").GetProperty("openSubsonicExtensions").EnumerateArray()
            .Select(item => item.GetProperty("name").GetString()).ToArray();
        // Music Assistant switches to getLyricsBySongId only when songLyrics is advertised.
        Assert.Contains("songLyrics", names);
        Assert.Contains("apiKeyAuthentication", names);

        using var stream = await client.GetAsync($"/rest/stream.view?{MusicAssistantSubsonicAuth}&id=native-song&maxBitRate=0&format=raw&estimateContentLength=true");
        Assert.Equal(HttpStatusCode.OK, stream.StatusCode);
        Assert.Equal("fLaC-fixture", await stream.Content.ReadAsStringAsync());
        using var cover = await client.GetAsync($"/rest/getCoverArt.view?{MusicAssistantSubsonicAuth}&id=al-native-album");
        Assert.Equal(HttpStatusCode.OK, cover.StatusCode);
        Assert.Equal([0x89, 0x50, 0x4E, 0x47], await cover.Content.ReadAsByteArrayAsync());

        foreach (var write in new[]
        {
            "star.view?id=native-song", "unstar.view?id=native-song", "star.view?albumId=native-album", "star.view?artistId=native-artist",
            "createPlaylist.view?name=Evening", "updatePlaylist.view?playlistId=native-playlist&songIdToAdd=native-song",
            "updatePlaylist.view?playlistId=native-playlist&songIndexToRemove=0",
            "createPlaylist.view?playlistId=native-playlist&songId=native-song"
        })
        {
            var (endpoint, query) = (write.Split('?')[0], write.Split('?')[1]);
            using var response = await client.GetAsync($"/rest/{endpoint}?{MusicAssistantSubsonicAuth}&{query}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("subsonic-response");
            Assert.Equal("ok", root.GetProperty("status").GetString());
            Assert.Contains($"/rest/{endpoint[..^5]}", observed);
        }
    }

    // "a.b[].c[]" walks objects and fans out over arrays.
    private static IEnumerable<JsonElement> Select(JsonElement root, string selector)
    {
        IEnumerable<JsonElement> current = [root];
        foreach (var part in selector.Split('.'))
        {
            var name = part.TrimEnd('[', ']');
            var fan = part.EndsWith("[]", StringComparison.Ordinal);
            current = current.SelectMany(node => node.TryGetProperty(name, out var child)
                ? fan && child.ValueKind == JsonValueKind.Array ? child.EnumerateArray().ToArray() : [child]
                : Array.Empty<JsonElement>());
        }
        return current;
    }
}
