using System.Net;
using Microsoft.AspNetCore.Http;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task JellyfinBrowse_RelaysTheMediaServersRefusalOfALibraryTheListenerCannotOpen()
    {
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            if (request.RequestUri!.AbsolutePath == "/Users/Me")
                return Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User"}""");
            // The media server refuses with a sentence, not a list.
            if (request.RequestUri.AbsolutePath == "/Items" && request.RequestUri.Query.Contains("ParentId=closed-library", StringComparison.Ordinal))
                return Json(StatusCodes.Status403Forbidden, "\"Fixture User is not permitted to access Library Closed.\"");
            return Json(StatusCodes.Status200OK, """{"Items":[],"TotalRecordCount":0,"StartIndex":0}""");
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/Items?ParentId=closed-library&Recursive=true&IncludeItemTypes=Audio&Limit=3&api_key=fixture-key");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("not permitted", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }
}
