using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    // A new installation keeps no media-server key unless library scans were turned on during setup. The media server
    // then answers Allstarr's own item lookup with "unauthorized", and the music check must ask with the listener's
    // sign-in instead of refusing every library song.
    [Theory]
    [InlineData("header")]
    [InlineData("address")]
    public async Task JellyfinLibrarySongPlaysWithoutAMediaServerKeyOfAllstarrsOwn(string credential)
    {
        const string song = "00112233445566778899aabbccddeeff";
        const string token = "listener-token";
        var item = $$"""{"Id":"{{song}}","Name":"Fixture Track","Type":"Audio","MediaType":"Audio"}""";
        var lookups = new List<bool>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            // Like Jellyfin: only a signed-in caller may read items or itself.
            var signedIn = request.Headers.ToString().Contains(token, StringComparison.Ordinal) ||
                request.RequestUri!.Query.Contains(token, StringComparison.Ordinal);
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/Items") lookups.Add(signedIn);
            if (!signedIn) return Json(StatusCodes.Status401Unauthorized, "{}");
            if (path == "/Items") return ItemLookup(item);
            if (path == "/Users/Me") return Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Listener"}""");
            if (path.StartsWith($"/Audio/{song}/", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/flac") } }
                };
            return Json(StatusCodes.Status200OK, item);
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"/Audio/{song}/stream?static=true" + (credential == "address" ? "&api_key=" + token : ""));
        if (credential == "header") request.Headers.Add("X-Emby-Token", token);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new byte[] { 1, 2, 3 }, await response.Content.ReadAsByteArrayAsync());
        Assert.Contains(true, lookups);
    }
}
