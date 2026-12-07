using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Core.Capabilities;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Identity;
using allstarr.Core.Protocols;
using allstarr.Core.Releases;
using allstarr.Models.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    // Jellyfin apps get each similar album's service with icon links from the client API; those links must still load.
    [Fact]
    public async Task ClientApi_ProviderIconLinksGivenToJellyfinAppsStillLoad()
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(service => service.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed-album"))
            .ReturnsAsync(new Album { Id = "ext-deezer-album-seed-album", Title = "Seed album", Artist = "Seed Artist", ArtistId = "ext-deezer-artist-seed" });
        gateway.Setup(service => service.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["deezer"]);
        gateway.Setup(service => service.GetSimilarArtistsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seed", It.IsAny<int>()))
            .ReturnsAsync([new Artist { Name = "Service Friend", ExternalProvider = "deezer", ExternalId = "other" }]);
        gateway.Setup(service => service.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "other", It.IsAny<int>()))
            .ReturnsAsync([new Album { Id = "ext-deezer-album-other-album", Title = "Other album", Artist = "Service Friend", ArtistId = "ext-deezer-artist-other", Year = 2020, SongCount = 10, ExternalProvider = "deezer", ExternalId = "other-album" }]);
        using var factory = ClientDetailsFactory(request => request.RequestUri!.AbsolutePath == "/Users/Me"
            ? Json(200, """{"Id":"listener"}""") : Json(200, """{"Items":[],"TotalRecordCount":0}"""), services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        });
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");

        using var response = await client.GetAsync("/Albums/ext-deezer-album-seed-album/Similar?Limit=11");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        using var body = JsonDocument.Parse(text);
        var provider = Assert.Single(body.RootElement.GetProperty("Items").EnumerateArray()).GetProperty("AllstarrProvider");
        Assert.Equal("deezer", provider.GetProperty("id").GetString());
        var links = new[] { provider.GetProperty("iconUrl").GetString(), provider.GetProperty("glyphUrl").GetString() }.OfType<string>().ToArray();
        Assert.Contains("/allstarr/v1/providers/deezer/icon", links);
        foreach (var link in links)
        {
            using var icon = await client.GetAsync(link);
            Assert.True(icon.StatusCode == HttpStatusCode.OK, $"{link}: {(int)icon.StatusCode}");
            Assert.StartsWith("image/", icon.Content.Headers.ContentType!.MediaType);
            Assert.NotEmpty(await icon.Content.ReadAsByteArrayAsync());
        }
    }
}
