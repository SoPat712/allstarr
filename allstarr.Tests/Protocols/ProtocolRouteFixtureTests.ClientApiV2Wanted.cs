using System.Text.Json.Nodes;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task ClientApiV2_WantedListReadsAloneAndInBatch()
    {
        using var factory = ClientDetailsFactory(request => request.RequestUri!.AbsolutePath == "/Users/Me"
            ? Json(200, """{"Id":"listener","Name":"Music listener"}""") : Json(200, """{"Items":[]}"""));
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");

        var list = await ReadClientLyricsJsonAsync(client, "/allstarr/v1/me/wanted");

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"songs":[]}"""), list));
        await AssertV2ResourceRead(client, "/allstarr/v1/me/wanted", list);
        using var unknown = await client.PostAsync($"/allstarr/v1/me/wanted/{Guid.NewGuid():D}/retry", null);
        await AssertClientApiError(unknown, 404, "not_found");
    }
}
