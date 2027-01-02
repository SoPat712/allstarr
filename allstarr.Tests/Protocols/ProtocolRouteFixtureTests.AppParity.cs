using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;

namespace allstarr.Tests;

// What ordinary Jellyfin apps depend on and a library-only Jellyfin server answers.
public sealed partial class ProtocolRouteFixtureTests
{
    private const string AppUser = """{"Id":"user-1","Name":"Fixture User"}""";
    private const string AppKey = "api_key=fixture-key";

    private static HttpClient NoRedirects(ProtocolFactory factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static string PathAndTypes(HttpRequestMessage request)
    {
        var types = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri!.Query)
            .FirstOrDefault(pair => pair.Key.Equals("IncludeItemTypes", StringComparison.OrdinalIgnoreCase)).Value;
        return $"{request.RequestUri.AbsolutePath} {types}".Trim();
    }

    [Theory]
    [InlineData("/", HttpStatusCode.Redirect, "web/")]
    [InlineData("/web", HttpStatusCode.MovedPermanently, "web/")]
    [InlineData("/web?serverid=1", HttpStatusCode.MovedPermanently, "web/?serverid=1")]
    [InlineData("/web?//elsewhere.example.com/", HttpStatusCode.MovedPermanently, "web/?//elsewhere.example.com/")]
    [InlineData("/web?url=https://elsewhere.example.com/", HttpStatusCode.MovedPermanently, "web/?url=https://elsewhere.example.com/")]
    public async Task JellyfinWeb_OpensInItsOwnFolder(string path, HttpStatusCode status, string location)
    {
        using var factory = new ProtocolFactory("Jellyfin", _ => throw new InvalidOperationException("Unexpected upstream request"));
        using var client = NoRedirects(factory);

        using var response = await client.GetAsync(path);

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(location, response.Headers.Location!.OriginalString);
        var opened = new Uri(new Uri(client.BaseAddress!, path), response.Headers.Location);
        Assert.Equal(client.BaseAddress!.Authority, opened.Authority);
        Assert.Equal("/web/", opened.AbsolutePath);
    }

    [Theory]
    [InlineData("Subsonic", "image/jpeg", HttpStatusCode.OK)]
    [InlineData("Subsonic", "text/html", HttpStatusCode.NotFound)]
    [InlineData("Jellyfin", "image/jpeg", HttpStatusCode.NotFound)]
    public async Task ArtistPictureLinks_OpenWithoutASignInAndOnlyPassAPictureOn(string backend, string type, HttpStatusCode expected)
    {
        using var factory = new ProtocolFactory(backend, request =>
        {
            Assert.Equal("/share/img/head.body-1.sign_2?size=600", request.RequestUri!.PathAndQuery);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(type) } } };
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/share/img/head.body-1.sign_2?size=600&u=somebody");

        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK) Assert.Equal([1, 2, 3], await response.Content.ReadAsByteArrayAsync());
    }

    // A listing with playlists is read by Allstarr instead of relayed. A refusal without a body is passed on as it is:
    // apps ask for a new sign-in after a 401 and show a 403 or 404 for what it is.
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task ReadListing_PassesOnTheMediaServersRefusal(HttpStatusCode refusal)
    {
        var asked = 0;
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            if (request.RequestUri!.AbsolutePath == "/Users/Me") return Json(200, AppUser);
            Interlocked.Increment(ref asked);
            return new HttpResponseMessage(refusal);
        }, configuration: new Dictionary<string, string?> { ["SpotifyImport:Enabled"] = "true" });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/MusicGenres?IncludeItemTypes=Playlist&{AppKey}");

        Assert.Equal(refusal, response.StatusCode);
        Assert.Equal(1, asked);
    }

    [Theory]
    [InlineData("Jellyfin", "/Items?IncludeItemTypes=Audio", null, "*")]
    [InlineData("Jellyfin", "/Users/AuthenticateByName", null, "*")]
    [InlineData("Jellyfin", "/Items?IncludeItemTypes=Audio", "https://app.example.com", "https://app.example.com")]
    [InlineData("Jellyfin", "/Items?IncludeItemTypes=Audio", "https://other.example.com", null)]
    [InlineData("Jellyfin", "/allstarr/v1/session", null, null)]
    [InlineData("Jellyfin", "/api/admin/status", null, null)]
    [InlineData("Jellyfin", "/api/admin/status", "https://app.example.com", null)]
    [InlineData("Subsonic", "/rest/ping.view", null, "*")]
    [InlineData("Subsonic", "/rest/getArtists", null, "*")]
    [InlineData("Subsonic", "/rest/ping.view", "https://app.example.com", "https://app.example.com")]
    [InlineData("Subsonic", "/rest/ping.view", "https://other.example.com", null)]
    [InlineData("Subsonic", "/allstarr/v1/session", null, null)]
    [InlineData("Subsonic", "/api/admin/status", null, null)]
    public async Task BrowserApp_OnAnotherAddressIsAnsweredLikeTheMediaServer(
        string backend, string path, string? configured, string? allowed)
    {
        using var factory = new ProtocolFactory(backend, _ => throw new InvalidOperationException("Unexpected upstream request"),
            configuration: configured == null ? null : new Dictionary<string, string?>
            {
                ["Cors:AllowedOrigins"] = configured,
                ["Cors:AllowedMethods"] = "GET,POST",
                ["Cors:AllowedHeaders"] = "Authorization"
            });
        using var client = NoRedirects(factory);
        using var request = new HttpRequestMessage(HttpMethod.Options, path);
        request.Headers.Add("Origin", "https://app.example.com");
        request.Headers.Add("Access-Control-Request-Method", "GET");
        request.Headers.Add("Access-Control-Request-Headers", "authorization");

        using var response = await client.SendAsync(request);

        Assert.Equal(allowed, response.Headers.TryGetValues("Access-Control-Allow-Origin", out var origin) ? origin.Single() : null);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));
        if (allowed != null) Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Theory]
    [InlineData(200, HttpStatusCode.NotFound)]
    [InlineData(404, HttpStatusCode.NotFound)]
    [InlineData(401, HttpStatusCode.Unauthorized)]
    [InlineData(403, HttpStatusCode.Forbidden)]
    [InlineData(503, HttpStatusCode.BadGateway)]
    public async Task UnknownItem_IsMissingRatherThanRefused(int upstream, HttpStatusCode expected)
    {
        using var factory = new ProtocolFactory("Jellyfin", request => request.RequestUri!.AbsolutePath == "/Users/Me"
            ? Json(200, AppUser)
            : Json(upstream, """{"Items":[],"TotalRecordCount":0,"StartIndex":0}"""));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/Items/deleted-song/PlaybackInfo?{AppKey}");

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task FilmsAskedForByIdOrFoundBySearch_StayOut()
    {
        var hinted = new ConcurrentQueue<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/Users/Me": return Json(200, AppUser);
                case "/Search/Hints":
                    hinted.Enqueue(QueryHelpers.ParseQuery(request.RequestUri.Query)["IncludeItemTypes"].ToString());
                    return Json(200, """{"SearchHints":[],"TotalRecordCount":0}""");
                default:
                    return Json(200, """
                        {"Items":[{"Id":"song","Name":"Song","Type":"Audio"},{"Id":"film","Name":"Film","Type":"Movie"},
                                  {"Id":"music","Name":"Music","Type":"CollectionFolder","CollectionType":"music"}],"TotalRecordCount":3}
                        """);
            }
        });
        using var client = factory.CreateClient();

        using var items = JsonDocument.Parse(await client.GetStringAsync($"/Items?Ids=song,film,music&{AppKey}"));
        await client.GetStringAsync($"/Search/Hints?searchTerm=song&{AppKey}");

        Assert.Equal(["song", "music"], items.RootElement.GetProperty("Items").EnumerateArray().Select(item => item.GetProperty("Id").GetString()));
        Assert.NotEmpty(hinted);
        Assert.All(hinted, kinds => Assert.Equal("Audio,MusicAlbum,MusicArtist,Playlist,MusicGenre", kinds));
    }

    [Fact]
    public async Task ListingOfOtherKinds_IsEmptyLikeAMusicOnlyServer()
    {
        var asked = new ConcurrentQueue<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            asked.Enqueue(request.RequestUri!.AbsolutePath);
            return Json(200, AppUser);
        });
        using var client = factory.CreateClient();
        await Assert.AllAsync(new (string Path, string Expected)[]
        {
            ("/Items?IncludeItemTypes=Movie", """{"Items":[],"TotalRecordCount":0,"StartIndex":0}"""),
            ("/Users/user-1/Items?IncludeItemTypes=BoxSet&StartIndex=20", """{"Items":[],"TotalRecordCount":0,"StartIndex":20}"""),
            ("/UserItems/Resume?IncludeItemTypes=Movie,Episode", """{"Items":[],"TotalRecordCount":0,"StartIndex":0}"""),
            ("/Items/Latest?IncludeItemTypes=Movie", "[]"),
            ("/Items?searchTerm=x&mediaTypes=Video&excludeItemTypes=Movie,Episode", """{"Items":[],"TotalRecordCount":0,"StartIndex":0}"""),
            ("/Persons?searchTerm=x", """{"Items":[],"TotalRecordCount":0,"StartIndex":0}"""),
            ("/LiveTv/Programs/Recommended?isAiring=true", """{"Items":[],"TotalRecordCount":0,"StartIndex":0}"""),
            ("/Shows/NextUp?Limit=24", """{"Items":[],"TotalRecordCount":0,"StartIndex":0}"""),
            ("/SyncPlay/List?x=1", "[]"),
            ("/Search/Hints?IncludeItemTypes=Series&searchTerm=x", """{"SearchHints":[],"TotalRecordCount":0}""")
        }, async item =>
        {
            var (path, expected) = item;
            using var response = await client.GetAsync($"{path}&{AppKey}");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(expected, await response.Content.ReadAsStringAsync());
        });
        Assert.All(asked, route => Assert.Equal("/Users/Me", route));
    }

    [Theory]
    // What Jellyfin Web asks when it opens an album, and other apps when they open a song. Jellyfin answers each with an
    // empty list; the refusals sent before were read as a lost sign-in by some.
    [InlineData("/Items/ext-deezer-album-1/Ancestors?userId=user-1", "[]")]
    [InlineData("/Items/allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0/Ancestors?userId=user-1", "[]")]
    [InlineData("/Items/ext-deezer-album-1/Collections?userId=user-1", """{"Items":[],"TotalRecordCount":0,"StartIndex":0}""")]
    [InlineData("/Items/ext-deezer-artist-1/ThemeSongs?userId=user-1", """{"Items":[],"TotalRecordCount":0,"StartIndex":0,"OwnerId":"ext-deezer-artist-1"}""")]
    [InlineData("/Users/user-1/Items/ext-deezer-song-1/Intros?x=1", """{"Items":[],"TotalRecordCount":0,"StartIndex":0}""")]
    [InlineData("/Users/user-1/Items/ext-deezer-song-1/SpecialFeatures?x=1", "[]")]
    [InlineData("/MediaSegments/ext-deezer-song-1?includeSegmentTypes=Intro", """{"Items":[],"TotalRecordCount":0,"StartIndex":0}""")]
    [InlineData("/Audio/ext-deezer-song-1/RemoteSearch/Lyrics?x=1", "[]")]
    public async Task ItemOutsideTheLibrary_HasNoExtrasRatherThanARefusal(string path, string expected)
    {
        var asked = new ConcurrentQueue<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            asked.Enqueue(request.RequestUri!.AbsolutePath);
            return Json(200, AppUser);
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"{path}&{AppKey}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expected, await response.Content.ReadAsStringAsync());
        Assert.All(asked, route => Assert.Equal("/Users/Me", route));
    }

    [Fact]
    public async Task ItemOutsideTheLibrary_HasEmptyThemeMediaInJellyfinsShape()
    {
        using var factory = new ProtocolFactory("Jellyfin", _ => Json(200, AppUser));
        using var client = factory.CreateClient();

        using var body = JsonDocument.Parse(await client.GetStringAsync($"/Items/ext-deezer-album-1/ThemeMedia?userId=user-1&{AppKey}"));

        Assert.Equal(["ThemeVideosResult", "ThemeSongsResult", "SoundtrackSongsResult"], body.RootElement.EnumerateObject().Select(part => part.Name));
        Assert.All(body.RootElement.EnumerateObject(), part =>
        {
            Assert.Equal(0, part.Value.GetProperty("Items").GetArrayLength());
            Assert.Equal("ext-deezer-album-1", part.Value.GetProperty("OwnerId").GetString());
        });
    }

    [Fact]
    public async Task LookingAtAServiceSong_IsNotSentToJellyfin()
    {
        var asked = new ConcurrentQueue<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            asked.Enqueue(request.RequestUri!.AbsolutePath);
            return Json(200, AppUser);
        });
        using var client = factory.CreateClient();

        using var response = await client.PostAsync($"/Sessions/Viewing?itemId=ext-deezer-song-1&{AppKey}", null);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.DoesNotContain("/Sessions/Viewing", asked);
    }

    [Theory]
    [InlineData("/Items?IncludeItemTypes=Movie")]
    [InlineData("/Items/ext-deezer-album-1/ThemeMedia")]
    public async Task ListingOfOtherKinds_StillNeedsASignIn(string path)
    {
        using var factory = new ProtocolFactory("Jellyfin", _ => Json(401, "{}"));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task MixedListing_KeepsOnlyTheMusicKinds()
    {
        var asked = new ConcurrentQueue<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            asked.Enqueue(PathAndTypes(request));
            return Json(200, request.RequestUri!.AbsolutePath == "/Users/Me"
                ? AppUser : """{"Items":[],"TotalRecordCount":0,"StartIndex":0}""");
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            $"/Users/user-1/Items?IncludeItemTypes=Audio,AudioBook&Recursive=true&Limit=5&{AppKey}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("/Items Audio", asked);
        Assert.DoesNotContain(asked, route => route.Contains("AudioBook", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FolderView_ListsOneLevel()
    {
        var asked = new ConcurrentQueue<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            asked.Enqueue(PathAndTypes(request));
            return Json(200, request.RequestUri!.AbsolutePath == "/Users/Me" ? AppUser : """
                {"Items":[{"Id":"artist","Type":"MusicArtist","Name":"A"},{"Id":"folder","Type":"Folder","Name":"B"},
                {"Id":"film","Type":"Movie","Name":"C"}],"TotalRecordCount":3,"StartIndex":0}
                """);
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/Users/user-1/Items?ParentId=music-library&{AppKey}");

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(["artist", "folder"], body.RootElement.GetProperty("Items").EnumerateArray()
            .Select(item => item.GetProperty("Id").GetString()!));
        // A type filter makes Jellyfin list everything under the folder.
        Assert.Contains("/Items", asked);
    }

    [Theory]
    [InlineData("GET", "/Users/user-1/Items/Resume?Limit=5", "/UserItems/Resume")]
    [InlineData("GET", "/Studios?Limit=5", "/Studios")]
    [InlineData("POST", "/Users/user-1/Items/native-song/Rating?likes=true", "/UserItems/native-song/Rating")]
    [InlineData("GET", "/Users/user-1/Items/native-song/UserData", "/UserItems/native-song/UserData")]
    public async Task OlderAndFilterRoutes_ReachTheirJellyfin12Route(string method, string path, string expected)
    {
        var asked = new ConcurrentQueue<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            asked.Enqueue(request.RequestUri!.AbsolutePath);
            return Json(200, request.RequestUri.AbsolutePath switch
            {
                "/Users/Me" => AppUser,
                "/Items" => """{"Items":[{"Id":"native-song","Type":"Audio"}],"TotalRecordCount":1,"StartIndex":0}""",
                _ => """{"Items":[],"TotalRecordCount":0,"StartIndex":0}"""
            });
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), $"{path}&{AppKey}".Replace("UserData&", "UserData?", StringComparison.Ordinal));

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(expected, asked);
    }

    [Theory]
    [InlineData("/Branding/Configuration", HttpStatusCode.OK)]
    [InlineData("/Branding/Css", HttpStatusCode.OK)]
    [InlineData("/System/Configuration/Branding", HttpStatusCode.Forbidden)]
    [InlineData("/System/Configuration", HttpStatusCode.Forbidden)]
    public async Task Branding_IsReadableBeforeSignIn(string path, HttpStatusCode expected)
    {
        using var factory = new ProtocolFactory("Jellyfin", request =>
            request.RequestUri!.AbsolutePath.StartsWith("/Branding", StringComparison.Ordinal)
                ? Json(200, """{"SplashscreenEnabled":false}""") : Json(401, "{}"));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(path);

        Assert.Equal(expected, response.StatusCode);
    }

    // Kodi and Jellify look for a server plugin this way and read only a 404 as "not installed".
    [Theory]
    [InlineData("/Jellyfin.Plugin.KodiSyncQueue/GetPluginSettings")]
    [InlineData("/BetterJellify/Info")]
    public async Task AnAddressAllstarrDoesNotHave_IsNotFound(string path)
    {
        using var factory = new ProtocolFactory("Jellyfin", request => request.RequestUri!.AbsolutePath == "/Users/Me"
            ? Json(200, AppUser) : throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}"));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"{path}?{AppKey}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // mpv-shim and JellyCon play everything from Videos. Jellyfin sends a song's file from both addresses.
    [Theory]
    [InlineData("Audio", "stream?static=true", "/Audio/native-item/stream")]
    [InlineData("Audio", "stream.mp3?static=true", "/Audio/native-item/stream.mp3")]
    [InlineData("Audio", "master.m3u8?audioCodec=aac", "/Audio/native-item/master.m3u8")]
    [InlineData("Movie", "stream?static=true", null)]
    public async Task ASongAskedForAsAVideo_PlaysAndAFilmDoesNot(string itemType, string address, string? expected)
    {
        var played = new ConcurrentQueue<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/Users/Me") return Json(200, AppUser);
            if (path == "/Items") return Json(200, $$"""{"Items":[{"Id":"native-item","Type":"{{itemType}}"}],"TotalRecordCount":1,"StartIndex":0}""");
            played.Enqueue(path);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/Videos/native-item/{address}&{AppKey}");

        Assert.Equal(expected == null ? HttpStatusCode.Forbidden : HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expected == null ? [] : [expected], played);
    }

    // Kodi reads this one before it starts a song and doesn't play it when that is refused.
    [Fact]
    public async Task EncodingSettings_AreReadableLikeAtJellyfin()
    {
        using var factory = new ProtocolFactory("Jellyfin", request => request.RequestUri!.AbsolutePath switch
        {
            "/Users/Me" => Json(200, AppUser),
            "/System/Configuration/encoding" => Json(200, """{"EnableSubtitleExtraction":true}"""),
            _ => throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}")
        });
        using var client = factory.CreateClient();

        Assert.Contains("EnableSubtitleExtraction", await client.GetStringAsync($"/System/Configuration/encoding?{AppKey}"));
    }

    [Theory]
    [InlineData("GET", "attachment; filename=\"01 - Song.flac\"", true)]
    [InlineData("HEAD", "attachment; filename=\"01 - Song.flac\"", true)]
    // The web server can't send this header, so the file arrives without a name instead of failing.
    [InlineData("GET", "attachment; filename=\"01 - Déjà Vu.flac\"", false)]
    public async Task LibraryDownload_KeepsJellyfinsFileName(string method, string name, bool kept)
    {
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            if (request.RequestUri!.AbsolutePath == "/Users/Me") return Json(200, AppUser);
            if (request.RequestUri.AbsolutePath != "/Items/native-song/Download")
                return Json(200, """{"Items":[{"Id":"native-song","Type":"Audio"}],"TotalRecordCount":1,"StartIndex":0}""");
            var file = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
            file.Content.Headers.TryAddWithoutValidation("Content-Disposition", name);
            return file;
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), $"/Items/native-song/Download?{AppKey}");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(kept ? [name] : [], response.Content.Headers.TryGetValues("Content-Disposition", out var sent) ? sent : []);
    }

    [Theory]
    [InlineData("album-1", null, HttpStatusCode.OK)]
    [InlineData("deleted", null, HttpStatusCode.NotFound)]
    [InlineData("album-1", "dead-token", HttpStatusCode.Unauthorized)]
    public async Task Cover_LoadsWithoutASignInWhenAllstarrHasNoKey(string item, string? token, HttpStatusCode expected)
    {
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            if (!request.RequestUri!.AbsolutePath.Contains("/Images/", StringComparison.Ordinal)) return Json(401, "{}");
            if (request.RequestUri.AbsolutePath.Contains("deleted", StringComparison.Ordinal)) return Json(404, "{}");
            var picture = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0xFF, 0xD8, 0xFF, 0xD9]) };
            picture.Content.Headers.ContentType = new("image/jpeg");
            return picture;
        });
        using var client = factory.CreateClient();
        if (token != null) client.DefaultRequestHeaders.Add("X-Emby-Token", token);

        using var response = await client.GetAsync($"/Items/{item}/Images/Primary?maxWidth=300");

        Assert.Equal(expected, response.StatusCode);
    }
}
