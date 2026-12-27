using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using allstarr.Core.Identity;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    private const string StreamedPlaylist = "10000000000000000000000000000001";
    private const string MixedPlaylist = "10000000000000000000000000000002";
    private const string PlainPlaylist = "10000000000000000000000000000003";
    private const string SharedPlaylist = "10000000000000000000000000000004";
    private const string LinkedPlaylist = "10000000000000000000000000000005";
    private static readonly Guid CountsOwner = Guid.Parse("018f1f6e-8e9c-77f5-9a79-3d8a494d60cd");
    private static readonly Guid CountsOther = Guid.Parse("018f1f6e-8e9c-77f5-9a79-3d8a494d60ce");

    [Theory]
    [InlineData("/Items?IncludeItemTypes=Playlist&Recursive=true&Fields=ChildCount,CumulativeRunTimeTicks")]
    [InlineData("/Users/user-1/Items?IncludeItemTypes=Playlist&Recursive=true&Fields=ChildCount,CumulativeRunTimeTicks")]
    [InlineData("/Items?IncludeItemTypes=Playlist&Recursive=true&SearchTerm=Mine&Fields=CumulativeRunTimeTicks")]
    [InlineData("/Items?Ids=" + StreamedPlaylist + "," + MixedPlaylist + "," + PlainPlaylist + "," + SharedPlaylist + "," + LinkedPlaylist +
        "&Fields=ChildCount,CumulativeRunTimeTicks")]
    public async Task WritablePlaylistCounts_ListedPlaylistsMatchTheOpenedPlaylist(string path)
    {
        using var factory = CountedPlaylistFactory();
        using var client = factory.CreateClient();
        await SeedCountedPlaylistsAsync(factory);

        var rows = (await CountedJsonAsync(client, path))["Items"]!.AsArray().Select(item => item!.AsObject())
            .ToDictionary(item => item["Id"]!.GetValue<string>());

        Assert.Equal(5, rows.Count);
        await AssertCountedAsync(client, rows[StreamedPlaylist], 2, 360);
        await AssertCountedAsync(client, rows[MixedPlaylist], 3, 580);
        // Saved by another listener, but everyone the media server shows this playlist to opens the same songs.
        await AssertCountedAsync(client, rows[SharedPlaylist], 2, 280);
        // No streamed songs here; the state saved for the same id on another media server is not this playlist's.
        await AssertCountedAsync(client, rows[PlainPlaylist], 1, 100);
        // A linked playlist keeps its source's summary.
        Assert.Equal(7, rows[LinkedPlaylist]["ChildCount"]!.GetValue<int>());
        Assert.Equal(700 * TimeSpan.TicksPerSecond, rows[LinkedPlaylist]["RunTimeTicks"]!.GetValue<long>());
        Assert.Equal(100 * TimeSpan.TicksPerSecond, rows[LinkedPlaylist]["CumulativeRunTimeTicks"]!.GetValue<long>());
    }

    [Theory]
    [InlineData("/Items/")]
    [InlineData("/Users/user-1/Items/")]
    public async Task WritablePlaylistCounts_OnePlaylistMatchesTheOpenedPlaylist(string route)
    {
        using var factory = CountedPlaylistFactory();
        using var client = factory.CreateClient();
        await SeedCountedPlaylistsAsync(factory);

        await AssertCountedAsync(client, await CountedJsonAsync(client, route + StreamedPlaylist), 2, 360);
        await AssertCountedAsync(client, await CountedJsonAsync(client, route + MixedPlaylist), 3, 580);
        await AssertCountedAsync(client, await CountedJsonAsync(client, route + SharedPlaylist), 2, 280);
        var plain = await CountedJsonAsync(client, route + PlainPlaylist);
        Assert.Equal(CountedRow(PlainPlaylist, true, true).ToJsonString(), plain.ToJsonString());
    }

    [Theory]
    [InlineData("json")]
    [InlineData("xml")]
    public async Task WritablePlaylistCounts_SubsonicListAddsStreamedSongs(string format)
    {
        var native = new[] { ("streamed", 0, 0), ("mixed", 2, 400), ("unknown", 1, 100), ("plain", 1, 100) };
        using var factory = new ProtocolFactory("Subsonic", request =>
        {
            if (!request.RequestUri!.AbsolutePath.Contains("getPlaylists", StringComparison.Ordinal))
                return Json(200, """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
            if (format == "json")
                return Json(200, new JsonObject
                {
                    ["subsonic-response"] = new JsonObject
                    {
                        ["status"] = "ok",
                        ["playlists"] = new JsonObject
                        {
                            ["playlist"] = new JsonArray(native.Select(row => (JsonNode)new JsonObject
                            { ["id"] = row.Item1, ["name"] = "Mine", ["songCount"] = row.Item2, ["duration"] = row.Item3 }).ToArray())
                        }
                    }
                }.ToJsonString());
            var ns = XNamespace.Get("http://subsonic.org/restapi");
            var xml = new XElement(ns + "subsonic-response", new XAttribute("status", "ok"), new XElement(ns + "playlists",
                native.Select(row => new XElement(ns + "playlist", new XAttribute("id", row.Item1), new XAttribute("name", "Mine"),
                    new XAttribute("songCount", row.Item2), new XAttribute("duration", row.Item3)))));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(xml.ToString(), Encoding.UTF8, "application/xml") };
        }, ConfigureCountedPlaylists);
        using var client = factory.CreateClient();
        await SeedMixedPlaylistUserAsync(factory, "subsonic", "fixture");
        var store = factory.Services.GetRequiredService<WritablePlaylistMembership>();
        var context = new ProtocolExecutionContext(ProtocolKind.Subsonic, "primary", "fixture",
            new AllstarrPrincipal(CountsOwner, "subsonic", "primary", "fixture", "Owner", false), "counts", DateTimeOffset.UtcNow.AddMinutes(5), default);
        await store.SaveAsync(context, "streamed", [CountedSong("A", 180), CountedSong("B", 180)], default);
        await store.SaveAsync(context, "mixed", [new("native", "native-song"), CountedSong("A", 180)], default);
        await store.SaveAsync(context, "unknown", [CountedSong("A", null)], default);

        using var response = await client.GetAsync($"/rest/getPlaylists.view?u=fixture&p=secret&v=1.16.1&c=fixture&f={format}");
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var rows = format == "json"
            ? JsonNode.Parse(text)!["subsonic-response"]!["playlists"]!["playlist"]!.AsArray()
                .Select(row => (row!["id"]!.ToString(), row["songCount"]!.ToString(), row["duration"]?.ToString()))
            : XDocument.Parse(text).Descendants().Where(row => row.Name.LocalName == "playlist")
                .Select(row => (row.Attribute("id")!.Value, row.Attribute("songCount")!.Value, row.Attribute("duration")?.Value));
        // One song of unknown length leaves the length out, as the opened playlist does.
        Assert.Equal([("streamed", "2", "360"), ("mixed", "3", "580"), ("unknown", "2", null), ("plain", "1", "100")], rows);
    }

    private static async Task AssertCountedAsync(HttpClient client, JsonObject row, int count, long seconds)
    {
        Assert.Equal(count, row["ChildCount"]!.GetValue<int>());
        Assert.Equal(seconds * TimeSpan.TicksPerSecond, row["RunTimeTicks"]!.GetValue<long>());
        Assert.Equal(seconds * TimeSpan.TicksPerSecond, row["CumulativeRunTimeTicks"]!.GetValue<long>());
        var opened = await CountedJsonAsync(client, $"/Playlists/{row["Id"]}/Items");
        Assert.Equal(count, opened["TotalRecordCount"]!.GetValue<int>());
        Assert.Equal(seconds * TimeSpan.TicksPerSecond, opened["Items"]!.AsArray().Sum(item => item!["RunTimeTicks"]!.GetValue<long>()));
    }

    private static async Task<JsonObject> CountedJsonAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path + (path.Contains('?') ? "&" : "?") + "api_key=fixture-key");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
    }

    private static WritablePlaylistMember CountedSong(string id, int? seconds) => new("entry-" + id, "ext-deezer-song-" + id,
        new Song { Id = "ext-deezer-song-" + id, Title = "Track " + id, Artist = "Artist", Duration = seconds });

    // The media server gives an empty playlist no length, and optional fields only when they are asked for.
    private static JsonObject CountedRow(string id, bool count, bool cumulative)
    {
        var songs = id == StreamedPlaylist ? 0 : id == MixedPlaylist ? 2 : 1;
        var ticks = (id == MixedPlaylist ? 400 : 100) * TimeSpan.TicksPerSecond;
        var row = new JsonObject { ["Id"] = id, ["Name"] = "Mine", ["Type"] = "Playlist" };
        if (count) row["ChildCount"] = songs;
        if (songs > 0) row["RunTimeTicks"] = ticks;
        if (songs > 0 && cumulative) row["CumulativeRunTimeTicks"] = ticks;
        return row;
    }

    private static ProtocolFactory CountedPlaylistFactory() => new("Jellyfin", request =>
    {
        string[] all = [StreamedPlaylist, MixedPlaylist, PlainPlaylist, SharedPlaylist, LinkedPlaylist];
        var path = request.RequestUri!.AbsolutePath;
        var query = QueryHelpers.ParseQuery(request.RequestUri.Query).ToDictionary(pair => pair.Key, pair => pair.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        if (path == "/Users/Me") return Json(200, """{"Id":"user-1","Name":"Owner"}""");
        if (path.StartsWith("/Playlists/", StringComparison.Ordinal) && path.EndsWith("/Items", StringComparison.Ordinal))
        {
            var id = path.Split('/')[2];
            var songs = CountedRow(id, true, false)["ChildCount"]!.GetValue<int>();
            return Json(200, new JsonObject
            {
                ["Items"] = new JsonArray(Enumerable.Range(0, songs).Select(index => (JsonNode)new JsonObject
                {
                    ["Id"] = $"2000000000000000000000000000000{index}",
                    ["PlaylistItemId"] = $"native-{index}",
                    ["Name"] = "Native",
                    ["Type"] = "Audio",
                    ["RunTimeTicks"] = (id == MixedPlaylist ? 200 : 100) * TimeSpan.TicksPerSecond
                }).ToArray()),
                ["TotalRecordCount"] = songs
            }.ToJsonString());
        }
        if (all.FirstOrDefault(id => path.EndsWith("/Items/" + id, StringComparison.Ordinal)) is { } single)
            return Json(200, CountedRow(single, true, true).ToJsonString());
        if (!path.EndsWith("/Items", StringComparison.Ordinal)) return Json(200, """{"Items":[],"TotalRecordCount":0}""");
        var fields = query.GetValueOrDefault("Fields", "").Split(',');
        var asked = query.TryGetValue("Ids", out var ids) ? ids.Split(',') : all;
        var rows = all.Where(asked.Contains).Select(id => (JsonNode)CountedRow(id, fields.Contains("ChildCount"), fields.Contains("CumulativeRunTimeTicks"))).ToArray();
        return Json(200, new JsonObject { ["Items"] = new JsonArray(rows), ["TotalRecordCount"] = rows.Length }.ToJsonString());
    }, ConfigureCountedPlaylists);

    private static void ConfigureCountedPlaylists(IServiceCollection services)
    {
        ConfigureMixedPlaylists(services, new Mock<IProtocolProviderGateway>());
        var linked = new VirtualPlaylistReadModel("allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0", Guid.NewGuid(), Guid.NewGuid(), "Linked", null, null,
            "spotify", "source", "revision", PlaylistLinkMode.Materialized, [], TargetPlaylistId: LinkedPlaylist)
        { SummaryTrackCount = 7, SummaryDurationMilliseconds = 700_000 };
        var virtualization = new Mock<IPlaylistVirtualizationService>();
        virtualization.Setup(service => service.ListAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProtocolExecutionContext context, CancellationToken _) => context.Protocol == ProtocolKind.Jellyfin ? [linked] : []);
        services.RemoveAll<IPlaylistVirtualizationService>();
        services.AddSingleton(virtualization.Object);
    }

    private static async Task SeedCountedPlaylistsAsync(ProtocolFactory factory)
    {
        await SeedMixedPlaylistUserAsync(factory, "jellyfin", "user-1");
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync())
        {
            db.Users.Add(new() { Id = CountsOther, BackendType = "jellyfin", BackendInstanceId = "primary", BackendPrincipalId = "user-2", DisplayName = "Other", Enabled = true });
            await db.SaveChangesAsync();
        }
        static ProtocolExecutionContext Context(Guid user, string principal, string instance) => new(ProtocolKind.Jellyfin, instance, principal,
            new AllstarrPrincipal(user, "jellyfin", instance, principal, "Listener", false), "counts", DateTimeOffset.UtcNow.AddMinutes(5), default);
        var store = factory.Services.GetRequiredService<WritablePlaylistMembership>();
        var owner = Context(CountsOwner, "user-1", "primary");
        var other = Context(CountsOther, "user-2", "primary");
        // An earlier version with more songs must not be the one counted.
        await store.SaveAsync(owner, StreamedPlaylist, [CountedSong("A", 180), CountedSong("B", 180), CountedSong("C", 180)], default);
        await store.SaveAsync(owner, StreamedPlaylist, [CountedSong("A", 180), CountedSong("B", 180)], default);
        await store.SaveAsync(owner, MixedPlaylist, [new("native-0", "20000000000000000000000000000000", NativeEntryId: "native-0"), CountedSong("A", 180)], default);
        await store.SaveAsync(owner, LinkedPlaylist, [CountedSong("A", 180)], default);
        await store.SaveAsync(other, SharedPlaylist, [CountedSong("A", 180)], default);
        await store.SaveAsync(other, "10000000000000000000000000000009", [CountedSong("A", 180)], default);
        await store.SaveAsync(Context(CountsOwner, "user-1", "elsewhere"), PlainPlaylist, [CountedSong("A", 180)], default);
    }
}
