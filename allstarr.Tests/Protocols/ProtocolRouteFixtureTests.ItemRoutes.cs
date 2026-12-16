using System.Net;
using Microsoft.AspNetCore.WebUtilities;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task ClientApiV2_LibraryReadsUseTheItemRoutesJellyfin12Answers()
    {
        // Jellyfin 12 no longer answers /Users/{id}/Items or /Users/{id}/Items/{id}. Allstarr's own reads for a listener
        // ask for Items?userId= and Items/{id}?userId= instead, which Jellyfin 10.9 and later answer the same way.
        var asked = new System.Collections.Concurrent.ConcurrentQueue<(string Path, string User)>();
        using var factory = ClientDetailsFactory(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/Users/Me") return Json(200, """{"Id":"listener"}""");
            if (path == "/UserViews") return Json(200, """{"Items":[{"Id":"mine","Name":"My music","CollectionType":"music"}]}""");
            asked.Enqueue((path, QueryHelpers.ParseQuery(request.RequestUri.Query).GetValueOrDefault("userId").ToString()));
            return IsLegacyUserItemsRoute(path) ? Json(404, "{}") : Json(200, V2LibrarySong);
        });
        using var fixtures = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        fixtures.Use(factory.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");

        foreach (var read in new[] { "/allstarr/v1/tracks?ids=native1", "/allstarr/v1/library/size" })
        {
            using var response = await client.GetAsync(read);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{read}: {body}");
        }

        Assert.DoesNotContain(asked, call => IsLegacyUserItemsRoute(call.Path));
        Assert.Contains(asked, call => call == ("/Items", "listener"));
    }
}
