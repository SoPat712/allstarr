using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

// A clean-only listener's playlist page looks up the clean versions of its explicit songs together, within one time
// limit for the whole page.
public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task CleanOnlyPlaylistWithManyExplicitSongsFindsTheirCleanVersionsWithinOnePageBudget()
    {
        var gateway = CounterpartGateway(async query =>
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            return CleanVersion(query);
        });
        using var factory = CleanPlaylistFactory("Jellyfin", gateway, 20);
        using var client = factory.CreateClient();

        var watch = Stopwatch.StartNew();
        var rows = await CleanPlaylistRowsAsync(client, "Jellyfin");
        watch.Stop();

        // Every song keeps its place and gets its clean version, as when each was looked up in turn.
        Assert.Equal(21, rows.Count);
        for (var index = 0; index < 20; index++)
        {
            Assert.Equal($"ext-deezer-song-clean-{index}", rows[index].Id);
            Assert.Equal($"explicit-{index}", rows[index].OriginalItemId);
        }
        Assert.Equal("clean", rows[20].Id);
        Assert.True(watch.Elapsed < CleanOnlyProtocolContent.CounterpartPageBudget + TimeSpan.FromSeconds(2), $"The page took {watch.Elapsed}.");
        gateway.Verify(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), 20, 0, 0, null), Times.Exactly(20));
    }

    [Theory]
    [InlineData("Jellyfin")]
    [InlineData("Subsonic")]
    public async Task CleanOnlyPlaylistHidesExplicitSongsWhoseCleanVersionDoesNotArriveInTime(string backend)
    {
        var gateway = CounterpartGateway(_ => new TaskCompletionSource<SearchResult>().Task);
        using var factory = CleanPlaylistFactory(backend, gateway, 3);
        using var client = factory.CreateClient();

        var watch = Stopwatch.StartNew();
        var rows = await CleanPlaylistRowsAsync(client, backend);
        watch.Stop();

        Assert.Equal("clean", Assert.Single(rows).Id);
        Assert.True(watch.Elapsed < CleanOnlyProtocolContent.CounterpartPageBudget + TimeSpan.FromSeconds(2), $"The page took {watch.Elapsed}.");
    }

    [Fact]
    public async Task CleanOnlyPlaylistShowsCleanVersionsFoundAfterThePageWasSentOnTheNextVisitWithoutSearchingAgain()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        var gateway = CounterpartGateway(async query =>
        {
            await release.Task;
            var result = CleanVersion(query);
            if (Interlocked.Increment(ref count) == 3) answered.TrySetResult();
            return result;
        });
        using var factory = CleanPlaylistFactory("Jellyfin", gateway, 3);
        using var client = factory.CreateClient();

        Assert.Equal("clean", Assert.Single(await CleanPlaylistRowsAsync(client, "Jellyfin")).Id);
        release.SetResult();
        await answered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var rows = await CleanPlaylistRowsAsync(client, "Jellyfin");

        Assert.Equal(new[] { "ext-deezer-song-clean-0", "ext-deezer-song-clean-1", "ext-deezer-song-clean-2", "clean" }, rows.Select(row => row.Id));
        gateway.Verify(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), 20, 0, 0, null), Times.Exactly(3));
    }

    private sealed record CleanPlaylistRow(string? Id, string? OriginalItemId);

    private static string ExplicitTitle(int index) => $"Track {new string((char)('a' + index), 3)} (Explicit)";

    private static Mock<IProtocolProviderGateway> CounterpartGateway(Func<string, Task<SearchResult>> search)
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), 20, 0, 0, null))
            .Returns<ProtocolExecutionContext, string, int, int, int, string?>((_, query, _, _, _, _) => search(query));
        return gateway;
    }

    // The clean version of the explicit song the query names.
    private static SearchResult CleanVersion(string query)
    {
        var index = Enumerable.Range(0, 26).First(item => query == $"Track {new string((char)('a' + item), 3)} Artist");
        return new SearchResult
        {
            Songs =
            [
                new Song
                {
                    Id = $"ext-deezer-song-clean-{index}", Title = ExplicitTitle(index).Replace("(Explicit)", "(Clean)"), Artist = "Artist",
                    Album = "Album", Duration = 180, ExternalProvider = "deezer", ExternalId = $"clean-{index}", ExplicitContentLyrics = 3
                }
            ]
        };
    }

    // A playlist of explicit songs followed by one clean song.
    private static ProtocolFactory CleanPlaylistFactory(string backend, Mock<IProtocolProviderGateway> gateway, int explicitSongs)
    {
        var indexes = Enumerable.Range(0, explicitSongs).ToArray();
        var jellyfin = string.Join(",", indexes.Select(index =>
            $$"""{"Id":"explicit-{{index}}","Type":"Audio","Name":"{{ExplicitTitle(index)}}","Artists":["Artist"],"Album":"Album","RunTimeTicks":1800000000,"OfficialRating":"Explicit"}"""))
            + "," + """{"Id":"clean","Type":"Audio","Name":"Clean","Artists":["Artist"],"Album":"Album","RunTimeTicks":1800000000,"OfficialRating":"Clean"}""";
        var subsonic = string.Concat(indexes.Select(index =>
            $"<entry id=\"explicit-{index}\" title=\"{ExplicitTitle(index)}\" artist=\"Artist\" album=\"Album\" duration=\"180\" explicitStatus=\"explicit\"/>"))
            + "<entry id=\"clean\" title=\"Clean\" artist=\"Artist\" album=\"Album\" duration=\"180\" explicitStatus=\"clean\"/>";
        return new ProtocolFactory(backend, request => request.RequestUri!.AbsolutePath switch
        {
            "/Users/Me" => Json(200, """{"Id":"user-1"}"""),
            "/rest/ping.view" => Json(200, """{"subsonic-response":{"status":"ok","version":"1.16.1"}}"""),
            _ => backend == "Jellyfin"
                ? Json(200, "{\"Items\":[" + jellyfin + "],\"TotalRecordCount\":" + (explicitSongs + 1) + "}")
                : Xml($"<subsonic-response xmlns=\"http://subsonic.org/restapi\" status=\"ok\" version=\"1.16.1\"><playlist id=\"native\">{subsonic}</playlist></subsonic-response>")
        }, services =>
        {
            CleanOnlyServices(backend)(services);
            services.RemoveAll<IProtocolProviderGateway>(); services.AddSingleton(gateway.Object);
        });
    }

    private static async Task<IReadOnlyList<CleanPlaylistRow>> CleanPlaylistRowsAsync(HttpClient client, string backend)
    {
        using var response = await client.GetAsync(backend == "Jellyfin"
            ? "/Playlists/native/Items?api_key=fixture"
            : "/rest/getPlaylist.view?u=fixture&p=secret&v=1.16.1&c=fixture&id=native&f=xml");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        if (backend == "Jellyfin")
        {
            using var json = JsonDocument.Parse(text);
            return json.RootElement.GetProperty("Items").EnumerateArray().Select(row => new CleanPlaylistRow(row.GetProperty("Id").GetString(),
                row.TryGetProperty("OriginalItemId", out var original) ? original.GetString() : null)).ToArray();
        }
        return XDocument.Parse(text).Descendants().Where(element => element.Name.LocalName == "entry")
            .Select(element => new CleanPlaylistRow(element.Attribute("id")?.Value, element.Attribute("originalItemId")?.Value)).ToArray();
    }
}
