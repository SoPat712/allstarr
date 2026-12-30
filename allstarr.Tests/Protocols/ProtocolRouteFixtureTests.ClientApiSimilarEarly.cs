using System.Diagnostics;
using System.Net;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    // Similar albums used to wait for every related artist's pick, so one slow service held every answer to the whole
    // budget, and the unfinished pick kept the answer out of the cache.
    [Fact]
    public async Task ClientApi_SimilarAlbumsAnswerOnceTheShownAlbumsAreKnownAndKeepTheAnswer()
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(service => service.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "early-seed-album"))
            .ReturnsAsync(new Album { Id = "ext-deezer-album-early-seed-album", Title = "Seed album", Artist = "Seed Artist", ArtistId = "ext-deezer-artist-early-seed" });
        gateway.Setup(service => service.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["deezer"]);
        gateway.Setup(service => service.GetSimilarArtistsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "early-seed", It.IsAny<int>()))
            .ReturnsAsync([
                new Artist { Name = "Quick Friend", ExternalProvider = "deezer", ExternalId = "quick" },
                new Artist { Name = "Slow Friend", ExternalProvider = "deezer", ExternalId = "slow" }]);
        gateway.Setup(service => service.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "quick", It.IsAny<int>()))
            .ReturnsAsync([new Album { Id = "ext-deezer-album-quick-album", Title = "Quick album", Artist = "Quick Friend", ArtistId = "ext-deezer-artist-quick", ExternalProvider = "deezer", ExternalId = "quick-album" }]);
        gateway.Setup(service => service.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "slow", It.IsAny<int>()))
            .Returns(async (ProtocolExecutionContext context, string _, string _, int _) =>
            {
                await Task.Delay(Timeout.Infinite, context.CancellationToken);
                return new List<Album>();
            });
        using var factory = ClientDetailsFactory(request =>
        {
            if (BackendRoute(request) == "/Users/Me") return Json(200, """{"Id":"listener"}""");
            return Json(200, """{"Items":[],"TotalRecordCount":0}""");
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");

        var watch = Stopwatch.StartNew();
        using var response = await client.GetAsync("/allstarr/v1/albums/ext-deezer-album-early-seed-album/similar?limit=1");
        watch.Stop();

        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        using var body = JsonDocument.Parse(text);
        Assert.Equal([V2Ids.Album("ext-deezer-album-quick-album")],
            body.RootElement.GetProperty("albums").EnumerateArray().Select(album => album.GetProperty("id").GetString()));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"Similar albums waited {watch.Elapsed}");

        using var again = await client.GetAsync("/allstarr/v1/albums/ext-deezer-album-early-seed-album/similar?limit=1");
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        gateway.Verify(service => service.GetSimilarArtistsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "early-seed", It.IsAny<int>()), Times.Once);
    }
}
