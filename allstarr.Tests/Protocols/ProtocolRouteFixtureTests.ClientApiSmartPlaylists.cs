using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Core.Protocols;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task ClientApiV2_SmartPlaylistsAreSavedReadAndKeptToTheirListener()
    {
        using var factory = ClientMixFactory(new Mock<IProtocolProviderGateway>());
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var input = new
        {
            name = "Forgotten hearts",
            rules = JsonNode.Parse("""{"all":[{"is":{"loved":true}},{"notInTheLast":{"lastplayed":90}}]}"""),
            sort = "random",
            limit = 50,
            timeZoneId = "UTC"
        };

        using var invalid = await client.PostAsJsonAsync("/allstarr/v1/smart-playlists",
            new { name = "Broken", rules = JsonNode.Parse("""{"all":[{"is":{"mood":"happy"}}]}""") });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("Unknown field", (await invalid.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());

        using var preview = await client.PostAsJsonAsync("/allstarr/v1/smart-playlists/preview", input);
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        var previewBody = await preview.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, previewBody.GetProperty("matched").GetInt32());
        Assert.Equal("Hearted, and last played not in the last 90 days", previewBody.GetProperty("description").GetString());

        using var created = await client.PostAsJsonAsync("/allstarr/v1/smart-playlists", input);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var playlist = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = playlist.GetProperty("id").GetString()!;
        Assert.StartsWith("sp_", id);
        Assert.StartsWith("pl_", playlist.GetProperty("playlistId").GetString());
        Assert.StartsWith("allstarr-vpl-", playlist.GetProperty("playlistLibraryId").GetString());
        Assert.Equal("""{"all":[{"is":{"loved":true}},{"notInTheLast":{"lastPlayed":90}}]}""", playlist.GetProperty("rules").GetRawText());

        using var list = await client.GetAsync("/allstarr/v1/smart-playlists");
        Assert.Equal(id, Assert.Single((await list.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("smartPlaylists").EnumerateArray()).GetProperty("id").GetString());
        await AssertV2LibraryConditionalAsync(client, "/allstarr/v1/smart-playlists", list);
        await AssertV2LibraryBatchAsync(client, "/allstarr/v1/smart-playlists", list);
        using var tracks = await client.GetAsync($"/allstarr/v1/smart-playlists/{id}/tracks");
        Assert.Equal(HttpStatusCode.OK, tracks.StatusCode);
        using var fields = await client.GetAsync("/allstarr/v1/smart-playlists/fields");
        Assert.Contains((await fields.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fields").EnumerateArray(),
            field => field.GetProperty("name").GetString() == "lastPlayed" && field.GetProperty("type").GetString() == "date");

        using var stale = await client.PutAsJsonAsync($"/allstarr/v1/smart-playlists/{id}", new
        {
            input.name,
            input.rules,
            expectedRevision = playlist.GetProperty("revision").GetInt64() + 5
        });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        client.DefaultRequestHeaders.Authorization = new("Bearer", "other-token");
        using var hidden = await client.GetAsync($"/allstarr/v1/smart-playlists/{id}");
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        using var notDeleted = await client.DeleteAsync($"/allstarr/v1/smart-playlists/{id}");
        Assert.Equal(HttpStatusCode.NotFound, notDeleted.StatusCode);

        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        using var deleted = await client.DeleteAsync($"/allstarr/v1/smart-playlists/{id}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var gone = await client.GetAsync($"/allstarr/v1/smart-playlists/{id}");
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }
}
