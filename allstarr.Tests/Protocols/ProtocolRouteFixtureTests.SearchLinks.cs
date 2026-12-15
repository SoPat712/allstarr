using System.Net;
using allstarr.Core.Capabilities;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using allstarr.Models.Subsonic;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task ClientApiV2_SearchForASongLinkStreamsOnlyThatSongByItsWords()
    {
        var other = V2BatchSong("other");
        other.Title = "Another song";
        var gateway = SearchV2Gateway(new() { Songs = [V2BatchSong("123"), other] });
        using var factory = SearchV2Factory(gateway, _ => Json(200, """{"Items":[]}"""));
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");

        using var response = await client.GetAsync("/allstarr/v1/search?q=" + Uri.EscapeDataString("https://www.deezer.com/track/123") + "&types=songs");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var final = SearchV2Lines(await response.Content.ReadAsStringAsync())[^1];
        Assert.True(final["done"]!.GetValue<bool>());
        var track = Assert.Single(final["sections"]!["songs"]!.AsArray())!["track"]!;
        Assert.Equal("Stored song", track["title"]!.GetValue<string>());
        gateway.Verify(item => item.StreamSearchAsync(It.IsAny<ProtocolExecutionContext>(), "Stored artist Stored song", It.IsAny<int>(),
            true, false, false, false, It.IsAny<Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task>>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ClientApiV2_SearchForALinkNothingReadsEndsEmptyWithoutSearching()
    {
        var gateway = SearchV2Gateway(new() { Songs = [V2BatchSong("123")] });
        gateway.Setup(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "999")).ReturnsAsync((Song?)null);
        using var factory = SearchV2Factory(gateway, _ => Json(200, """{"Items":[]}"""));
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");

        using var response = await client.GetAsync("/allstarr/v1/search?q=" + Uri.EscapeDataString("https://www.deezer.com/track/999"));

        var final = SearchV2Lines(await response.Content.ReadAsStringAsync())[^1];
        Assert.True(final["done"]!.GetValue<bool>());
        Assert.All(final["sections"]!.AsObject(), section => Assert.Empty(section.Value!.AsArray()));
        gateway.Verify(item => item.StreamSearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(),
            It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task>>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
