using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    private const string MistakesPlaylistId = "4383a46d8bcac3be2ef9385053ea18df";
    private const string MistakesSongA = "4383a46d8bcac3be2ef9385053ea18aa";
    private const string MistakesSongB = "4383a46d8bcac3be2ef9385053ea18bb";

    [Fact]
    public async Task JellyfinWritablePlaylist_RefusesABodyThatIsNotJsonOrHasANullIdAsTheClientsMistake()
    {
        using var factory = MixedPlaylistMistakesFactory(new List<(string Id, string Entry)>());
        using var client = factory.CreateClient();
        await SeedMixedPlaylistUserAsync(factory, "jellyfin", "user-1");
        var nested = string.Concat(Enumerable.Repeat("{\"a\":", 2000)) + "1" + new string('}', 2000);
        foreach (var (path, body) in new[]
                 {
                     ("/Playlists", "{bad"),
                     ("/Playlists", "hello"),
                     ("/Playlists", nested),
                     ("/Playlists", """{"Name":"x","Ids":[null],"UserId":"user-1"}"""),
                     ("/Playlists", """{"Name":"x","Ids":[1],"UserId":"user-1"}"""),
                     ($"/Playlists/{MistakesPlaylistId}", "{bad")
                 })
        {
            using var response = await client.PostAsync(path + "?api_key=fixture-key", new StringContent(body, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    [Fact]
    public async Task JellyfinMixedPlaylist_RemovesALibrarySongAddedTwiceUnderOneEntry()
    {
        var backend = new List<(string Id, string Entry)>();
        using var factory = MixedPlaylistMistakesFactory(backend);
        using var client = factory.CreateClient();
        await SeedMixedPlaylistUserAsync(factory, "jellyfin", "user-1");
        using (var created = await client.PostAsync("/Playlists?api_key=fixture-key", new StringContent(
                   $$"""{"Name":"Mixed","IsPublic":true,"UserId":"user-1","Ids":["{{MistakesSongA}}","{{MistakesSongB}}","ext-deezer-song-A"]}""",
                   Encoding.UTF8, "application/json")))
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        // The media server gives the repeated song the entry id its first copy has.
        using (var added = await client.PostAsync($"/Playlists/{MistakesPlaylistId}/Items?api_key=fixture-key&Ids={MistakesSongA}&UserId=user-1", null))
            Assert.Equal(HttpStatusCode.NoContent, added.StatusCode);
        Assert.Equal(2, backend.Count(row => row.Id == MistakesSongA));
        var entry = backend.First(row => row.Id == MistakesSongA).Entry;

        using var removed = await client.DeleteAsync($"/Playlists/{MistakesPlaylistId}/Items?api_key=fixture-key&EntryIds={entry}");

        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.DoesNotContain(backend, row => row.Id == MistakesSongA);
        using var read = await client.GetAsync($"/Playlists/{MistakesPlaylistId}/Items?api_key=fixture-key&UserId=user-1");
        var ids = JsonNode.Parse(await read.Content.ReadAsStringAsync())!["Items"]!.AsArray().Select(item => item!["Id"]!.GetValue<string>()).ToArray();
        Assert.Equal([MistakesSongB, "ext-deezer-song-A"], ids);
    }

    // An entry's id is its song's id at Jellyfin, so Jellify sends that one. A service song's entry has an id of its own.
    [Fact]
    public async Task JellyfinMixedPlaylist_RemovesAServiceSongNamedByItsOwnId()
    {
        var backend = new List<(string Id, string Entry)>();
        using var factory = MixedPlaylistMistakesFactory(backend);
        using var client = factory.CreateClient();
        await SeedMixedPlaylistUserAsync(factory, "jellyfin", "user-1");
        using (var created = await client.PostAsync("/Playlists?api_key=fixture-key", new StringContent(
                   $$"""{"Name":"Mixed","IsPublic":true,"UserId":"user-1","Ids":["{{MistakesSongA}}","ext-deezer-song-A"]}""",
                   Encoding.UTF8, "application/json")))
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        using var removed = await client.DeleteAsync($"/Playlists/{MistakesPlaylistId}/Items?api_key=fixture-key&entryIds=ext-deezer-song-A");

        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        using var read = await client.GetAsync($"/Playlists/{MistakesPlaylistId}/Items?api_key=fixture-key&UserId=user-1");
        Assert.Equal([MistakesSongA], JsonNode.Parse(await read.Content.ReadAsStringAsync())!["Items"]!.AsArray().Select(item => item!["Id"]!.GetValue<string>()));
    }

    // A media server that, like Jellyfin 12, gives a song already in the playlist the entry id of its first copy.
    private static ProtocolFactory MixedPlaylistMistakesFactory(List<(string Id, string Entry)> backend)
    {
        var sequence = 0;
        string Entry(string id) => backend.FirstOrDefault(row => row.Id == id).Entry ?? $"{++sequence:x32}";
        var gateway = MixedPlaylistGateway();
        return new ProtocolFactory("Jellyfin", request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
            if (path == "/Users/Me") return Json(200, """{"Id":"user-1","Name":"Owner"}""");
            if (path == "/Playlists" && request.Method == HttpMethod.Post)
            {
                var dto = JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!;
                foreach (var id in dto["Ids"]!.AsArray().Select(id => id!.GetValue<string>())) backend.Add((id, Entry(id)));
                return Json(200, $$"""{"Id":"{{MistakesPlaylistId}}"}""");
            }
            if (path == $"/Playlists/{MistakesPlaylistId}/Items" && request.Method == HttpMethod.Post)
            {
                foreach (var id in query.GetValueOrDefault("Ids").ToString().Split(',', StringSplitOptions.RemoveEmptyEntries))
                    backend.Add((id, Entry(id)));
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (path == $"/Playlists/{MistakesPlaylistId}/Items" && request.Method == HttpMethod.Delete)
            {
                var removed = query["EntryIds"].ToString().Split(',');
                backend.RemoveAll(row => removed.Contains(row.Entry));
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (path == $"/Playlists/{MistakesPlaylistId}") return new HttpResponseMessage(HttpStatusCode.NoContent);
            var rows = string.Join(',', backend.Select(row =>
                $$"""{ "Id": "{{row.Id}}", "PlaylistItemId": "{{row.Entry}}", "Name": "Native", "Type": "Audio" }"""));
            return Json(200, $$"""{"Items":[{{rows}}],"TotalRecordCount":{{backend.Count}},"StartIndex":0}""");
        }, services => ConfigureMixedPlaylists(services, gateway, MistakesPlaylistId));
    }
}
