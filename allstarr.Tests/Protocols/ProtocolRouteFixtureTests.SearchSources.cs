using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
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
    private const string SourcesLibrary = """
        {"Items":[{"Id":"native1","Name":"Good Ones","Type":"Audio","Artists":["Harbour Example"],"Album":"Quay","RunTimeTicks":2400000000,
        "MediaSources":[],"UserData":{"PlayCount":0}}]}
        """;

    [Fact]
    public async Task ClientApiV2_SearchCountsAServiceBelowTheCutAndNamingItListsItsRows()
    {
        // ArtistGrid's songs only contain the words, so every one ranks below the cut.
        var swamped = SourcesGateway(
            ("deezer", Enumerable.Range(1, 12).Select(index => SourcesSong("deezer", $"d{index}", "Good Ones", $"Band {index}", 180 + index * 5)).ToArray()),
            ("artistgrid", Enumerable.Range(1, 4).Select(index => SourcesSong("artistgrid", $"a{index}", $"All the good ones left {index}", "Otto Lark", 150 + index * 5)).ToArray()));

        var (all, searches) = await SourcesSearchAsync(swamped.Gateway, "q=good%20ones&limit=10", SourcesLibrary);

        Assert.Equal(["done", "items", "late", "matches", "providers", "revision", "sections", "sourceNames", "top"],
            all.AsObject().Select(pair => pair.Key).Order(StringComparer.Ordinal));
        Assert.Equal(10, all["items"]!.AsArray().Count);
        Assert.DoesNotContain(all["items"]!.AsArray(), hit => hit!["source"]!.GetValue<string>() == "artistgrid");
        Assert.Equal(4, SourcesCount(all, "artistgrid", "songs"));
        Assert.Equal(10, SourcesCount(all, "deezer", "songs"));
        Assert.Equal(1, SourcesCount(all, "jellyfin", "songs"));
        // Sections without hits are left out, and every counted id has its name.
        Assert.All(all["matches"]!.AsObject(), service => Assert.Equal("songs", Assert.Single(service.Value!.AsObject()).Key));
        AssertSourceNames(all, ("artistgrid", "ArtistGrid"), ("deezer", "Deezer"), ("jellyfin", "Jellyfin"));
        Assert.NotEmpty(searches);
        Assert.Null(Assert.Single(swamped.Asked));

        var (named, librarySearches) = await SourcesSearchAsync(swamped.Gateway, "q=good%20ones&limit=10&sources=artistgrid", SourcesLibrary);

        Assert.Equal(4, named["items"]!.AsArray().Count);
        Assert.All(named["items"]!.AsArray(), hit => Assert.Equal("artistgrid", hit!["source"]!.GetValue<string>()));
        Assert.Equal("""{"artistgrid":{"songs":4}}""", named["matches"]!.ToJsonString());
        AssertSourceNames(named, ("artistgrid", "ArtistGrid"));
        Assert.Equal(["artistgrid"], swamped.Asked.Last()!);
        Assert.Empty(librarySearches);
    }

    [Fact]
    public async Task ClientApiV2_SearchNamingTheLibraryListsOnlyLibraryRowsAndAsksNoService()
    {
        var services = SourcesGateway(("deezer", [SourcesSong("deezer", "d1", "Good Ones", "Band 1", 185)]));

        var (final, searches) = await SourcesSearchAsync(services.Gateway, "q=good%20ones&sources=jellyfin", SourcesLibrary);

        var hit = Assert.Single(final["items"]!.AsArray())!;
        Assert.Equal("jellyfin", hit["source"]!.GetValue<string>());
        Assert.Equal("native1", hit["track"]!["libraryItemId"]!.GetValue<string>());
        Assert.Equal("""{"jellyfin":{"songs":1}}""", final["matches"]!.ToJsonString());
        AssertSourceNames(final, ("jellyfin", "Jellyfin"));
        Assert.NotEmpty(searches);
        Assert.Empty(services.Asked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClientApiV2_SearchListsASongOfOneServiceReachedTwoWaysOnceAndCountsItForBoth(bool sameId)
    {
        // Both ways name the service's song alike. A song Allstarr knows also has one id from both, and then no alsoOn.
        var own = SourcesSong("deezer", "1", "Good Ones", "Band 1", 185);
        var relayed = SourcesSong("deezer-relay", "1", "Good Ones", "Band 1", 185);
        (own.Isrc, relayed.Isrc) = ("ZZEXA2600001", "ZZEXA2600001");
        if (sameId) relayed.Id = own.Id;
        var services = SourcesGateway(("deezer-relay", [relayed]), ("deezer", [own]), ("qobuz", [SourcesSong("qobuz", "9", "Good Ones", "Band 9", 230)]));

        var (final, _) = await SourcesSearchAsync(services.Gateway, "q=good%20ones&sources=deezer,deezer-relay", SourcesLibrary);

        var hit = Assert.Single(final["items"]!.AsArray())!;
        Assert.Equal(sameId ? [] : ["deezer", "deezer-relay"],
            (hit["alsoOn"]?.AsArray() ?? []).Select(copy => copy!["source"]!.GetValue<string>()).ToArray());
        Assert.Equal(2, final["matches"]!.AsObject().Count);
        Assert.Equal(1, SourcesCount(final, "deezer", "songs"));
        Assert.Equal(1, SourcesCount(final, "deezer-relay", "songs"));
        Assert.Equal(["deezer", "deezer-relay"], final["sourceNames"]!.AsObject().Select(pair => pair.Key).Order(StringComparer.Ordinal));

        // Either name alone brings the song back too.
        foreach (var name in new[] { "deezer", "deezer-relay" })
        {
            var (one, _) = await SourcesSearchAsync(services.Gateway, "q=good%20ones&sources=" + name, SourcesLibrary);
            Assert.Equal(name, Assert.Single(one["items"]!.AsArray())!["source"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task ClientApiV2_SearchNamingAServiceKeepsItsSongTheLibraryHolds()
    {
        var song = SourcesSong("deezer", "1", "Good Ones", "Harbour Example", 240);
        var services = SourcesGateway(("deezer", [song]));
        var index = new Mock<ILibraryIndexService>();
        index.Setup(item => item.FindKnownRecordingTracksAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<IReadOnlyList<LibraryRecordingLookup>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProtocolExecutionContext _, IReadOnlyList<LibraryRecordingLookup> lookups, CancellationToken _) =>
                (IReadOnlyDictionary<string, string>)lookups.Where(lookup => lookup.PublicId == song.Id).ToDictionary(lookup => lookup.PublicId, _ => "native1"));

        // Unnarrowed, the library's row leads and the service joins it, counted for both.
        var (all, _) = await SourcesSearchAsync(services.Gateway, "q=good%20ones&types=songs", SourcesLibrary, index.Object);
        var joined = Assert.Single(all["items"]!.AsArray())!;
        Assert.Equal(["jellyfin", "deezer"], joined["alsoOn"]!.AsArray().Select(copy => copy!["source"]!.GetValue<string>()));
        Assert.Equal(1, SourcesCount(all, "jellyfin", "songs"));
        Assert.Equal(1, SourcesCount(all, "deezer", "songs"));

        var (named, searches) = await SourcesSearchAsync(services.Gateway, "q=good%20ones&types=songs&sources=deezer", SourcesLibrary, index.Object);
        Assert.Equal("deezer", Assert.Single(named["items"]!.AsArray())!["source"]!.GetValue<string>());
        Assert.Equal("""{"deezer":{"songs":1}}""", named["matches"]!.ToJsonString());
        Assert.Empty(searches);
    }

    [Fact]
    public async Task ClientApiV2_SearchNamingAnUnknownServiceEndsEmpty()
    {
        var services = SourcesGateway(("deezer", [SourcesSong("deezer", "d1", "Good Ones", "Band 1", 185)]));

        var (final, searches) = await SourcesSearchAsync(services.Gateway, "q=good%20ones&sources=not-installed", SourcesLibrary);

        Assert.Empty(final["items"]!.AsArray());
        Assert.Empty(final["matches"]!.AsObject());
        Assert.Empty(final["sourceNames"]!.AsObject());
        Assert.Empty(searches);
    }

    [Fact]
    public async Task ClientApiV2_SearchForASongLinkAsksOnlyTheNamedServices()
    {
        var services = SourcesGateway(("deezer", [V2BatchSong("123")]), ("qobuz", [SourcesSong("qobuz", "9", "Stored song", "Stored artist", 200)]));
        var link = "q=" + Uri.EscapeDataString("https://www.deezer.com/track/123") + "&types=songs&sources=";

        // The link is read from its own service, then only Qobuz is searched for the song.
        var (elsewhere, searches) = await SourcesSearchAsync(services.Gateway, link + "qobuz", SourcesLibrary);
        Assert.Equal("qobuz", Assert.Single(elsewhere["items"]!.AsArray())!["source"]!.GetValue<string>());
        Assert.Equal(["qobuz"], Assert.Single(services.Asked)!);
        Assert.Empty(searches);

        var (library, _) = await SourcesSearchAsync(services.Gateway, link + "jellyfin", SourcesLibrary);
        Assert.Empty(library["items"]!.AsArray());
        Assert.Single(services.Asked);
    }

    [Theory]
    [InlineData("sources=")]
    [InlineData("sources=deezer,,qobuz")]
    [InlineData("sources=deezer,")]
    [InlineData("sources=Deezer")]
    [InlineData("sources=deezer%2Fsongs")]
    [InlineData("sources=deezer_relay")]
    [InlineData("sources=deezer&sources=qobuz")]
    [InlineData("sources=s1,s2,s3,s4,s5,s6,s7,s8,s9,s10,s11,s12,s13,s14,s15,s16,s17,s18,s19,s20,s21")]
    public async Task ClientApiV2_SearchRefusesMalformedSources(string sources)
    {
        var services = SourcesGateway();
        using var factory = SearchV2Factory(services.Gateway);
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");

        using var response = await client.GetAsync("/allstarr/v1/search?q=good&" + sources);

        await AssertClientApiError(response, 400, "invalid_request");
        Assert.Empty(services.Asked);
    }

    private static Song SourcesSong(string provider, string id, string title, string artist, int seconds) => new()
    {
        Id = $"ext-{provider}-song-{id}",
        Title = title,
        Artist = artist,
        Album = "Album " + id,
        Duration = seconds,
        ExternalProvider = provider,
        ExternalId = id
    };

    private static int? SourcesCount(JsonNode snapshot, string source, string section) => snapshot["matches"]![source]?[section]?.GetValue<int>();

    private static void AssertSourceNames(JsonNode snapshot, params (string Id, string Name)[] expected)
    {
        Assert.Equal(expected, snapshot["sourceNames"]!.AsObject().Select(pair => (pair.Key, pair.Value!.GetValue<string>())).OrderBy(pair => pair.Key, StringComparer.Ordinal));
        Assert.Equal(expected.Select(pair => pair.Id), snapshot["matches"]!.AsObject().Select(pair => pair.Key).Order(StringComparer.Ordinal));
    }

    // Answers as the gateway does: only the named services, each with at most limit songs. Asked has every call's names.
    private static (Mock<IProtocolProviderGateway> Gateway, ConcurrentQueue<string[]?> Asked) SourcesGateway(params (string Provider, Song[] Songs)[] services)
    {
        var asked = new ConcurrentQueue<string[]?>();
        var gateway = V2BatchGateway();
        gateway.Setup(item => item.GetProviderOrder(It.IsAny<ProviderCapabilityKind>())).Returns(["deezer", "deezer-relay", "qobuz", "artistgrid"]);
        gateway.Setup(item => item.StreamSearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProtocolExecutionContext context, string _, int limit, bool _, bool _, bool _, bool _,
                Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task> write, CancellationToken token) =>
            {
                asked.Enqueue(context.SearchSources?.ToArray());
                foreach (var (provider, songs) in services.Where(item => context.SearchSources?.Contains(item.Provider) != false))
                    await write(provider, new() { Songs = songs.Take(limit).ToList() }, [], token);
                return (IReadOnlyList<string>)[];
            });
        return (gateway, asked);
    }

    // The final snapshot, and the searches the media server got.
    private static async Task<(JsonNode Final, string[] LibrarySearches)> SourcesSearchAsync(Mock<IProtocolProviderGateway> gateway, string query,
        string library, ILibraryIndexService? index = null)
    {
        var searches = new ConcurrentQueue<string>();
        using var factory = SearchV2Factory(gateway, request =>
        {
            var asked = QueryHelpers.ParseQuery(request.RequestUri!.Query);
            if (asked.TryGetValue("SearchTerm", out var term)) searches.Enqueue(term.ToString());
            else if (!asked.ContainsKey("Ids")) return Json(200, """{"Items":[]}""");
            return Json(200, library);
        }, services =>
        {
            if (index == null) return;
            services.RemoveAll<ILibraryIndexService>();
            services.AddSingleton(index);
        });
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        using var response = await client.GetAsync("/allstarr/v1/search?" + query);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        var snapshots = SearchV2Lines(text);
        Assert.All(snapshots, snapshot => { Assert.NotNull(snapshot["matches"]); Assert.NotNull(snapshot["sourceNames"]); });
        Assert.True(snapshots[^1]["done"]!.GetValue<bool>());
        return (snapshots[^1], searches.ToArray());
    }
}
