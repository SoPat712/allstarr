using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    private const string PageMusicBrainzId = "7d3a7b5c-2f0e-4a51-9c1d-0b6f4e8a9d21";
    private const string PageOtherMusicBrainzId = "c2b1f0aa-91d4-4e7b-8a35-5d2e6f7a8b90";

    [Fact]
    public async Task ClientApiV2_ArtistPageOfALibraryOnlyArtistShowsTheLibraryAlone()
    {
        var gateway = V2BatchGateway();
        using var factory = ArtistPageFactory(gateway, artistFields: ""","Overview":"A library biography." """,
            links: Mock.Of<ILibraryArtistLinks>());
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");

        var body = await ReadArtistPageAsync(client, "artist1");
        var page = body["page"]!;
        Assert.Equal(V2Ids.Artist("artist1"), body["artist"]!["id"]!.GetValue<string>());
        Assert.Equal(V2Ids.Artist("artist1"), page["artist"]!["id"]!.GetValue<string>());
        Assert.Equal("artist1", page["artist"]!["libraryId"]!.GetValue<string>());
        Assert.False(page["artist"]!["isExternal"]!.GetValue<bool>());
        Assert.NotNull(page["artist"]!["artwork"]);
        Assert.Equal("A library biography.", page["bio"]!.GetValue<string>());
        Assert.Equal([V2Ids.Artist("artist1")], page["ids"]!.AsArray().Select(id => id!.GetValue<string>()));
        Assert.Empty(page["services"]!.AsArray());
        Assert.Empty(page["similar"]!.AsArray());
        Assert.True(page["complete"]!.GetValue<bool>());
        // The library does not say what kind a release is and no service does either, so its releases stay albums, as the
        // media server lists them: a short one may just be partly held.
        Assert.Equal([V2Ids.Album("album3"), V2Ids.Album("album1"), V2Ids.Album("album2")],
            page["albums"]!.AsArray().Select(album => album!["id"]!.GetValue<string>()));
        Assert.All(page["albums"]!.AsArray(), album => Assert.Equal("album", album!["type"]!.GetValue<string>()));
        Assert.Empty(page["eps"]!.AsArray());
        Assert.Empty(page["singles"]!.AsArray());
        Assert.Equal([V2Ids.Album("album9")], page["appearsOn"]!.AsArray().Select(album => album!["id"]!.GetValue<string>()));
        Assert.Equal("native1", Assert.Single(page["topSongs"]!.AsArray())!["libraryItemId"]!.GetValue<string>());

        // The page is an addition: a read without it is as before, and the batch reads it too.
        using var plain = await client.GetAsync("/allstarr/v1/artists/artist1");
        Assert.False(JsonNode.Parse(await plain.Content.ReadAsStringAsync())!.AsObject().ContainsKey("page"));
        var batch = await ReadV2Batch(client, $"/allstarr/v1/artists/{V2Ids.Artist("artist1")}?include=page");
        Assert.Equal(200, batch["status"]!.GetValue<int>());
        Assert.True(JsonNode.DeepEquals(page, batch["body"]!["page"]));
    }

    [Fact]
    public async Task ClientApiV2_ArtistPageIsNotCompleteWhileTheArtistIsStillLookedForOnTheServices()
    {
        var comparing = true;
        var links = new Mock<ILibraryArtistLinks>();
        links.Setup(item => item.IsCheckingOrQueuedAsync(It.IsAny<Guid>(), "Library artist", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => comparing);
        using var factory = ArtistPageFactory(V2BatchGateway(), links: links.Object);
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");

        async Task<bool> CompleteAsync() => JsonNode.Parse(await client.GetStringAsync("/allstarr/v1/artists/artist1?include=page"))!
            ["page"]!["complete"]!.GetValue<bool>();

        Assert.False(await CompleteAsync());
        links.Verify(item => item.RequestAsync(It.IsAny<Guid>(), "Library artist", It.IsAny<CancellationToken>()), Times.Once);
        // It's over and nobody has the artist.
        comparing = false;
        Assert.True(await CompleteAsync());
    }

    [Fact]
    public async Task ClientApiV2_ArtistPageOfAServiceOnlyArtistJoinsItsOtherServicesIntoOneRowPerRelease()
    {
        var gateway = V2BatchGateway();
        var deezer = new Artist
        {
            Id = "ext-deezer-artist-9",
            Name = "Service artist",
            ExternalProvider = "deezer",
            ExternalId = "9",
            Genres = ["Pop"],
            Biography = "A service biography.",
            ImageUrl = "https://images.example.com/artist-9.jpg"
        };
        var qobuz = new Artist { Id = "ext-qobuz-artist-q9", Name = "Service artist", ExternalProvider = "qobuz", ExternalId = "q9" };
        gateway.Setup(item => item.GetStoredArtistAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "9")).ReturnsAsync(deezer);
        gateway.Setup(item => item.GetStoredArtistAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "q9")).ReturnsAsync(qobuz);
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "9")).ReturnsAsync(() =>
        [
            ServicePageAlbum("deezer", "7", "First album", 2021, 11, "album"),
            ServicePageAlbum("deezer", "8", "One song", 2023, 1, "single"),
            ServicePageAlbum("deezer", "5", "Summer Hits", 2022, 30, "compilation", "Various Artists")
        ]);
        // The same artist on another service shares First album, so it joins; its copy of that album is not a second row.
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Service artist", 0, 0, 20, null))
            .ReturnsAsync(new allstarr.Models.Search.SearchResult { Artists = [qobuz] });
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "q9")).ReturnsAsync(() =>
        [
            ServicePageAlbum("qobuz", "1", "First album", 2021, 11, "album"),
            ServicePageAlbum("qobuz", "2", "Second record", 2019, 5, "ep")
        ]);
        gateway.Setup(item => item.GetArtistTracksAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "9", 20)).ReturnsAsync(() => [V2BatchSong("known")]);
        gateway.Setup(item => item.GetSimilarArtistsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "9", 12)).ReturnsAsync(() =>
        [
            new Artist { Id = "ext-deezer-artist-77", Name = "Another act", ExternalProvider = "deezer", ExternalId = "77" },
            deezer
        ]);
        using var factory = ArtistPageFactory(gateway, libraryArtists: "");
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        await SeedV2DetailsAsync(factory, "listener", "known", personal: true);

        var service = V2Ids.Artist("ext-deezer-artist-9");
        var page = (await ReadArtistPageAsync(client, service))["page"]!;
        Assert.Equal(service, page["artist"]!["id"]!.GetValue<string>());
        Assert.True(page["artist"]!["isExternal"]!.GetValue<bool>());
        Assert.Equal("deezer", page["artist"]!["provider"]!["id"]!.GetValue<string>());
        Assert.Equal(["Pop"], page["artist"]!["genres"]!.AsArray().Select(genre => genre!.GetValue<string>()));
        Assert.Equal("A service biography.", page["bio"]!.GetValue<string>());
        Assert.Equal("ext-deezer-artist-9", ArtworkItem(page["artist"]!["artwork"]!["url"]!.GetValue<string>()));
        var services = page["services"]!.AsArray();
        Assert.Equal([(service, "id"), (V2Ids.Artist("ext-qobuz-artist-q9"), "albums")],
            services.Select(item => (item!["id"]!.GetValue<string>(), item["by"]!.GetValue<string>())));
        Assert.Equal(["ext-qobuz-artist-q9"], services[1]!["aliases"]!.AsArray().Select(alias => alias!.GetValue<string>()));
        Assert.Equal([service, V2Ids.Artist("ext-qobuz-artist-q9")], page["ids"]!.AsArray().Select(id => id!.GetValue<string>()));
        var album = Assert.Single(page["albums"]!.AsArray())!;
        Assert.Equal(V2Ids.Album("ext-deezer-album-7"), album["id"]!.GetValue<string>());
        Assert.Equal("deezer", album["provider"]!["id"]!.GetValue<string>());
        Assert.Equal(V2Ids.Album("ext-qobuz-album-2"), Assert.Single(page["eps"]!.AsArray())!["id"]!.GetValue<string>());
        Assert.Equal(V2Ids.Album("ext-deezer-album-8"), Assert.Single(page["singles"]!.AsArray())!["id"]!.GetValue<string>());
        Assert.Equal(V2Ids.Album("ext-deezer-album-5"), Assert.Single(page["appearsOn"]!.AsArray())!["id"]!.GetValue<string>());
        Assert.Single(page["topSongs"]!.AsArray());
        // The artist itself is not similar to itself.
        Assert.Equal(V2Ids.Artist("ext-deezer-artist-77"), Assert.Single(page["similar"]!.AsArray())!["id"]!.GetValue<string>());

        // The older spelling of the id opens the same page.
        var older = (await ReadArtistPageAsync(client, "ext-deezer-artist-9"))["page"]!;
        Assert.True(JsonNode.DeepEquals(page, older));
    }

    [Fact]
    public async Task ClientApiV2_ArtistPageJoinsALibraryArtistAndItsServiceArtistWhicheverIdIsAsked()
    {
        var gateway = V2BatchGateway();
        var deezer = new Artist
        {
            Id = "ext-deezer-artist-9",
            Name = "Library artist",
            ExternalProvider = "deezer",
            ExternalId = "9",
            Biography = "A service biography.",
            ImageUrl = "https://images.example.com/artist-9.jpg",
            ProviderIds = new() { ["MusicBrainzArtist"] = PageMusicBrainzId }
        };
        gateway.Setup(item => item.GetStoredArtistAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "9")).ReturnsAsync(deezer);
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "9")).ReturnsAsync(() =>
        [
            // The listener owns this album: the library's copy is the row, and the service says what kind it is.
            ServicePageAlbum("deezer", "7", "Library album", 2020, 12, "album", "Library artist"),
            ServicePageAlbum("deezer", "8", "Not owned yet", 2024, 2, "single", "Library artist"),
            ServicePageAlbum("deezer", "6", "Shared Stage", 2018, 14, "album", "Someone Else")
        ]);
        gateway.Setup(item => item.GetArtistTracksAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "9", 20)).ReturnsAsync(() =>
        [
            // The library has this song already; the other fills in after the library's own.
            ServicePageSong("owned", "Library song"), ServicePageSong("known", "Stored song")
        ]);
        gateway.Setup(item => item.GetStoredSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "known")).ReturnsAsync(() => ServicePageSong("known", "Stored song"));
        gateway.Setup(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "known")).ReturnsAsync(() => ServicePageSong("known", "Stored song"));
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), 0, 0, 20, null))
            .ReturnsAsync(new allstarr.Models.Search.SearchResult { Artists = [deezer] });
        // The library artist has no photo of its own, and the media server names the same MusicBrainz artist.
        using var factory = ArtistPageFactory(gateway, artistFields: $$""","ProviderIds":{"MusicBrainzArtist":"{{PageMusicBrainzId}}"} """, photo: false);
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        await SeedV2DetailsAsync(factory, "listener", "known", personal: true, ServicePageSong("known", "Stored song"));

        var library = V2Ids.Artist("artist1");
        var service = V2Ids.Artist("ext-deezer-artist-9");
        var asked = await ReadArtistPageAsync(client, service);
        // The read still answers for the id asked, and says which library artist it is and why.
        Assert.Equal(service, asked["artist"]!["id"]!.GetValue<string>());
        Assert.Equal("musicbrainz", asked["libraryArtist"]!["by"]!.GetValue<string>());
        var page = asked["page"]!;
        Assert.Equal(library, page["artist"]!["id"]!.GetValue<string>());
        Assert.False(page["artist"]!["isExternal"]!.GetValue<bool>());
        Assert.Equal("Library artist", page["artist"]!["name"]!.GetValue<string>());
        // No library photo, so a service's photo of the artist.
        Assert.Equal("ext-deezer-artist-9", ArtworkItem(page["artist"]!["artwork"]!["url"]!.GetValue<string>()));
        Assert.Equal("A service biography.", page["bio"]!.GetValue<string>());
        Assert.Equal([library, service], page["ids"]!.AsArray().Select(id => id!.GetValue<string>()));
        var known = Assert.Single(page["services"]!.AsArray())!;
        Assert.Equal(service, known["id"]!.GetValue<string>());
        Assert.Equal("musicbrainz", known["by"]!.GetValue<string>());
        // One row per release: the owned albums once each, as the library's copies, and kept as albums since no service
        // calls them anything else.
        Assert.Equal([V2Ids.Album("album3"), V2Ids.Album("album1"), V2Ids.Album("album2")], page["albums"]!.AsArray().Select(item => item!["id"]!.GetValue<string>()));
        Assert.All(page["albums"]!.AsArray(), item => Assert.False(item!["isExternal"]!.GetValue<bool>()));
        Assert.Empty(page["eps"]!.AsArray());
        Assert.Equal([V2Ids.Album("ext-deezer-album-8")], page["singles"]!.AsArray().Select(item => item!["id"]!.GetValue<string>()));
        Assert.Equal([V2Ids.Album("album9"), V2Ids.Album("ext-deezer-album-6")], page["appearsOn"]!.AsArray().Select(item => item!["id"]!.GetValue<string>()));
        // Library songs first, then the service song the library lacks; the one it has is not listed twice.
        var songs = page["topSongs"]!.AsArray();
        Assert.Equal(["Library song", "Stored song"], songs.Select(song => song!["title"]!.GetValue<string>()));
        Assert.Equal("native1", songs[0]!["libraryItemId"]!.GetValue<string>());
        Assert.True(songs[1]!["isExternal"]!.GetValue<bool>());

        // Asked by the library artist's id, it is the same page.
        var byLibrary = await ReadArtistPageAsync(client, library);
        Assert.Equal(library, byLibrary["artist"]!["id"]!.GetValue<string>());
        Assert.Null(byLibrary["libraryArtist"]);
        Assert.True(JsonNode.DeepEquals(page, byLibrary["page"]), byLibrary["page"]!.ToJsonString());

        // A person's "not the same" takes them apart again, whatever the ids say.
        using (var refuse = await client.PutAsJsonAsync("/allstarr/v1/artists/artist1/links/ext-deezer-artist-9", new { same = false }))
            refuse.EnsureSuccessStatusCode();
        var apart = (await ReadArtistPageAsync(client, library))["page"]!;
        Assert.Empty(apart["services"]!.AsArray());
        Assert.Equal([library], apart["ids"]!.AsArray().Select(id => id!.GetValue<string>()));
        var alone = await ReadArtistPageAsync(client, service);
        Assert.Null(alone["libraryArtist"]);
        Assert.Equal(service, alone["page"]!["artist"]!["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task ClientApiV2_ArtistPagesOfTwoArtistsWithTheSameNameStayApart()
    {
        var gateway = V2BatchGateway();
        // One namesake carries another MusicBrainz artist id; the other carries none. Neither shares a song with the library.
        var otherAct = new Artist
        {
            Id = "ext-deezer-artist-9",
            Name = "Library artist",
            ExternalProvider = "deezer",
            ExternalId = "9",
            ProviderIds = new() { ["MusicBrainzArtist"] = PageOtherMusicBrainzId }
        };
        var unknown = new Artist { Id = "ext-deezer-artist-8", Name = "Library Artist", ExternalProvider = "deezer", ExternalId = "8" };
        gateway.Setup(item => item.GetStoredArtistAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "9")).ReturnsAsync(otherAct);
        gateway.Setup(item => item.GetStoredArtistAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "8")).ReturnsAsync(unknown);
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), 0, 0, 20, null))
            .ReturnsAsync(new allstarr.Models.Search.SearchResult { Artists = [otherAct, unknown] });
        foreach (var id in new[] { "9", "8" })
            gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", id)).ReturnsAsync(() =>
            [
                // Even an album of the same title as one in the library joins nothing.
                ServicePageAlbum("deezer", "7" + id, "Library album", 2020, 12, "album", "Library artist"),
                ServicePageAlbum("deezer", "6" + id, "A namesake's record", 2017, 9, "album", "Library artist")
            ]);
        using var factory = ArtistPageFactory(gateway, artistFields: $$""","ProviderIds":{"MusicBrainzArtist":"{{PageMusicBrainzId}}"} """);
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var library = V2Ids.Artist("artist1");

        // A different MusicBrainz artist is a different act: nothing to ask, and its own page.
        var different = await ReadArtistPageAsync(client, V2Ids.Artist("ext-deezer-artist-9"));
        Assert.Null(different["libraryArtist"]);
        Assert.Null(different["couldBe"]);
        Assert.Equal(V2Ids.Artist("ext-deezer-artist-9"), different["page"]!["artist"]!["id"]!.GetValue<string>());
        Assert.True(different["page"]!["artist"]!["isExternal"]!.GetValue<bool>());
        Assert.DoesNotContain(library, different["page"]!["ids"]!.AsArray().Select(id => id!.GetValue<string>()));
        Assert.All(different["page"]!["albums"]!.AsArray(), album => Assert.True(album!["isExternal"]!.GetValue<bool>()));
        Assert.Equal(2, different["page"]!["albums"]!.AsArray().Count);

        // Only the name agrees: the page can ask a person, and stays the service artist's own.
        var sameName = await ReadArtistPageAsync(client, V2Ids.Artist("ext-deezer-artist-8"));
        Assert.Null(sameName["libraryArtist"]);
        Assert.Equal(library, Assert.Single(sameName["couldBe"]!.AsArray())!["id"]!.GetValue<string>());
        Assert.Equal(V2Ids.Artist("ext-deezer-artist-8"), sameName["page"]!["artist"]!["id"]!.GetValue<string>());
        Assert.Equal([V2Ids.Artist("ext-deezer-artist-8")], sameName["page"]!["ids"]!.AsArray().Select(id => id!.GetValue<string>()));
        Assert.All(sameName["page"]!["albums"]!.AsArray(), album => Assert.True(album!["isExternal"]!.GetValue<bool>()));

        // The library artist's links note both namesakes as questions for a person; its page holds neither, nor their records.
        using (var links = await client.GetAsync("/allstarr/v1/artists/artist1/links"))
            Assert.Equal(2, JsonNode.Parse(await links.Content.ReadAsStringAsync())!["candidates"]!.AsArray().Count);
        var own = (await ReadArtistPageAsync(client, library))["page"]!;
        Assert.Empty(own["services"]!.AsArray());
        Assert.Equal([library], own["ids"]!.AsArray().Select(id => id!.GetValue<string>()));
        Assert.Equal([V2Ids.Album("album3"), V2Ids.Album("album1"), V2Ids.Album("album2")], own["albums"]!.AsArray().Select(album => album!["id"]!.GetValue<string>()));
        Assert.Equal("native1", Assert.Single(own["topSongs"]!.AsArray())!["libraryItemId"]!.GetValue<string>());
    }

    [Fact]
    public async Task ClientApiV2_ArtistPageAnswersFromTheLibraryWhileASlowServiceIsStillAsked()
    {
        var gateway = V2BatchGateway();
        var deezer = new Artist
        {
            Id = "ext-deezer-artist-9",
            Name = "Library artist",
            ExternalProvider = "deezer",
            ExternalId = "9",
            ProviderIds = new() { ["MusicBrainzArtist"] = PageMusicBrainzId }
        };
        gateway.Setup(item => item.GetStoredArtistAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "9")).ReturnsAsync(deezer);
        var slow = new TaskCompletionSource<List<Album>>(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "9")).Returns(slow.Task);
        using var factory = ArtistPageFactory(gateway, artistFields: $$""","ProviderIds":{"MusicBrainzArtist":"{{PageMusicBrainzId}}"} """);
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var path = $"/allstarr/v1/artists/{V2Ids.Artist("ext-deezer-artist-9")}?include=page";
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using var first = await client.GetAsync(path).WaitAsync(TimeSpan.FromSeconds(30));
            clock.Stop();
            var text = await first.Content.ReadAsStringAsync();
            Assert.True(first.StatusCode == HttpStatusCode.OK, text);
            var waiting = JsonNode.Parse(text)!["page"]!;
            // The service has not answered: the page says so and shows what the library has.
            Assert.False(waiting["complete"]!.GetValue<bool>());
            Assert.Equal(V2Ids.Artist("artist1"), waiting["artist"]!["id"]!.GetValue<string>());
            Assert.Equal([V2Ids.Album("album3"), V2Ids.Album("album1"), V2Ids.Album("album2")], waiting["albums"]!.AsArray().Select(album => album!["id"]!.GetValue<string>()));
            Assert.Equal("musicbrainz", Assert.Single(waiting["services"]!.AsArray())!["by"]!.GetValue<string>());
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"The first read took {clock.Elapsed}.");

            slow.TrySetResult([ServicePageAlbum("deezer", "8", "Not owned yet", 2024, 2, "single", "Library artist")]);
            var page = (await ReadArtistPageAsync(client, V2Ids.Artist("ext-deezer-artist-9")))["page"]!;
            Assert.Contains(page["singles"]!.AsArray(), album => album!["id"]!.GetValue<string>() == V2Ids.Album("ext-deezer-album-8"));

            // Once gathered, a visit does not ask the services again.
            var asked = gateway.Invocations.Count(call => call.Method.Name == nameof(IProtocolProviderGateway.GetArtistAlbumsAsync));
            clock.Restart();
            using var warm = await client.GetAsync(path);
            clock.Stop();
            warm.EnsureSuccessStatusCode();
            Assert.Equal(asked, gateway.Invocations.Count(call => call.Method.Name == nameof(IProtocolProviderGateway.GetArtistAlbumsAsync)));
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"The warm read took {clock.Elapsed}.");
        }
        finally { slow.TrySetResult([]); }
    }

    // A page whose services are still being asked says so; the tests read until they have answered.
    private static async Task<JsonNode> ReadArtistPageAsync(HttpClient client, string id)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var response = await client.GetAsync($"/allstarr/v1/artists/{id}?include=page");
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, text);
            var body = JsonNode.Parse(text)!;
            if (body["page"]!["complete"]!.GetValue<bool>() || attempt == 100) return body;
            await Task.Delay(100);
        }
    }

    // The item an artwork address shows.
    private static string ArtworkItem(string url)
    {
        var key = url[V2ArtworkUrls.PathPrefix.Length..].Replace('-', '+').Replace('_', '/');
        return Encoding.UTF8.GetString(Convert.FromBase64String(key.PadRight(key.Length + (4 - key.Length % 4) % 4, '='))).Split('\n')[0];
    }

    private static Album ServicePageAlbum(string provider, string id, string title, int year, int songs, string type, string artist = "Service artist") => new()
    {
        Id = $"ext-{provider}-album-{id}",
        Title = title,
        Artist = artist,
        Year = year,
        SongCount = songs,
        ReleaseType = type,
        ExternalProvider = provider,
        ExternalId = id
    };

    private static Song ServicePageSong(string id, string title) => new()
    {
        Id = "ext-deezer-song-" + id,
        Title = title,
        Artist = "Library artist",
        ArtistId = "ext-deezer-artist-9",
        Album = "Not owned yet",
        AlbumId = "ext-deezer-album-8",
        Duration = 200,
        Container = "flac",
        ExternalProvider = "deezer",
        ExternalId = id
    };

    /// <summary>
    /// A media server with one artist, "Library artist" (artist1): an album, an EP and a single of its own, one album it
    /// only appears on, and one song.
    /// </summary>
    private static ProtocolFactory ArtistPageFactory(Mock<IProtocolProviderGateway> gateway, string artistFields = "", bool photo = true,
        string libraryArtists = """{"Id":"artist1","Name":"Library artist"}""", ILibraryArtistLinks? links = null)
    {
        var access = new Mock<IBackendLibraryAccessResolver>();
        access.Setup(item => item.ResolveUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid owner, CancellationToken _) => new BackendLibraryAccessContext(
                new(ProtocolKind.Jellyfin, "primary", "listener", new(owner, "jellyfin", "primary", "listener", "Listener", false),
                    "fixture", DateTimeOffset.UtcNow.AddMinutes(1), default), new(true, ["music"])));
        var artist = """{"Id":"artist1","Type":"MusicArtist","Name":"Library artist","Genres":["Dream Pop"]""" +
            (photo ? ""","ImageTags":{"Primary":"face"}""" : "") + artistFields + "}";
        return ClientDetailsFactory(request =>
        {
            var path = BackendRoute(request);
            if (path == "/Users/Me") return Json(200, """{"Id":"listener"}""");
            if (path == "/Artists") return Json(200, $$"""{"Items":[{{libraryArtists}}]}""");
            if (path == "/Users/listener/Items/artist1") return Json(200, artist);
            if (path != "/Users/listener/Items") return Json(200, """{"Items":[]}""");
            var query = QueryHelpers.ParseQuery(request.RequestUri!.Query);
            if (query.GetValueOrDefault("ids") == "artist1") return Json(200, $$"""{"Items":[{{artist}}]}""");
            if (query.ContainsKey("albumArtistIds"))
                return Json(200,
                    """{"Items":[{"Id":"album3","Type":"MusicAlbum","Name":"Lone song","ProductionYear":2022,"ChildCount":1,"AlbumArtists":[{"Name":"Library artist","Id":"artist1"}]},""" +
                    """{"Id":"album1","Type":"MusicAlbum","Name":"Library album","ProductionYear":2020,"ChildCount":12,"AlbumArtists":[{"Name":"Library artist","Id":"artist1"}],"ImageTags":{"Primary":"cover1"}},""" +
                    """{"Id":"album2","Type":"MusicAlbum","Name":"Short set","ProductionYear":2019,"ChildCount":5,"AlbumArtists":[{"Name":"Library artist","Id":"artist1"}]}],"TotalRecordCount":3}""");
            if (query.ContainsKey("contributingArtistIds"))
                return Json(200,
                    """{"Items":[{"Id":"album9","Type":"MusicAlbum","Name":"Friends and guests","ProductionYear":2021,"ChildCount":15,"AlbumArtists":[{"Name":"Someone Else","Id":"artist2"}]}]}""");
            return Json(200, V2LibrarySong);
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
            services.RemoveAll<IBackendLibraryAccessResolver>();
            services.AddSingleton(access.Object);
            if (links == null) return;
            services.RemoveAll<ILibraryArtistLinks>();
            services.AddSingleton(links);
        });
    }
}
