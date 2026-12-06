using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Core.Capabilities;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Protocols;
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
    public async Task ClientApiV2_SearchReadsListedSongsBeforeTheFirstSnapshotIsDue()
    {
        // The snapshot clock never moves, so the first snapshot waits for both services. The services in turn wait until
        // the library song's details are read: only a read started as the library answered lets them answer at all.
        var detailsRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readEarly = false;
        var gateway = SearchV2Gateway();
        gateway.Setup(item => item.StreamSearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProtocolExecutionContext _, string _, int _, bool _, bool _, bool _, bool _,
                Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task> write, CancellationToken token) =>
            {
                try
                {
                    await detailsRead.Task.WaitAsync(TimeSpan.FromSeconds(2), token);
                    readEarly = true;
                }
                catch (TimeoutException) { }
                await write("deezer", new() { Songs = [V2BatchSong("known")] }, [], token);
                await write("qobuz", new(), [], token);
                return (IReadOnlyList<string>)[];
            });
        using var factory = SearchV2Factory(gateway, request =>
        {
            var query = QueryHelpers.ParseQuery(request.RequestUri!.Query);
            if (query.ContainsKey("SearchTerm"))
                return Json(200, """{"Items":[{"Id":"native1","Name":"Library song","Type":"Audio","Artists":["Library artist"],"Album":"Library album","RunTimeTicks":2000000000}]}""");
            if ((query.GetValueOrDefault("ids").ToString() + query.GetValueOrDefault("Ids").ToString()).Contains("native1", StringComparison.Ordinal))
                detailsRead.TrySetResult();
            return Json(200, V2LibrarySong);
        }, services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(new SimilarClock());
        });
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        await SeedClientDetailsAsync(factory, "listener", "known", personal: false);

        using var response = await client.GetAsync("/allstarr/v1/search?q=library%20song&limit=10&types=songs");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        Assert.True(readEarly, "The services answered only after their wait for the library song's details ran out.");
        var first = SearchV2Lines(text)[0];
        var songs = first["sections"]!["songs"]!.AsArray();
        Assert.Contains(songs, hit => hit!["track"]!["libraryItemId"]?.GetValue<string>() == "native1");
        Assert.Contains(songs, hit => hit!["track"]!["isExternal"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ClientApiV2_TheFirstSearchSnapshotDoesNotWaitForTheSongsFurtherDown()
    {
        // Thirty library songs. Reading the details of any after the first read is slow, and the second service answers
        // after the first snapshot is due.
        var ids = Enumerable.Range(1, 30).Select(index => $"song{index:00}").ToArray();
        var reads = new List<string[]>();
        var slept = 0;
        using var factory = SearchV2Factory(SearchV2Gateway(delayMs: 1100), request =>
        {
            var query = QueryHelpers.ParseQuery(request.RequestUri!.Query);
            if (query.ContainsKey("SearchTerm"))
                return Json(200, JsonSerializer.Serialize(new
                {
                    Items = ids.Select(id => new
                    {
                        Id = id,
                        Name = "Copper sky " + id,
                        Type = "Audio",
                        Artists = new[] { "Band " + id },
                        Album = "Album " + id,
                        RunTimeTicks = 2000000000
                    })
                }));
            var asked = (query.GetValueOrDefault("ids").ToString() + "," + query.GetValueOrDefault("Ids").ToString())
                .Split(',', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray();
            bool later;
            lock (reads)
            {
                if (asked.Length > 0 && (reads.Count == 0 || !asked.All(reads[0].Contains))) reads.Add(asked);
                later = reads.Count > 1 && !asked.All(reads[0].Contains);
            }
            if (later && Interlocked.Exchange(ref slept, 1) == 0) Thread.Sleep(1000);
            return Json(200, JsonSerializer.Serialize(new
            {
                Items = asked.Select(id => new
                {
                    Id = id,
                    Type = "Audio",
                    Name = "Copper sky " + id,
                    ArtistItems = new[] { new { Name = "Band " + id, Id = "artist-" + id } },
                    AlbumArtists = new[] { new { Name = "Band " + id, Id = "artist-" + id } },
                    Album = "Album " + id,
                    AlbumId = "album-" + id,
                    RunTimeTicks = 2000000000,
                    UserData = new { IsFavorite = false },
                    MediaSources = new[] { new { Container = "flac", Bitrate = 1000000 } }
                })
            }));
        });
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");

        using var response = await client.GetAsync("/allstarr/v1/search?q=copper%20sky&limit=40&types=songs");
        var text = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        var lines = SearchV2Lines(text);
        string[] Listed(JsonNode line) => line["sections"]!["songs"]!.AsArray()
            .Select(hit => hit!["track"]!["libraryItemId"]!.GetValue<string>()).ToArray();
        var seen = string.Join(" | ", lines.Select(line => $"{line["revision"]} done={line["done"]}: {string.Join(",", Listed(line))}")) +
            " || reads: " + string.Join(" | ", reads.Select(read => string.Join(",", read)));
        // The songs ranked first are read on their own, and the first snapshot lists them without waiting for the rest.
        var firstRead = reads[0];
        Assert.True(firstRead.Length == 12, seen);
        var first = lines.First(line => Listed(line).Length > 0);
        Assert.False(first["done"]!.GetValue<bool>(), seen);
        Assert.True(firstRead.Order(StringComparer.Ordinal).SequenceEqual(Listed(first).Order(StringComparer.Ordinal)), seen);
        // The songs further down join once read; the last snapshot lists them all, the first twelve still first.
        var last = Listed(lines[^1]);
        Assert.True(lines[^1]["done"]!.GetValue<bool>(), seen);
        Assert.True(ids.SequenceEqual(last.Order(StringComparer.Ordinal)), seen);
        Assert.True(last.Take(12).Order(StringComparer.Ordinal).SequenceEqual(firstRead.Order(StringComparer.Ordinal)), seen);
    }

    [Fact]
    public async Task ClientApiV2_SearchListsASongBeforeItsMatchIsWeighedAgainstTheLibrary()
    {
        // Weighing the stored song's match needs the listener's playable services, which answer only once the test has
        // seen the song listed. A search that weighed the match before listing the song waits until that runs out.
        var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ranOut = false;
        var gateway = SearchV2Gateway(new() { Songs = [V2BatchSong("known")] });
        gateway.Setup(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProviderActorContext _, CancellationToken token) =>
            {
                try { await listed.Task.WaitAsync(TimeSpan.FromSeconds(2), token); }
                catch (TimeoutException) { ranOut = true; }
                return (IReadOnlyList<string>)["deezer"];
            });
        using var factory = SearchV2Factory(gateway, _ => Json(200, """{"Items":[]}"""));
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        await SeedClientDetailsAsync(factory, "listener", "known", personal: false);

        using var response = await client.GetAsync("/allstarr/v1/search?q=stored&limit=20&types=songs", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        var lines = new List<JsonNode>();
        JsonNode? first = null;
        while (await reader.ReadLineAsync() is { } line)
        {
            if (line.Length == 0) continue;
            var snapshot = JsonNode.Parse(line)!;
            lines.Add(snapshot);
            if (first == null && snapshot["sections"]!["songs"]!.AsArray().Count > 0)
            {
                first = snapshot;
                listed.TrySetResult();
            }
        }

        Assert.NotNull(first);
        Assert.False(ranOut, "The song was listed only after its match was weighed: " + string.Join(" | ", lines.Select(line => line.ToJsonString())));
        Assert.False(first["done"]!.GetValue<bool>());
        // The first listing already carries what an app needs to show the song; the match is its stored decision.
        var early = Assert.Single(first["sections"]!["songs"]!.AsArray())!["track"]!;
        Assert.Contains(early["aliases"]!.AsArray(), alias => alias!.GetValue<string>().Contains("known", StringComparison.Ordinal));
        foreach (var field in new[] { "saved", "keep", "lyrics" })
            Assert.NotNull(early[field]);
        Assert.Equal("accepted", early["match"]!["state"]!.GetValue<string>());
        // The last snapshot has the song read in full.
        var last = lines[^1];
        Assert.True(last["done"]!.GetValue<bool>());
        var full = Assert.Single(last["sections"]!["songs"]!.AsArray())!["track"]!;
        Assert.Equal(early["id"]!.GetValue<string>(), full["id"]!.GetValue<string>());
        Assert.Equal("accepted", full["match"]!["state"]!.GetValue<string>());
        gateway.Verify(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    [Fact]
    public async Task ClientApiV2_AStreamedSongsArtistOpensTheLibraryArtistUntilSomeoneSaysItIsAnother()
    {
        var access = new Mock<IBackendLibraryAccessResolver>();
        access.Setup(item => item.ResolveUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid owner, CancellationToken _) => new BackendLibraryAccessContext(
                new(ProtocolKind.Jellyfin, "primary", "listener", new(owner, "jellyfin", "primary", "listener", "Listener", false),
                    "fixture", DateTimeOffset.UtcNow.AddMinutes(1), default), new(true, ["music"])));
        var gateway = V2BatchGateway();
        using var factory = ClientDetailsFactory(request => request.RequestUri!.AbsolutePath switch
        {
            "/Users/Me" => Json(200, """{"Id":"listener"}"""),
            "/Artists" => Json(200, """{"Items":[{"Id":"artist1","Name":"STORED ARTIST"},{"Id":"artist2","Name":"Someone else"}]}"""),
            "/Users/listener/Items/artist1" => Json(200, """{"Id":"artist1","Type":"MusicArtist","Name":"STORED ARTIST"}"""),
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
        await SeedClientDetailsAsync(factory, "listener", "1", personal: false, V2BatchSong("1"));
        async Task<JsonNode> ArtistAsync()
        {
            using var response = await client.GetAsync($"/allstarr/v1/tracks/{V2Ids.TrackSource("ext-deezer-song-1")}");
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, text);
            return JsonNode.Parse(text)!["track"]!["artists"]![0]!;
        }

        // Same name, nobody said otherwise: Go to Artist opens the library artist.
        Assert.Equal(V2Ids.Artist("artist1"), (await ArtistAsync())["id"]!.GetValue<string>());
        // An answer about a different service artist of that name changes nothing for this one.
        using (var other = await client.PutAsJsonAsync("/allstarr/v1/artists/artist1/links/ext-deezer-artist-8", new { same = false }))
            other.EnsureSuccessStatusCode();
        Assert.Equal(V2Ids.Artist("artist1"), (await ArtistAsync())["id"]!.GetValue<string>());
        // "Not the same" for this one keeps its own page, named by its service.
        using (var refuse = await client.PutAsJsonAsync("/allstarr/v1/artists/artist1/links/ext-deezer-artist-9", new { same = false }))
            refuse.EnsureSuccessStatusCode();
        var apart = await ArtistAsync();
        Assert.Equal(V2Ids.Artist("ext-deezer-artist-9"), apart["id"]!.GetValue<string>());
        Assert.Equal("deezer", apart["provider"]!["id"]!.GetValue<string>());
    }
}
