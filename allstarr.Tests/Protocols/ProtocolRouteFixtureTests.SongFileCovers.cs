using System.Net;
using allstarr.Providers.Contracts;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using SkiaSharp;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    /// <summary>
    /// A source may name no cover for a song, or one its host refuses. The one in the song's file is shown then. Without
    /// that either, a Jellyfin app gets the service's mark and an app on the native API, which draws a placeholder of its
    /// own, gets no picture.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("https://images.example.test/refused.jpg")]
    public async Task Images_AServiceSongWithoutAUsableCoverShowsTheOneInItsFile(string? cover)
    {
        var picture = CaseArtwork(SKColors.Green);
        var gateway = new Mock<IProtocolProviderGateway>();
        foreach (var id in new[] { "with", "without" })
            gateway.Setup(service => service.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", id)).ReturnsAsync(new Song
            {
                Id = "ext-deezer-song-" + id,
                ExternalId = id,
                ExternalProvider = "deezer",
                Title = "Glass Harbor",
                CoverArtUrl = cover
            });
        gateway.Setup(service => service.ReadSongFileCoverAsync("deezer", "with", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderTrackCover(picture, "image/png"));
        using var factory = ClientDetailsFactory(request => request.RequestUri!.Host == "images.example.test"
            ? new HttpResponseMessage(HttpStatusCode.Forbidden)
            : BackendRoute(request) == "/Users/Me" ? Json(200, """{"Id":"listener"}""") : Json(404, "{}"), services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");

        foreach (var path in new[] { Jellyfin("with"), Native("with") })
        {
            using var shown = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, shown.StatusCode);
            using var bitmap = SKBitmap.Decode(await shown.Content.ReadAsByteArrayAsync());
            Assert.Equal(SKColors.Green, bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2));
        }
        using var mark = await client.GetAsync(Jellyfin("without"));
        Assert.Equal(cover == null ? HttpStatusCode.OK : HttpStatusCode.NotFound, mark.StatusCode);
        gateway.Invocations.Clear();
        using var missing = await client.GetAsync(Native("without"));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        // An address the API doesn't know is a 404 as well, so the song must have been looked at.
        gateway.Verify(service => service.ReadSongFileCoverAsync("deezer", "without", It.IsAny<int>(), It.IsAny<CancellationToken>()));

        // Many Jellyfin apps ask for pictures without a sign-in, at a size of their own.
        using var unsigned = factory.CreateClient();
        using var open = await unsigned.GetAsync("/Items/ext-deezer-song-with/Images/Primary?maxWidth=2&tag=other");
        Assert.Equal(HttpStatusCode.OK, open.StatusCode);
        using var small = SKBitmap.Decode(await open.Content.ReadAsByteArrayAsync());
        Assert.Equal(SKColors.Green, small.GetPixel(small.Width / 2, small.Height / 2));

        static string Jellyfin(string id) => $"/Items/ext-deezer-song-{id}/Images/Primary?api_key=listener-token";
        static string Native(string id) => V2ArtworkUrls.For("ext-deezer-song-" + id, "cover")!.Url;
    }
}
