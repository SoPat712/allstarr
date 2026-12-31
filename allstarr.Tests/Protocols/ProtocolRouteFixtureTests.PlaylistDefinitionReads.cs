using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task JellyfinLinkedPlaylistDefinition_ReadsTheNativePlaylistOnceWithTheAccessCheckAlongside()
    {
        var (id, _, count, _) = LinkedLookupPlaylists()[0];
        var native = Enumerable.Range(0, 450).Select(index => $"native-{index}").ToArray();
        var events = new ConcurrentQueue<string>();
        using var factory = LinkedPlaylistLookupFactory(false, new PlaylistSummaryReads(), upstream: request =>
        {
            var path = BackendRoute(request);
            if (path == $"/Users/user-1/Items/{id}")
            {
                events.Enqueue(request.RequestUri!.Query.Contains("Fields=Etag", StringComparison.Ordinal) ? "revision" : "metadata");
                return Json(200, $$"""{"Id":"{{id}}","Name":"Release Radar","Type":"Playlist","Etag":"unchanged"}""");
            }
            if (path == $"/Playlists/{id}/Items")
            {
                var query = QueryHelpers.ParseQuery(request.RequestUri!.Query);
                var start = int.Parse(query["StartIndex"].ToString());
                events.Enqueue($"page:{start}");
                var rows = native.Skip(start).Take(int.Parse(query["Limit"].ToString())).Select(item => new JsonObject
                {
                    ["Id"] = item,
                    ["PlaylistItemId"] = "entry-" + item,
                    ["RunTimeTicks"] = 1_800_000_000L
                }).ToArray();
                return Json(200, new JsonObject { ["Items"] = new JsonArray(rows), ["TotalRecordCount"] = native.Length }.ToJsonString());
            }
            if (path == $"/Playlists/{id}")
            {
                events.Enqueue("definition");
                return Json(200, """{"OpenAccess":false,"Shares":[{"UserId":"user-1","CanEdit":true}],"ItemIds":["native-0"]}""");
            }
            return null;
        }, accessResolved: () => events.Enqueue("access"));
        using var client = factory.CreateClient();
        await SeedLinkedPlaylistLookupsAsync(factory, false);
        events.Clear();

        using var response = await client.GetAsync($"/Playlists/{id}?api_key=fixture-key");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(body.RootElement.GetProperty("OpenAccess").GetBoolean());
        Assert.Equal("user-1", body.RootElement.GetProperty("Shares")[0].GetProperty("UserId").GetString());
        Assert.Equal(count, body.RootElement.GetProperty("ItemIds").GetArrayLength());
        var seen = events.ToArray();
        var trace = string.Join(", ", seen);
        Assert.True(seen.Count(item => item == "revision") == 1, trace);
        Assert.True(seen.Count(item => item == "metadata") == 1, trace);
        Assert.True(seen.Where(item => item.StartsWith("page:", StringComparison.Ordinal)).Order(StringComparer.Ordinal)
            .SequenceEqual(["page:0", "page:200", "page:400"]), trace);
        Assert.True(seen.Count(item => item == "definition") == 1, trace);
        // The library access check is asked for while the playlist is read, not after its last page.
        Assert.Contains("access", seen);
        Assert.True(Array.LastIndexOf(seen, "access") < Array.IndexOf(seen, "page:0"), trace);

        events.Clear();
        using var again = await client.GetAsync($"/Playlists/{id}?api_key=fixture-key");
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(["definition", "revision"], events.Where(item => item != "access").Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task JellyfinVirtualPlaylistDefinition_ReadsTheViewOnce()
    {
        const string virtualId = "allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f1";
        var model = new VirtualPlaylistReadModel(virtualId, Guid.Parse("0198a537-719c-7ea8-9e5a-17e1f2f963f1"), Guid.CreateVersion7(),
            "Kept Mix", null, null, "spotify", "source-list", "revision-1", PlaylistLinkMode.Materialized,
            [
                new VirtualPlaylistTrack(0, "local-song-a", "Song A", "Artist A", "Album A", "Artist A", 180_000, null,
                    TrackMatchState.Accepted, SourceProviderId: "spotify")
            ], TargetPlaylistId: "backend-target");
        var virtualization = StrictPlaylists.Create();
        virtualization.Setup(service => service.ReadAsync(It.IsAny<ProtocolExecutionContext>(), virtualId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(model);
        var observed = new ConcurrentQueue<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            observed.Enqueue(BackendRoute(request));
            return BackendRoute(request) switch
            {
                "/Users/Me" => Json(200, """{"Id":"user-1","Name":"Fixture User"}"""),
                "/Playlists/backend-target" => Json(200, """{"OpenAccess":false,"Shares":[{"UserId":"user-1","CanEdit":true}],"ItemIds":["stale"]}"""),
                _ => throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}")
            };
        }, services =>
        {
            services.RemoveAll<IPlaylistVirtualizationService>();
            services.AddSingleton(virtualization.Object);
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/Playlists/{virtualId}?api_key=fixture-key");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(body.RootElement.GetProperty("OpenAccess").GetBoolean());
        Assert.Equal("user-1", body.RootElement.GetProperty("Shares")[0].GetProperty("UserId").GetString());
        Assert.Equal(new string?[] { "local-song-a" }, body.RootElement.GetProperty("ItemIds").EnumerateArray().Select(item => item.GetString()));
        Assert.Single(observed, path => path == "/Playlists/backend-target");
        virtualization.Verify(service => service.ReadAsync(It.IsAny<ProtocolExecutionContext>(), virtualId, It.IsAny<CancellationToken>()),
            Times.Once());
    }
}
