using System.Net;
using System.Text;
using System.Text.Json;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Models.Search;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    // An answer that arrives when the others do, as those of a media server asked for several things at once.
    private sealed class TogetherContent(string body, Task released) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await Task.WhenAny(released, Task.Delay(TimeSpan.FromSeconds(2)));
            await stream.WriteAsync(Encoding.UTF8.GetBytes(body));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Theory]
    [InlineData("/Items?SearchTerm=records+by+them&IncludeItemTypes=MusicAlbum&Recursive=true&Limit=100&api_key=fixture-key", "Items", "Id")]
    [InlineData("/Search/Hints?SearchTerm=records+by+them&Limit=2000&api_key=fixture-key", "SearchHints", "Id")]
    public async Task JellyfinSearch_KeepsEveryAnswerWhenTheMediaServerGivesThemAllAtOnce(string path, string list, string idKey)
    {
        const int albums = 8, others = 120;
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(),
            It.IsAny<int>(), null)).ReturnsAsync(new SearchResult());
        gateway.Setup(item => item.SearchPlaylistsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>())).ReturnsAsync([]);
        var index = new Mock<ILibraryIndexService>();
        index.Setup(item => item.FindNamesAsync(It.IsAny<ProtocolExecutionContext>(), "records by them", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LibraryNameMatch([.. Enumerable.Range(0, albums).Select(album => new LibraryAlbumName($"Record {album}", "Them"))], null));
        var arrived = 0;
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            var route = BackendRoute(request);
            if (route == "/Users/Me") return Json(200, """{"Id":"user-1"}""");
            var hints = route.EndsWith("/Search/Hints", StringComparison.Ordinal);
            var term = QueryHelpers.ParseQuery(request.RequestUri!.Query).FirstOrDefault(pair =>
                pair.Key.Equals("SearchTerm", StringComparison.OrdinalIgnoreCase)).Value.ToString();
            if (!term.StartsWith("Record ", StringComparison.Ordinal))
                return Json(200, hints ? """{"SearchHints":[],"TotalRecordCount":0}""" : """{"Items":[],"TotalRecordCount":0}""");
            var key = term.Replace("Record ", "record-", StringComparison.Ordinal);
            object[] rows = [new { Id = key, Name = term, Type = "MusicAlbum", AlbumArtist = "Them", Artists = new[] { "Them" } },
                .. Enumerable.Range(0, others).Select(other => new { Id = $"{key}-other-{other}", Name = $"{term} other {other}", Type = hints ? "Genre" : "MusicAlbum",
                    AlbumArtist = "Someone else", Artists = new[] { "Someone else" } })];
            if (Interlocked.Increment(ref arrived) % albums == 0) released.TrySetResult();
            return new(HttpStatusCode.OK)
            {
                Content = new TogetherContent(hints ? JsonSerializer.Serialize(new { SearchHints = rows, TotalRecordCount = rows.Length })
                    : JsonSerializer.Serialize(new { Items = rows, TotalRecordCount = rows.Length }), released.Task)
                { Headers = { ContentType = new("application/json") } }
            };
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
            services.RemoveAll<ILibraryIndexService>();
            services.AddSingleton(index.Object);
        });
        using var client = factory.CreateClient();

        for (var round = 0; round < 12; round++)
        {
            released = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using var response = await client.GetAsync($"{path}&round={round}");
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"round {round}: {text}");
            using var body = JsonDocument.Parse(text);
            var ids = body.RootElement.GetProperty(list).EnumerateArray().Select(row => row.GetProperty(idKey).GetString()!).ToHashSet();
            Assert.Equal(Enumerable.Range(0, albums).Select(album => $"record-{album}"), ids.Where(id => !id.Contains("other", StringComparison.Ordinal)).Order());
            // Hints of kinds a search doesn't rank are listed as they come, and none is lost either.
            if (list == "SearchHints") Assert.Equal(albums * others, ids.Count(id => id.Contains("other", StringComparison.Ordinal)));
        }
        Assert.Equal(12 * albums, arrived);
    }
}
