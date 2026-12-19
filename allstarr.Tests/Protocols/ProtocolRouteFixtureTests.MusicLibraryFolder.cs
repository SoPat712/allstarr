using System.Net;
using Microsoft.AspNetCore.Http;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Theory]
    [InlineData("GET", "/Items/{0}?userId=user-1", "music", true)]
    [InlineData("GET", "/Users/user-1/Items/{0}", "music", true)]
    [InlineData("GET", "/Items/{0}/Images/Primary?maxWidth=300", "music", true)]
    [InlineData("POST", "/UserFavoriteItems/{0}", "music", false)]
    [InlineData("GET", "/Items/{0}?userId=user-1", "movies", false)]
    [InlineData("GET", "/Items/{0}/Images/Primary?maxWidth=300", "movies", false)]
    [InlineData("GET", "/Items/{0}?userId=user-1", "playlists", true, "ManualPlaylistsFolder")]
    [InlineData("GET", "/Items/{0}/Images/Primary?maxWidth=300", "playlists", true, "ManualPlaylistsFolder")]
    [InlineData("POST", "/UserFavoriteItems/{0}", "playlists", false, "ManualPlaylistsFolder")]
    public async Task JellyfinMusicLibraryFolder_IsReadableButNeverChanged(string method, string route, string collectionType, bool allowed,
        string type = "CollectionFolder")
    {
        var folderId = collectionType + "-library-folder";
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            if (request.RequestUri!.AbsolutePath == "/Users/Me")
                return Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User"}""");
            if (request.RequestUri.AbsolutePath == "/Items" && request.RequestUri.Query.Contains("ids=" + folderId, StringComparison.Ordinal))
                return Json(StatusCodes.Status200OK,
                    $$"""{"Items":[{"Id":"{{folderId}}","Type":"{{type}}","CollectionType":"{{collectionType}}"}],"TotalRecordCount":1,"StartIndex":0}""");
            return Json(StatusCodes.Status200OK, $$"""{"Id":"{{folderId}}","Type":"{{type}}","CollectionType":"{{collectionType}}"}""");
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), string.Format(route, folderId) +
            (route.Contains('?') ? "&" : "?") + "api_key=fixture-key");

        using var response = await client.SendAsync(request);

        if (allowed) Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode);
        else Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
