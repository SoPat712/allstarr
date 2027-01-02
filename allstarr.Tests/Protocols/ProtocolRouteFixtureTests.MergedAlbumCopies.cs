using System.Text.Json.Nodes;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    private const string SingleFile = "5e110c0de25a1b2c3d4e5f6a7b8c9d00", HeldFile = "5e110c0de25a1b2c3d4e5f6a7b8c9dff";

    // The library album holds "Oblivion"; the service's has "Genesis" before it and "Nightmusic" after it.
    private static Mock<IProtocolProviderGateway> AlbumWithGapsGateway()
    {
        Song At(int track, string title) => new()
        {
            Id = $"ext-deezer-song-{track}",
            ExternalProvider = "deezer",
            ExternalId = $"{track}",
            Title = title,
            Artist = "Grimes",
            Album = "Visions",
            AlbumId = "ext-deezer-album-9",
            CoverArtUrl = "https://covers.example.com/visions.jpg",
            DiscNumber = 1,
            Track = track,
            Duration = 200
        };
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Grimes Visions", 0, 10, 0, null))
            .ReturnsAsync(new SearchResult { Albums = [CatalogAlbum("9", "Visions")] });
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "9")).ReturnsAsync(() => new Album
        {
            Title = "Visions",
            Artist = "Grimes",
            Songs = [At(2, "Genesis"), At(3, "Oblivion"), At(4, "Nightmusic")]
        });
        gateway.Setup(item => item.ListPlayableSongsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<IReadOnlyList<Song>>()))
            .ReturnsAsync((ProtocolExecutionContext _, IReadOnlyList<Song> songs) => songs);
        return gateway;
    }

    // The library index names a copy of "Genesis" and of nothing else.
    private static Action<IServiceCollection> OwnsGenesis(IProtocolProviderGateway gateway, string copy) => services =>
    {
        Func<ProtocolExecutionContext, IReadOnlyList<LibraryRecordingLookup>, CancellationToken, IReadOnlyDictionary<string, string>> owned =
            (_, songs, _) => songs.Where(song => song.Facts?.Title == "Genesis").ToDictionary(song => song.PublicId, _ => copy);
        var index = new Mock<ILibraryIndexService>();
        index.Setup(item => item.ResolveKnownTracksAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<IReadOnlyList<LibraryRecordingLookup>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(owned);
        index.Setup(item => item.FindKnownRecordingTracksAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<IReadOnlyList<LibraryRecordingLookup>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(owned);
        services.RemoveAll<IProtocolProviderGateway>();
        services.AddSingleton(gateway);
        services.RemoveAll<ILibraryIndexService>();
        services.AddSingleton(index.Object);
    };

    private static ProtocolFactory JellyfinAlbumWithGaps(bool readable = true, string held = HeldFile) => new("Jellyfin", request =>
    {
        var route = BackendRoute(request);
        if (route == "/Users/Me") return Json(200, """{"Id":"user-1"}""");
        if (route == "/Users/user-1/Items/native-parent")
            return Json(200, """{"Id":"native-parent","Type":"MusicAlbum","Name":"Visions","AlbumArtist":"Grimes"}""");
        if (QueryHelpers.ParseQuery(request.RequestUri!.Query).ContainsKey("Ids"))
            return Json(200, readable
                ? $$$"""{"Items":[{"Id":"{{{SingleFile}}}","Name":"Genesis","Type":"Audio","Album":"Genesis","AlbumId":"single","AlbumPrimaryImageTag":"single-cover","ImageTags":{"Primary":"single-cover"},"IndexNumber":1,"ParentIndexNumber":1,"SortName":"0001 - 0001 - Genesis","UserData":{"PlayCount":7,"IsFavorite":true} }],"TotalRecordCount":1}"""
                : """{"Items":[],"TotalRecordCount":0}""");
        return Json(200, $$"""{"Items":[{"Id":"{{held}}","Name":"Oblivion","Type":"Audio","Album":"Visions","AlbumId":"native-parent","IndexNumber":3,"ParentIndexNumber":1}],"TotalRecordCount":1}""");
    }, OwnsGenesis(AlbumWithGapsGateway().Object, SingleFile));

    private static async Task<JsonObject[]> JellyfinAlbumRowsAsync(ProtocolFactory factory, string sort)
    {
        using var client = factory.CreateClient();
        var body = JsonNode.Parse(await client.GetStringAsync($"/Items?ParentId=native-parent&SortBy={sort}&api_key=fixture-key"))!;
        var rows = body["Items"]!.AsArray().Select(row => row!.AsObject()).ToArray();
        Assert.Equal(rows.Length, body["TotalRecordCount"]!.GetValue<int>());
        return rows;
    }

    [Theory]
    [InlineData("ParentIndexNumber,IndexNumber,SortName")]
    [InlineData("SortName")]
    public async Task JellyfinMergedAlbum_ASongOwnedOnAnotherReleaseIsTheListenersFileInItsPlace(string sort)
    {
        using var factory = JellyfinAlbumWithGaps();
        var rows = await JellyfinAlbumRowsAsync(factory, sort);

        Assert.Equal([SingleFile, HeldFile, "ext-deezer-song-4"], rows.Select(row => row["Id"]!.GetValue<string>()));
        var copy = rows[0];
        Assert.Equal(7, copy["UserData"]!["PlayCount"]!.GetValue<int>());
        Assert.Equal((1, 2), (copy["ParentIndexNumber"]!.GetValue<int>(), copy["IndexNumber"]!.GetValue<int>()));
        // The other release's name and cover would split the album in the app.
        foreach (var key in new[] { "Album", "AlbumId", "AlbumPrimaryImageTag" })
            Assert.Equal(rows[2][key]!.GetValue<string>(), copy[key]!.GetValue<string>());
        Assert.Null(copy["ImageTags"]!["Primary"]);
    }

    [Fact]
    public async Task JellyfinMergedAlbum_AFileTheListenerMayNotSeeStaysTheServicesSong()
    {
        using var factory = JellyfinAlbumWithGaps(readable: false);
        var rows = await JellyfinAlbumRowsAsync(factory, "ParentIndexNumber,IndexNumber");
        Assert.Equal(["ext-deezer-song-2", HeldFile, "ext-deezer-song-4"], rows.Select(row => row["Id"]!.GetValue<string>()));
    }

    [Fact]
    public async Task JellyfinMergedAlbum_AFileTheAlbumHoldsUnderAnotherTitleIsNotListedTwice()
    {
        using var factory = JellyfinAlbumWithGaps(held: SingleFile);
        var rows = await JellyfinAlbumRowsAsync(factory, "ParentIndexNumber,IndexNumber");
        Assert.Equal([SingleFile, "ext-deezer-song-4"], rows.Select(row => row["Id"]!.GetValue<string>()));
        Assert.Equal("native-parent", rows[0]["AlbumId"]!.GetValue<string>());
    }

    private ProtocolFactory SubsonicAlbumWithGaps(string format, string copy) => new("Subsonic", request =>
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/rest/ping.view") return Json(200, """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
        return path.Contains("getSong", StringComparison.Ordinal)
            ? CatalogNative(format,
                $$$"""{"subsonic-response":{"status":"ok","song":{"id":"{{{copy}}}","title":"Genesis","album":"Genesis","albumId":"single","parent":"single","coverArt":"single-cover","track":1,"discNumber":1,"playCount":7} } }""",
                $"""<subsonic-response xmlns="http://subsonic.org/restapi" status="ok"><song id="{copy}" title="Genesis" album="Genesis" albumId="single" parent="single" coverArt="single-cover" track="1" discNumber="1" playCount="7"/></subsonic-response>""")
            : CatalogNative(format,
                """{"subsonic-response":{"status":"ok","album":{"id":"native-album","name":"Visions","artist":"Grimes","songCount":1,"song":[{"id":"held","title":"Oblivion","track":3,"discNumber":1}]}}}""",
                """<subsonic-response xmlns="http://subsonic.org/restapi" status="ok"><album id="native-album" name="Visions" artist="Grimes" songCount="1"><song id="held" title="Oblivion" track="3" discNumber="1"/></album></subsonic-response>""");
    }, OwnsGenesis(AlbumWithGapsGateway().Object, copy));

    private static async Task<Dictionary<string, string?>[]> SubsonicAlbumRowsAsync(ProtocolFactory factory, string format, string id = "native-album")
    {
        using var client = factory.CreateClient();
        return ReadMergedCatalogRows(await client.GetStringAsync(
            $"/rest/getAlbum.view?u=fixture&p=secret&v=1.16.1&c=fixture&f={format}&id={id}"), format, "album", "song");
    }

    [Theory]
    [InlineData("json", "native-album", "held")]
    [InlineData("xml", "native-album", "held")]
    [InlineData("json", "ext-deezer-album-9", "ext-deezer-song-3")]
    [InlineData("xml", "ext-deezer-album-9", "ext-deezer-song-3")]
    public async Task SubsonicMergedAlbum_ASongOwnedOnAnotherReleaseIsTheListenersFileInItsPlace(string format, string album, string second)
    {
        using var factory = SubsonicAlbumWithGaps(format, "single-file");
        var rows = await SubsonicAlbumRowsAsync(factory, format, album);

        Assert.Equal(["single-file", second, "ext-deezer-song-4"], rows.Select(row => row["id"]));
        Assert.Equal("7", rows[0]["playCount"]);
        Assert.Equal(["Visions", "ext-deezer-album-9", "ext-deezer-album-9", "2", "1", "ext-deezer-song-2"],
            new[] { "album", "albumId", "parent", "track", "discNumber", "coverArt" }.Select(key => rows[0][key]));
    }

    [Theory]
    [InlineData("json")]
    [InlineData("xml")]
    public async Task SubsonicMergedAlbum_AFileTheAlbumHoldsUnderAnotherTitleIsNotListedTwice(string format)
    {
        using var factory = SubsonicAlbumWithGaps(format, "held");
        Assert.Equal(["held", "ext-deezer-song-4"], (await SubsonicAlbumRowsAsync(factory, format)).Select(row => row["id"]));
    }

    [Fact]
    public async Task ClientApiV2MergedAlbum_ASongOwnedOnAnotherReleaseIsTheListenersFileInItsPlace()
    {
        var songs = TwinSongs("deezer");
        var index = new Mock<ILibraryIndexService> { DefaultValue = DefaultValue.Mock };
        index.Setup(item => item.FindKnownRecordingTracksAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<IReadOnlyList<LibraryRecordingLookup>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProtocolExecutionContext _, IReadOnlyList<LibraryRecordingLookup> lookups, CancellationToken _) =>
                lookups.Where(song => song.PublicId == songs[1].Id).ToDictionary(song => song.PublicId, _ => "native1"));
        using var twins = await TwinClientAsync(TwinGateway([TwinAlbum("deezer", "7", songs)], "deezer"), songs, configure: services =>
        {
            services.RemoveAll<ILibraryIndexService>();
            services.AddSingleton(index.Object);
        });

        var missing = (await ReadAlbumAsync(twins, "album1"))["missingSongs"]!.AsArray();
        Assert.Equal(2, missing.Count);
        Assert.Equal("native1", missing[0]!["libraryItemId"]!.GetValue<string>());
        Assert.False(missing[0]!["isExternal"]!.GetValue<bool>());
        Assert.Equal((1, 2), (missing[0]!["disc"]!.GetValue<int>(), missing[0]!["track"]!.GetValue<int>()));
    }
}
