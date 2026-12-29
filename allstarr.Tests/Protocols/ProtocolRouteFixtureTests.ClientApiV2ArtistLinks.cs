using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task ClientApiV2_ArtistLinksAdministratorCanCreateAndDeleteAHouseholdAnswer()
    {
        var access = new Mock<IBackendLibraryAccessResolver>();
        access.Setup(item => item.ResolveUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid owner, CancellationToken _) => new BackendLibraryAccessContext(
                new(ProtocolKind.Jellyfin, "primary", "listener", new(owner, "jellyfin", "primary", "listener", "Listener", true),
                    "fixture", DateTimeOffset.UtcNow.AddMinutes(1), default), new(true, [])));
        using var factory = ClientDetailsFactory(request => BackendRoute(request) switch
        {
            "/Users/Me" => Json(200, """{"Id":"listener","Policy":{"IsAdministrator":true}}"""),
            "/Users/listener/Items/artist1" => Json(200, """{"Id":"artist1","Type":"MusicArtist","Name":"Say Now"}"""),
            _ => Json(404, "{}")
        }, services =>
        {
            services.RemoveAll<IBackendLibraryAccessResolver>();
            services.AddSingleton(access.Object);
        });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        const string path = "/allstarr/v1/artists/artist1/links/ext-deezer-artist-1";
        using var put = await client.PutAsJsonAsync(path, new { same = true });
        put.EnsureSuccessStatusCode();
        using var saved = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
        Assert.Equal("household", Assert.Single(saved.RootElement.GetProperty("links").EnumerateArray()).GetProperty("scope").GetString());
        using var delete = await client.DeleteAsync(path);
        delete.EnsureSuccessStatusCode();
        using var cleared = JsonDocument.Parse(await delete.Content.ReadAsStringAsync());
        Assert.Empty(cleared.RootElement.GetProperty("links").EnumerateArray());
    }

    [Fact]
    public async Task ClientApiV2_AServiceArtistNamesTheLibraryArtistItIsOrCouldBe()
    {
        var access = new Mock<IBackendLibraryAccessResolver>();
        access.Setup(item => item.ResolveUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid owner, CancellationToken _) => new BackendLibraryAccessContext(
                new(ProtocolKind.Jellyfin, "primary", "listener", new(owner, "jellyfin", "primary", "listener", "Listener", false),
                    "fixture", DateTimeOffset.UtcNow.AddMinutes(1), default), new(true, ["music"])));
        var gateway = V2BatchGateway();
        var serviceArtist = new Artist { Id = "ext-deezer-artist-9", Name = "LIBRARY ARTIST", ExternalProvider = "deezer", ExternalId = "9" };
        gateway.Setup(item => item.GetStoredArtistAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "9")).ReturnsAsync(serviceArtist);
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "9")).ReturnsAsync([
            new Album { Id = "ext-deezer-album-7", Title = "Owned album (Deluxe)", Artist = "Library artist", ArtistId = "ext-deezer-artist-9" }]);
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), 0, 0, 20, null))
            .ReturnsAsync(new allstarr.Models.Search.SearchResult { Artists = [serviceArtist] });
        using var factory = ClientDetailsFactory(request => BackendRoute(request) switch
        {
            "/Users/Me" => Json(200, """{"Id":"listener"}"""),
            "/Artists" => Json(200, """{"Items":[{"Id":"artist1","Name":"Library artist"}]}"""),
            "/Users/listener/Items/artist1" => Json(200, """{"Id":"artist1","Type":"MusicArtist","Name":"Library artist","ImageTags":{"Primary":"face"}}"""),
            _ => Json(200, """{"Items":[]}""")
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
            services.RemoveAll<IBackendLibraryAccessResolver>();
            services.AddSingleton(access.Object);
        });
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var path = $"/allstarr/v1/artists/{V2Ids.Artist("ext-deezer-artist-9")}";
        async Task<JsonNode> ReadAsync(string url)
        {
            using var response = await client.GetAsync(url);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, text);
            return JsonNode.Parse(text)!;
        }

        // Only the name agrees, which never joins two artists: the page can ask.
        var unproven = await ReadAsync(path + "?include=albums");
        Assert.Null(unproven["libraryArtist"]);
        var could = Assert.Single(unproven["couldBe"]!.AsArray())!;
        Assert.Equal(V2Ids.Artist("artist1"), could["id"]!.GetValue<string>());
        Assert.Equal("artist1", could["libraryId"]!.GetValue<string>());
        Assert.Equal("Library artist", could["name"]!.GetValue<string>());
        Assert.NotNull(could["artwork"]);
        Assert.Equal("Same name. No shared songs yet.", could["reason"]!.GetValue<string>());

        // The library holds an album of the same distinctive title. Different acts share titles, so reading the page with
        // that album list proves nothing and saves no link.
        var principal = await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new BackendIdentityDescriptor("Jellyfin", "listener"));
        var databases = factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>();
        await using (var db = await databases.CreateDbContextAsync())
        {
            db.LibraryTracks.Add(new()
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = principal!.UserId,
                BackendLibraryId = "music",
                Protocol = "jellyfin",
                BackendInstanceId = "primary",
                BackendItemId = "song1",
                FilePath = "/music/song.flac",
                Title = "Owned song",
                Artist = "Library artist",
                AlbumArtist = "Library artist",
                Album = "Owned album",
                IndexedAt = DateTimeOffset.UtcNow,
                SourceModifiedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }
        var albumsShown = await ReadAsync(path + "?include=albums");
        Assert.Contains(albumsShown["albums"]!.AsArray(), album => album!["id"]!.GetValue<string>() == V2Ids.Album("ext-deezer-album-7"));
        Assert.Null(albumsShown["libraryArtist"]);
        Assert.Equal(V2Ids.Artist("artist1"), Assert.Single(albumsShown["couldBe"]!.AsArray())!["id"]!.GetValue<string>());
        Assert.Null((await ReadAsync(path))["libraryArtist"]);
        await using (var db = await databases.CreateDbContextAsync())
        {
            Assert.False(await db.ExternalMetadataSnapshots.AnyAsync(row => row.ResourceKind == "library-artist-album-link"));
            Assert.All(await db.ExternalMetadataSnapshots.Where(row => row.ResourceKind == "library-artist-index").ToArrayAsync(),
                row => Assert.Equal("[]", row.PayloadJson));
        }
        // The library artist's links list the pair as a question for a person, not as a link.
        var links = await ReadAsync("/allstarr/v1/artists/artist1/links");
        Assert.Empty(links["links"]!.AsArray());
        var candidate = Assert.Single(links["candidates"]!.AsArray())!;
        Assert.Equal(V2Ids.Artist("ext-deezer-artist-9"), candidate["id"]!.GetValue<string>());
        Assert.Equal("Same name. No shared songs yet.", candidate["reason"]!.GetValue<string>());

        // A person's answer decides it either way.
        using (var same = await client.PutAsJsonAsync("/allstarr/v1/artists/artist1/links/ext-deezer-artist-9", new { same = true }))
            same.EnsureSuccessStatusCode();
        var joined = await ReadAsync(path + "?include=albums");
        Assert.Equal("fix", joined["libraryArtist"]!["by"]!.GetValue<string>());
        Assert.Null(joined["couldBe"]);
        using var refuse = await client.PutAsJsonAsync("/allstarr/v1/artists/artist1/links/ext-deezer-artist-9", new { same = false });
        refuse.EnsureSuccessStatusCode();
        var apart = await ReadAsync(path + "?include=albums");
        Assert.Null(apart["libraryArtist"]);
        Assert.Null(apart["couldBe"]);
    }

    [Fact]
    public async Task ClientApiV2_ArtistLinksSaveAListenersAnswerAndSayWhyEachLinkStands()
    {
        var fixes = new List<LibraryArtistFix> { new("deezer", "namesake", false, true) };
        var links = new Mock<ILibraryArtistLinks>();
        links.Setup(item => item.ReadPartsAsync(It.IsAny<Guid>(), "Say Now", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ((IReadOnlyList<LibraryArtistLink>)[new("deezer", "1")], (IReadOnlyList<LibraryArtistFix>)fixes.ToArray()));
        // One library song shares an ISRC with the first Tidal artist, too few to tie them.
        links.Setup(item => item.ReadComparisonAsync(It.IsAny<Guid>(), "Say Now", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new LibraryArtistComparison(new([new("deezer", "1")], fixes.ToArray()), ["Brick By Brick"], 3,
                [new("tidal", "9", "Say Now", 1, ["Shared song"], true)]));
        // Candidates already tied or answered for are not offered again, whichever of a service's sources named them.
        links.Setup(item => item.ReadCandidatesAsync(It.IsAny<Guid>(), "Say Now", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new("tidal", "9", "Say Now", 0, [], true), new("spotiflac-deezer", "1", "Say Now", 0, [], true),
                new("deezer", "namesake", "Say Now", 0, [], true), new("deezer", "second account", "Say Now", 0, [], true),
                new("tidal", "10", "Say Now", 0, [], true), new("tidal", "11", "Say Now", 0, [], true)]);
        links.Setup(item => item.SetFixAsync(It.IsAny<Guid>(), "Say Now", "apple-musickit", "1680224047", true, It.IsAny<CancellationToken>()))
            .Callback(() => fixes.Add(new("apple-musickit", "1680224047", true, false))).ReturnsAsync(true);
        using var client = ArtistLinksClient(links.Object, out var factory);
        using (factory)
        {
            // Raw ids work as well as v2 ids, since apps still open artists by their older ids.
            using var response = await client.PutAsJsonAsync(
                $"/allstarr/v1/artists/{V2Ids.Artist("artist1")}/links/ext-apple-download-artist-1680224047", new { same = true });
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, body);
            using var json = JsonDocument.Parse(body);
            var shown = json.RootElement.GetProperty("links").EnumerateArray().ToArray();
            var songs = shown.Single(link => link.GetProperty("by").GetString() == "songs");
            Assert.Equal(V2Ids.Artist("ext-deezer-artist-1"), songs.GetProperty("id").GetString());
            Assert.Equal(JsonValueKind.Null, songs.GetProperty("scope").ValueKind);
            var fixedLink = shown.Single(link => link.GetProperty("by").GetString() == "fix");
            Assert.Equal("apple-musickit", fixedLink.GetProperty("source").GetString());
            Assert.Equal("you", fixedLink.GetProperty("scope").GetString());
            Assert.Equal(["ext-apple-download-artist-1680224047"], fixedLink.GetProperty("aliases").EnumerateArray().Select(value => value.GetString()));
            var notSame = Assert.Single(json.RootElement.GetProperty("notSame").EnumerateArray());
            Assert.Equal("household", notSame.GetProperty("scope").GetString());
            // Songs and people are the only reasons a link stands.
            Assert.Equal(2, shown.Length);
            Assert.All(shown, link => Assert.False(link.TryGetProperty("album", out _)));
            // Deezer already has its artist, so its other accounts are not offered; an untied service offers two at most.
            var offered = json.RootElement.GetProperty("candidates").EnumerateArray().ToArray();
            Assert.Equal(["ext-tidal-artist-9", "ext-tidal-artist-10"], offered.Select(item => item.GetProperty("aliases")[0].GetString()));
            var candidate = offered[0];
            Assert.Equal(V2Ids.Artist("ext-tidal-artist-9"), candidate.GetProperty("id").GetString());
            Assert.Equal(["ext-tidal-artist-9"], candidate.GetProperty("aliases").EnumerateArray().Select(value => value.GetString()));
            Assert.Equal("Say Now", candidate.GetProperty("name").GetString());
            Assert.Equal("Same name. No shared songs yet.", candidate.GetProperty("reason").GetString());
            // Songs with the same ISRC are counted for each artist; albums no service answered for are not compared.
            Assert.Equal(1, candidate.GetProperty("inCommon").GetProperty("songs").GetInt32());
            Assert.False(candidate.GetProperty("inCommon").TryGetProperty("albums", out _));
            Assert.Equal(0, offered[1].GetProperty("inCommon").GetProperty("songs").GetInt32());
            Assert.False(candidate.TryGetProperty("albums", out _));
            Assert.False(candidate.TryGetProperty("albumCount", out _));

            // A listener can't take back the household's answer, only override it for themselves.
            using var undo = await client.DeleteAsync("/allstarr/v1/artists/artist1/links/ext-deezer-artist-namesake");
            Assert.Equal(HttpStatusCode.Forbidden, undo.StatusCode);
            Assert.Equal("household_fix", JsonDocument.Parse(await undo.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());
            links.Verify(item => item.SetFixAsync(It.IsAny<Guid>(), It.IsAny<string>(), "deezer", "namesake", null, It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Fact]
    public async Task ClientApiV2_ALinkThatStandsByAnAlbumsSongsNamesTheAlbum()
    {
        var links = new Mock<ILibraryArtistLinks>();
        links.Setup(item => item.ReadComparisonAsync(It.IsAny<Guid>(), "Say Now", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LibraryArtistComparison(new([new("deezer", "1"), new("tidal", "9")], [])
            {
                Albums = [new("tidal", "9", "Brick By Brick")]
            }, ["Brick By Brick"], 12, []));
        links.Setup(item => item.ReadCandidatesAsync(It.IsAny<Guid>(), "Say Now", It.IsAny<CancellationToken>())).ReturnsAsync([]);
        using var client = ArtistLinksClient(links.Object, out var factory);
        using (factory)
        {
            var shown = JsonNode.Parse(await client.GetStringAsync("/allstarr/v1/artists/artist1/links"))!["links"]!.AsArray();
            // Apps that know only "songs" and "fix" keep working; the album says which songs.
            Assert.All(shown, link => Assert.Equal("songs", link!["by"]!.GetValue<string>()));
            Assert.False(shown.Single(link => link!["source"]!.GetValue<string>() == "deezer")!.AsObject().ContainsKey("album"));
            Assert.Equal("Brick By Brick", shown.Single(link => link!["source"]!.GetValue<string>() == "tidal")!["album"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task ClientApiV2_ArtistLinksNameMusicBrainzAndSayWhileTheyAreStillCompared()
    {
        var checking = true;
        LibraryArtistEvidence[] open = [];
        var links = new Mock<ILibraryArtistLinks>();
        links.Setup(item => item.ReadComparisonAsync(It.IsAny<Guid>(), "Say Now", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LibraryArtistComparison(new([new("deezer", "1"), new("tidal", "9"), new("qobuz", "4")], [new("qobuz", "4", true, true)])
            {
                MusicBrainz = [new("tidal", "9"), new("qobuz", "4")]
            }, [], 12, []));
        links.Setup(item => item.ReadCandidatesAsync(It.IsAny<Guid>(), "Say Now", It.IsAny<CancellationToken>())).ReturnsAsync(() => open);
        links.Setup(item => item.IsCheckingAsync(It.IsAny<Guid>(), "Say Now", It.IsAny<CancellationToken>())).ReturnsAsync(() => checking);
        using var client = ArtistLinksClient(links.Object, out var factory);
        using (factory)
        {
            var first = JsonNode.Parse(await client.GetStringAsync("/allstarr/v1/artists/artist1/links"))!;
            Assert.Equal(new Dictionary<string, string> { ["deezer"] = "songs", ["tidal"] = "musicbrainz", ["qobuz"] = "fix" },
                first["links"]!.AsArray().ToDictionary(link => link!["source"]!.GetValue<string>(), link => link!["by"]!.GetValue<string>()));
            Assert.True(first["checking"]!.GetValue<bool>());
            // Only a person can settle a service where anyone uploads, so nobody waits for that.
            open = [new("spotiflac-soundcloud", "77", "Say Now", 0, [], true)];
            Assert.False(JsonNode.Parse(await client.GetStringAsync("/allstarr/v1/artists/artist1/links"))!["checking"]!.GetValue<bool>());
            open = [.. open, new("spotify", "5", "Say Now", 0, [], true)];
            Assert.True(JsonNode.Parse(await client.GetStringAsync("/allstarr/v1/artists/artist1/links"))!["checking"]!.GetValue<bool>());
            checking = false;
            Assert.False(JsonNode.Parse(await client.GetStringAsync("/allstarr/v1/artists/artist1/links"))!["checking"]!.GetValue<bool>());
        }
    }

    [Fact]
    public async Task ClientApiV2_SameNamedArtistsComeWithWhatAPersonComparesThemByAndStillLinkNothing()
    {
        var access = new Mock<IBackendLibraryAccessResolver>();
        access.Setup(item => item.ResolveUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid owner, CancellationToken _) => new BackendLibraryAccessContext(
                new(ProtocolKind.Jellyfin, "primary", "listener", new(owner, "jellyfin", "primary", "listener", "Listener", false),
                    "fixture", DateTimeOffset.UtcNow.AddMinutes(1), default), new(true, ["music"])));
        var gateway = V2BatchGateway();
        var serviceArtist = new Artist
        {
            Id = "ext-deezer-artist-9",
            Name = "Library artist",
            ExternalProvider = "deezer",
            ExternalId = "9",
            Genres = ["Synthpop"]
        };
        gateway.Setup(item => item.GetStoredArtistAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "9")).ReturnsAsync(serviceArtist);
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), 0, 0, 20, null))
            .ReturnsAsync(new allstarr.Models.Search.SearchResult { Artists = [serviceArtist] });
        static Album ServiceAlbum(int number, string title, int? year, int songs, string artist = "Library artist") => new()
        {
            Id = $"ext-deezer-album-{number}",
            Title = title,
            Year = year,
            SongCount = songs,
            Artist = artist,
            ArtistId = "ext-deezer-artist-9",
            ExternalProvider = "deezer",
            ExternalId = number.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "9")).ReturnsAsync(() => new List<Album>
        {
            ServiceAlbum(1, "Lanterns Over Kelp (Deluxe Edition)", 2019, 14),
            ServiceAlbum(2, "Greatest Hits", 2024, 20),
            ServiceAlbum(3, "Tidepool Static", 2022, 10),
            ServiceAlbum(4, "Undated Reel", null, 5),
            ServiceAlbum(5, "Paper Harbors", 2016, 11),
            ServiceAlbum(6, "Glass Weather", 2021, 9),
            // The newest is a compilation it only appears on; its own albums come first.
            ServiceAlbum(7, "Harbor Lights Collection", 2025, 18, "Various Artists")
        });
        using var factory = ClientDetailsFactory(request => BackendRoute(request) switch
        {
            "/Users/Me" => Json(200, """{"Id":"listener"}"""),
            "/Artists" => Json(200, """{"Items":[{"Id":"artist1","Name":"Library artist"}]}"""),
            "/Users/listener/Items/artist1" => Json(200,
                """{"Id":"artist1","Type":"MusicArtist","Name":"Library artist","ImageTags":{"Primary":"face"},"Genres":["Dream Pop"]}"""),
            "/Users/listener/Items" when request.RequestUri!.Query.Contains("albumArtistIds=artist1", StringComparison.Ordinal) => Json(200,
                """{"Items":[{"Id":"album2","Type":"MusicAlbum","Name":"Greatest Hits","ProductionYear":2020,"ImageTags":{"Primary":"cover2"}},""" +
                """{"Id":"album1","Type":"MusicAlbum","Name":"Lanterns Over Kelp","ProductionYear":2018,"ImageTags":{"Primary":"cover1"}}],"TotalRecordCount":2}"""),
            _ => Json(200, """{"Items":[]}""")
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
            services.RemoveAll<IBackendLibraryAccessResolver>();
            services.AddSingleton(access.Object);
        });
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var principal = await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new BackendIdentityDescriptor("Jellyfin", "listener"));
        var databases = factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>();
        await using (var db = await databases.CreateDbContextAsync())
        {
            // Two albums the artist leads, one of a title many acts use, and a guest spot on someone else's album.
            foreach (var (item, album, albumArtist) in new[]
            {
                ("song1", "Lanterns Over Kelp", "Library artist"), ("song2", "Greatest Hits", "Library artist"), ("song3", "Tidepool Static", "Someone Else")
            })
                db.LibraryTracks.Add(new()
                {
                    Id = Guid.CreateVersion7(),
                    OwnerUserId = principal!.UserId,
                    BackendLibraryId = "music",
                    Protocol = "jellyfin",
                    BackendInstanceId = "primary",
                    BackendItemId = item,
                    FilePath = $"/music/{item}.flac",
                    Title = "Song on " + album,
                    Artist = "Library artist",
                    AlbumArtist = albumArtist,
                    Album = album,
                    IndexedAt = DateTimeOffset.UtcNow,
                    SourceModifiedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                });
            await db.SaveChangesAsync();
        }
        async Task<JsonNode> ReadAsync(string url)
        {
            using var response = await client.GetAsync(url);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, text);
            return JsonNode.Parse(text)!;
        }

        // The library artist's links: the same-named service artist with its albums, its own newest first and the undated
        // last, before albums it only appears on.
        var candidate = Assert.Single((await ReadAsync("/allstarr/v1/artists/artist1/links"))["candidates"]!.AsArray())!;
        Assert.Equal(V2Ids.Artist("ext-deezer-artist-9"), candidate["id"]!.GetValue<string>());
        Assert.Equal(7, candidate["albumCount"]!.GetValue<int>());
        Assert.Equal(87, candidate["songCount"]!.GetValue<int>());
        Assert.Equal(["Synthpop"], candidate["genres"]!.AsArray().Select(genre => genre!.GetValue<string>()));
        var albums = candidate["albums"]!.AsArray();
        Assert.Equal(["Greatest Hits", "Tidepool Static", "Glass Weather", "Lanterns Over Kelp (Deluxe Edition)"],
            albums.Select(album => album!["title"]!.GetValue<string>()));
        Assert.Equal([2024, 2022, 2021, 2019], albums.Select(album => album!["year"]!.GetValue<int>()));
        Assert.Equal(V2Ids.Album("ext-deezer-album-2"), albums[0]!["id"]!.GetValue<string>());
        Assert.All(albums, album => Assert.StartsWith(V2ArtworkUrls.PathPrefix, album!["artwork"]!["url"]!.GetValue<string>()));
        // A distinctive title both have is a hint; "Greatest Hits" and another act's album are not.
        Assert.Equal(["Lanterns Over Kelp"], candidate["inCommon"]!["albums"]!.AsArray().Select(title => title!.GetValue<string>()));
        Assert.Equal(0, candidate["inCommon"]!["songs"]!.GetValue<int>());
        Assert.Equal("Same name. No shared songs yet.", candidate["reason"]!.GetValue<string>());

        // The service artist's page: the library artist it could be, with the library's side of the comparison.
        var page = await ReadAsync($"/allstarr/v1/artists/{V2Ids.Artist("ext-deezer-artist-9")}?include=albums");
        Assert.Null(page["libraryArtist"]);
        var could = Assert.Single(page["couldBe"]!.AsArray())!;
        Assert.Equal(V2Ids.Artist("artist1"), could["id"]!.GetValue<string>());
        Assert.Equal(2, could["albumCount"]!.GetValue<int>());
        Assert.Equal(3, could["songCount"]!.GetValue<int>());
        Assert.Equal(["Dream Pop"], could["genres"]!.AsArray().Select(genre => genre!.GetValue<string>()));
        var owned = could["albums"]!.AsArray();
        Assert.Equal(["Greatest Hits", "Lanterns Over Kelp"], owned.Select(album => album!["title"]!.GetValue<string>()));
        Assert.Equal(V2Ids.Album("album2"), owned[0]!["id"]!.GetValue<string>());
        Assert.Equal(2020, owned[0]!["year"]!.GetValue<int>());
        Assert.NotNull(owned[0]!["artwork"]!["url"]);
        Assert.Equal(["Lanterns Over Kelp"], could["inCommon"]!["albums"]!.AsArray().Select(title => title!.GetValue<string>()));
        Assert.Equal(0, could["inCommon"]!["songs"]!.GetValue<int>());
        // Without the page's albums there is nothing to set the library's albums against.
        var plain = Assert.Single((await ReadAsync($"/allstarr/v1/artists/{V2Ids.Artist("ext-deezer-artist-9")}"))["couldBe"]!.AsArray())!;
        Assert.Null(plain["inCommon"]!["albums"]);
        Assert.Equal(2, plain["albumCount"]!.GetValue<int>());

        // None of these reads tied the two artists or saved an answer.
        Assert.Null((await ReadAsync($"/allstarr/v1/artists/{V2Ids.Artist("ext-deezer-artist-9")}?include=albums"))["libraryArtist"]);
        Assert.Empty((await ReadAsync("/allstarr/v1/artists/artist1/links"))["links"]!.AsArray());
        await using (var db = await databases.CreateDbContextAsync())
        {
            Assert.False(await db.ExternalMetadataSnapshots.AnyAsync(row => row.ResourceKind == "library-artist-album-link" || row.ResourceKind == "library-artist-fix"));
            Assert.All(await db.ExternalMetadataSnapshots.Where(row => row.ResourceKind == "library-artist-index").ToArrayAsync(),
                row => Assert.Equal("[]", row.PayloadJson));
        }
    }

    [Fact]
    public async Task ClientApiV2_ArtistLinksOfferAnArtistWhoseServiceIsSlowWithoutItsAlbumsAndWithinTheWait()
    {
        var links = new Mock<ILibraryArtistLinks>();
        links.Setup(item => item.ReadComparisonAsync(It.IsAny<Guid>(), "Say Now", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LibraryArtistComparison(new([new("qobuz", "7")], []) { Albums = [new("qobuz", "7", "Loose Tiles") { Via = "apple-musickit" }] },
                ["Brick By Brick"], 4, [new("tidal", "9", "Say Now", 1, ["Shared song"], true)]));
        links.Setup(item => item.ReadCandidatesAsync(It.IsAny<Guid>(), "Say Now", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new("tidal", "9", "Say Now", 0, [], true) { Genres = ["Synthpop"] }, new("deezer", "5", "Say Now", 0, [], true)]);
        var gateway = V2BatchGateway();
        var slow = new TaskCompletionSource<List<Album>>(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "tidal", "9")).Returns(slow.Task);
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "5")).ReturnsAsync(() => new List<Album>
        {
            new() { Id = "ext-deezer-album-50", Title = "Brick By Brick", Year = 2015, Artist = "Say Now" },
            new() { Id = "ext-deezer-album-51", Title = "Loose Tiles - EP", Year = 2014, Artist = "Say Now" },
            new() { Id = "ext-deezer-album-52", Title = "Greatest Hits", Year = 2013, Artist = "Say Now" }
        });
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "7")).ReturnsAsync(() => new List<Album>
        {
            new() { Id = "ext-qobuz-album-70", Title = "Loose Tiles", Artist = "Say Now" },
            new() { Id = "ext-qobuz-album-71", Title = "Greatest Hits", Artist = "Say Now" }
        });
        using var factory = ClientDetailsFactory(request => BackendRoute(request) switch
        {
            "/Users/Me" => Json(200, """{"Id":"listener"}"""),
            "/Users/listener/Items/artist1" => Json(200, """{"Id":"artist1","Type":"MusicArtist","Name":"Say Now"}"""),
            _ => Json(404, "{}")
        }, services =>
        {
            services.RemoveAll<ILibraryArtistLinks>();
            services.AddSingleton(links.Object);
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            // The slow service never answers during the read; the read does not wait for it past its budget.
            using var response = await client.GetAsync("/allstarr/v1/artists/artist1/links").WaitAsync(TimeSpan.FromSeconds(15));
            clock.Stop();
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, text);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), $"The read took {clock.Elapsed}.");
            var offered = JsonNode.Parse(text)!["candidates"]!.AsArray();
            var waiting = offered.Single(item => item!["source"]!.GetValue<string>() == "tidal")!.AsObject();
            Assert.False(waiting.ContainsKey("albums"));
            Assert.False(waiting.ContainsKey("albumCount"));
            Assert.False(waiting.ContainsKey("songCount"));
            Assert.Equal(["Synthpop"], waiting["genres"]!.AsArray().Select(genre => genre!.GetValue<string>()));
            Assert.Equal(1, waiting["inCommon"]!["songs"]!.GetValue<int>());
            Assert.False(waiting["inCommon"]!.AsObject().ContainsKey("albums"));
            var answered = offered.Single(item => item!["source"]!.GetValue<string>() == "deezer")!;
            Assert.Equal(3, answered["albumCount"]!.GetValue<int>());
            Assert.Equal(["Brick By Brick", "Loose Tiles - EP", "Greatest Hits"], answered["albums"]!.AsArray().Select(album => album!["title"]!.GetValue<string>()));
            Assert.Equal(["Brick By Brick"], answered["inCommon"]!["albums"]!.AsArray().Select(title => title!.GetValue<string>()));
            // A service that does not give its albums' song counts leaves the song count out.
            Assert.Null(answered["songCount"]);
            // What it has in common with the artist another service's albums already tied, and what tied that one.
            var linked = answered["inCommon"]!["linked"]!;
            Assert.Equal(("qobuz", 1), (linked["source"]!.GetValue<string>(), linked["albumCount"]!.GetValue<int>()));
            Assert.Equal(["Loose Tiles"], linked["albums"]!.AsArray().Select(title => title!.GetValue<string>()));
            Assert.False(waiting["inCommon"]!.AsObject().ContainsKey("linked"));
            var link = Assert.Single(JsonNode.Parse(text)!["links"]!.AsArray())!;
            Assert.Equal("Loose Tiles", link["album"]!.GetValue<string>());
            Assert.False(string.IsNullOrEmpty(link["albumFrom"]!.GetValue<string>()));
        }
        finally { slow.TrySetResult([]); }
    }

    [Theory]
    [InlineData("artist1", "not-a-service-artist", HttpStatusCode.BadRequest)]
    [InlineData("artist1", "ext-deezer-album-1", HttpStatusCode.BadRequest)]
    [InlineData("ext-deezer-artist-2", "ext-deezer-artist-1", HttpStatusCode.NotFound)]
    [InlineData("album1", "ext-deezer-artist-1", HttpStatusCode.NotFound)]
    public async Task ClientApiV2_ArtistLinksNeedALibraryArtistAndAServiceArtist(string library, string service, HttpStatusCode expected)
    {
        var links = new Mock<ILibraryArtistLinks>(MockBehavior.Strict);
        using var client = ArtistLinksClient(links.Object, out var factory);
        using (factory)
        {
            using var response = await client.PutAsJsonAsync($"/allstarr/v1/artists/{library}/links/{service}", new { same = false });
            Assert.Equal(expected, response.StatusCode);
        }
    }

    private static HttpClient ArtistLinksClient(ILibraryArtistLinks links, out ProtocolFactory factory)
    {
        factory = ClientDetailsFactory(request => BackendRoute(request) switch
        {
            "/Users/Me" => Json(200, """{"Id":"listener"}"""),
            "/Users/listener/Items/artist1" => Json(200, """{"Id":"artist1","Type":"MusicArtist","Name":"Say Now"}"""),
            "/Users/listener/Items/album1" => Json(200, """{"Id":"album1","Type":"MusicAlbum","Name":"Brick By Brick"}"""),
            _ => Json(404, "{}")
        }, services =>
        {
            services.RemoveAll<ILibraryArtistLinks>();
            services.AddSingleton(links);
        });
        var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        return client;
    }
}
