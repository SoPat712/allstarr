using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Providers.Contracts;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using allstarr.Models.Subsonic;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task JellyfinSearch_AsksTheMediaServerAgainWithTheLibrarysOwnSpelling()
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(),
            It.IsAny<int>(), null)).ReturnsAsync(new SearchResult());
        gateway.Setup(item => item.SearchPlaylistsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>())).ReturnsAsync([]);
        var spellings = new Mock<ILibrarySpellings>();
        spellings.Setup(item => item.RespellAsync(It.IsAny<ProtocolExecutionContext>(), "cybersex", It.IsAny<CancellationToken>()))
            .ReturnsAsync("Cyber Sex");
        var searched = new List<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            if (BackendRoute(request) == "/Users/Me") return Json(200, """{"Id":"user-1"}""");
            var term = QueryHelpers.ParseQuery(request.RequestUri!.Query).FirstOrDefault(pair =>
                pair.Key.Equals("SearchTerm", StringComparison.OrdinalIgnoreCase)).Value.ToString();
            lock (searched) searched.Add(term);
            // The media server only knows the spaced title, as Jellyfin's own search does.
            return Json(200, term == "Cyber Sex"
                ? """{"Items":[{"Id":"native-cybersex","Name":"Cyber Sex","Type":"Audio","Artists":["Doja Cat"],"Album":"Hot Pink","RunTimeTicks":1950000000}],"TotalRecordCount":1}"""
                : """{"Items":[],"TotalRecordCount":0}""");
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
            services.RemoveAll<ILibrarySpellings>();
            services.AddSingleton(spellings.Object);
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/Items?SearchTerm=cybersex&IncludeItemTypes=Audio&Recursive=true&Limit=20&api_key=fixture-key");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Contains(body.RootElement.GetProperty("Items").EnumerateArray(), item => item.GetProperty("Id").GetString() == "native-cybersex");
        Assert.Contains("cybersex", searched);
        Assert.Contains("Cyber Sex", searched);
    }

    [Fact]
    public async Task ClientApiV2_SearchRanksTheLibrarysSpellingAboveSongsThatOnlyMatchTheTypedWord()
    {
        var gateway = V2BatchGateway();
        gateway.Setup(item => item.GetProviderOrder(It.IsAny<allstarr.Providers.Contracts.ProviderCapabilityKind>())).Returns(["applemusic"]);
        gateway.Setup(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(["applemusic"]);
        gateway.Setup(item => item.StreamSearchAsync(It.IsAny<ProtocolExecutionContext>(), "cybersex", 20, true, true, true, true,
                It.IsAny<Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProtocolExecutionContext context, string query, int limit, bool songs, bool albums, bool artists, bool playlists,
                Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task> write, CancellationToken token) =>
            {
                await write("applemusic", new SearchResult
                {
                    Songs = [new Song { Id = "ext-applemusic-song-other", ExternalProvider = "applemusic", ExternalId = "other",
                        Title = "Cybersex", Artist = "Someone Else", Album = "Night", Duration = 180 }]
                }, [], token);
                return (IReadOnlyList<string>)[];
            });
        var spellings = new Mock<ILibrarySpellings>();
        spellings.Setup(item => item.RespellAsync(It.IsAny<ProtocolExecutionContext>(), "cybersex", It.IsAny<CancellationToken>()))
            .ReturnsAsync("Cyber Sex");
        using var factory = SearchV2Factory(gateway, request =>
        {
            const string song = """{"Items":[{"Id":"native-cybersex","Name":"Cyber Sex","Type":"Audio","Artists":["Doja Cat"],"Album":"Hot Pink","RunTimeTicks":1950000000}],"TotalRecordCount":1}""";
            var term = QueryHelpers.ParseQuery(request.RequestUri!.Query).FirstOrDefault(pair =>
                pair.Key.Equals("SearchTerm", StringComparison.OrdinalIgnoreCase)).Value.ToString();
            // The song's own details, read by id for its track. The media server knows only the spaced title, as
            // Jellyfin's own search does.
            return Json(200, term.Length == 0 || term == "Cyber Sex" ? song : """{"Items":[],"TotalRecordCount":0}""");
        }, services =>
        {
            services.RemoveAll<ILibrarySpellings>();
            services.AddSingleton(spellings.Object);
        });
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");

        using var response = await client.GetAsync("/allstarr/v1/search?q=cybersex&limit=20", HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        var library = V2Ids.TrackSource("native-cybersex");
        var service = V2Ids.TrackSource("ext-applemusic-song-other");
        string[] ids = [];
        // Snapshots arrive as sources answer; the last one that lists both songs is the ranking a client shows.
        while (await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)) is { } line)
        {
            var snapshot = JsonNode.Parse(line)!;
            var rows = snapshot["items"]!.AsArray().Select(row => row!["id"]!.GetValue<string>()).ToArray();
            if (rows.Contains(library) && rows.Contains(service)) ids = rows;
            if (snapshot["done"]?.GetValue<bool>() == true) break;
        }
        Assert.Equal(library, ids.FirstOrDefault());
    }

    [Theory]
    [InlineData("/Items?SearchTerm=metalica&IncludeItemTypes=Audio&Recursive=true&Limit=20&api_key=fixture-key", "Items")]
    [InlineData("/Search/Hints?SearchTerm=metalica&IncludeItemTypes=Audio&Limit=20&api_key=fixture-key", "SearchHints")]
    public async Task JellyfinSearch_AsksTheMediaServerForWhatTheServicesTakeAMisspeltSearchToMean(string path, string list)
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(),
            It.IsAny<int>(), null)).ReturnsAsync(new SearchResult
            {
                Reading = new("metalica", "metallica"),
                Songs = [new Song { Id = "ext-applemusic-song-one", ExternalProvider = "applemusic", ExternalId = "one", Title = "One", Artist = "Metallica", Duration = 447 }]
            });
        gateway.Setup(item => item.SearchPlaylistsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>())).ReturnsAsync([]);
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            if (BackendRoute(request) == "/Users/Me") return Json(200, """{"Id":"user-1"}""");
            var term = QueryHelpers.ParseQuery(request.RequestUri!.Query).FirstOrDefault(pair =>
                pair.Key.Equals("SearchTerm", StringComparison.OrdinalIgnoreCase)).Value.ToString();
            var rows = term == "metallica" ? """[{"Id":"native-fuel","Name":"Fuel","Type":"Audio","Artists":["Metallica"],"Album":"Reload","RunTimeTicks":2690000000}]""" : "[]";
            return Json(200, $$"""{"{{list}}":{{rows}},"TotalRecordCount":1}""");
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        // The listener's own song comes first, as it does when the name is typed right.
        Assert.Equal(["native-fuel", "ext-applemusic-song-one"], body.RootElement.GetProperty(list).EnumerateArray().Select(item => item.GetProperty("Id").GetString()));
    }

    [Fact]
    public async Task SubsonicSearch_AsksTheMediaServerForWhatTheServicesTakeAMisspeltSearchToMean()
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(),
            It.IsAny<int>(), It.IsAny<string?>())).ReturnsAsync(() => new SearchResult
            {
                Reading = new("metalica", "metallica"),
                Songs = [new Song { Id = "ext-applemusic-song-one", ExternalProvider = "applemusic", ExternalId = "one", Title = "One", Artist = "Metallica", Duration = 447 }]
            });
        using var factory = new ProtocolFactory("Subsonic", request =>
        {
            var query = QueryHelpers.ParseQuery(request.RequestUri!.Query);
            if (!request.RequestUri.AbsolutePath.Contains("search3", StringComparison.Ordinal)) return Json(200, """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
            var songs = query["query"] == "metallica" ? """[{"id":"own-fuel","title":"Fuel","artist":"Metallica","album":"Reload","duration":269}]""" : "[]";
            return Json(200, """{"subsonic-response":{"status":"ok","searchResult3":{"song":""" + songs + "}}}");
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        }, new Dictionary<string, string?> { ["Subsonic:EnableExternalPlaylists"] = "false" });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/rest/search3?u=listener&p=secret&v=1.16.1&c=fixture&f=json&query=metalica&songCount=20&albumCount=0&artistCount=0");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(["own-fuel", "ext-applemusic-song-one"], body.RootElement.GetProperty("subsonic-response").GetProperty("searchResult3")
            .GetProperty("song").EnumerateArray().Select(song => song.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task ClientApiV2_AMisspeltSearchFindsTheListenersOwnSongsOnceTheServicesAgreeOnTheName()
    {
        static SearchResult Answer(string service)
        {
            var result = new SearchResult
            {
                Songs = [new Song { Id = $"ext-{service}-song-one", ExternalProvider = service, ExternalId = "one", Title = "One", Artist = "Metallica", Album = "Justice", Duration = 447 }]
            };
            result.Listing = SearchListing.Of(result);
            return result;
        }
        var gateway = V2BatchGateway();
        gateway.Setup(item => item.GetProviderOrder(It.IsAny<allstarr.Providers.Contracts.ProviderCapabilityKind>())).Returns(["applemusic", "qobuz"]);
        gateway.Setup(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(["applemusic", "qobuz"]);
        gateway.Setup(item => item.StreamSearchAsync(It.IsAny<ProtocolExecutionContext>(), "metalica", 20, true, true, true, true,
                It.IsAny<Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProtocolExecutionContext context, string query, int limit, bool songs, bool albums, bool artists, bool playlists,
                Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task> write, CancellationToken token) =>
            {
                await write("applemusic", Answer("applemusic"), [], token);
                await write("qobuz", Answer("qobuz"), [], token);
                return (IReadOnlyList<string>)[];
            });
        var searched = new List<string>();
        using var factory = SearchV2Factory(gateway, request =>
        {
            const string song = """{"Items":[{"Id":"native-fuel","Name":"Fuel","Type":"Audio","Artists":["Metallica"],"Album":"Reload","RunTimeTicks":2690000000}],"TotalRecordCount":1}""";
            var term = QueryHelpers.ParseQuery(request.RequestUri!.Query).FirstOrDefault(pair =>
                pair.Key.Equals("SearchTerm", StringComparison.OrdinalIgnoreCase)).Value.ToString();
            lock (searched) searched.Add(term);
            // The media server knows no typos.
            return Json(200, term.Length == 0 || term == "metallica" ? song : """{"Items":[],"TotalRecordCount":0}""");
        });
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");

        using var response = await client.GetAsync("/allstarr/v1/search?q=metalica&limit=20", HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        JsonNode? last = null;
        while (await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)) is { } line) last = JsonNode.Parse(line);
        Assert.True(last!["done"]!.GetValue<bool>());
        Assert.Equal(V2Ids.TrackSource("native-fuel"), last["sections"]!["songs"]![0]!["id"]!.GetValue<string>());
        Assert.Single(searched, term => term == "metallica");
    }

    [Fact]
    public async Task ClientApi_SearchAsksForTheLibrarysSpellingWhileTheTypedWordIsStillBeingAnswered()
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetProviderOrder(It.IsAny<allstarr.Providers.Contracts.ProviderCapabilityKind>())).Returns([]);
        var index = new Mock<ILibraryIndexService>();
        index.Setup(item => item.FindKnownRecordingTracksAsync(It.IsAny<ProtocolExecutionContext>(),
                It.IsAny<IReadOnlyList<LibraryRecordingLookup>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>());
        var spellings = new Mock<ILibrarySpellings>();
        spellings.Setup(item => item.RespellAsync(It.IsAny<ProtocolExecutionContext>(), "cybersex", It.IsAny<CancellationToken>()))
            .ReturnsAsync("Cyber Sex");
        using var respelledAsked = new ManualResetEventSlim();
        var askedTogether = false;
        using var factory = ClientApiFactory(request =>
        {
            if (BackendRoute(request) == "/Users/Me") return Json(200, """{"Id":"listener"}""");
            if (BackendRoute(request) == "/System/Info/Public") return Json(200, """{"Id":"native-server"}""");
            if (BackendRoute(request) != "/Users/listener/Items") return Json(404, "{}");
            var term = QueryHelpers.ParseQuery(request.RequestUri!.Query).FirstOrDefault(pair =>
                pair.Key.Equals("SearchTerm", StringComparison.OrdinalIgnoreCase)).Value.ToString();
            const string song = """{"Items":[{"Id":"native-cybersex","Name":"Cyber Sex","Type":"Audio","Artists":["Doja Cat"],"Album":"Hot Pink","RunTimeTicks":1950000000}],"TotalRecordCount":1}""";
            // The song's own details, read by id for its track.
            if (term.Length == 0) return Json(200, song);
            if (term == "Cyber Sex")
            {
                respelledAsked.Set();
                return Json(200, song);
            }
            // The typed word's answer waits for the respelled search to arrive; asked one after the other, it never would.
            if (term == "cybersex") askedTogether = respelledAsked.Wait(TimeSpan.FromSeconds(10));
            return Json(200, """{"Items":[],"TotalRecordCount":0}""");
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
            services.RemoveAll<ILibraryIndexService>();
            services.AddSingleton(index.Object);
            services.RemoveAll<ILibrarySpellings>();
            services.AddSingleton(spellings.Object);
        });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");

        using var response = await client.GetAsync("/allstarr/v1/search?q=cybersex&types=songs", HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var listed = false;
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        while (await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)) is { } line)
        {
            listed |= line.Contains("native-cybersex", StringComparison.Ordinal);
            if (JsonNode.Parse(line)!["done"]?.GetValue<bool>() == true) break;
        }
        Assert.True(askedTogether, "The respelled search was asked only after the typed word's answer.");
        Assert.True(listed, "The song found by the library's spelling was not listed.");
    }
}
