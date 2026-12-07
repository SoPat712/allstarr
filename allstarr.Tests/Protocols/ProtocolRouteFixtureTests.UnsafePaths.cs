using System.Net;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    // Each of these reads as an allowed music route here but would reach another route on the media server:
    // a backslash folds like a slash there, "%3F" and "%23" end the path early, "%252E" is decoded twice.
    [Theory]
    [InlineData("GET", "/Users/..%5CSystem%5CConfiguration")]
    [InlineData("GET", "/Users/..%5CItems?IncludeItemTypes=Movie&Recursive=true")]
    [InlineData("GET", "/Genres/..%5CUsers")]
    [InlineData("GET", "/DisplayPreferences/..%5CSystem%5CLogs")]
    [InlineData("POST", "/Sessions/..%5CSystem%5CPing%3F/Command")]
    [InlineData("DELETE", "/Playlists/..%5CItems%5C00000000000000000000000000000000%3F/Items")]
    [InlineData("GET", "/Users/%3F/Items")]
    [InlineData("GET", "/Artists/0123456789abcdef0123456789abcdef%23/Similar")]
    [InlineData("DELETE", "/Playlists/%252E%252E/Items?ids=0123456789abcdef0123456789abcdef")]
    public async Task JellyfinPathsThatWouldReachAnotherRouteUpstreamAreRefusedBeforeAnyRelay(string method, string path)
    {
        var observed = new List<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            observed.Add(request.RequestUri!.PathAndQuery);
            return Json(200, "{\"Id\":\"user-1\"}");
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Headers.TryAddWithoutValidation("Authorization", "MediaBrowser fixture");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(observed);
    }

    // Apps percent-encode the colon in service ids; the server decodes it before the guard looks, so it passes.
    [Theory]
    [InlineData("/allstarr/v1/tracks/ext-spotiflac-deezer-song-deezer%3A4251187721/lyrics")]
    [InlineData("/Items/ext-spotiflac-tidal-web-album-tidal%3A95084809")]
    [InlineData("/Artists/Sigur%20R%C3%B3s")]
    public async Task EncodedCharactersThatAreSafeOnceDecodedAreNotRefusedByThePathGuard(string path)
    {
        using var factory = new ProtocolFactory("Jellyfin", _ => Json(200, "{\"Id\":\"user-1\"}"));
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("Authorization", "MediaBrowser fixture");

        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.False(response.StatusCode == HttpStatusCode.BadRequest && body.Contains("invalid_request"), body);
    }
}
