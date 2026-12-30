using System.Net;
using allstarr.Core.Artwork;
using allstarr.Providers.Contracts;
using allstarr.Core.Identity;
using allstarr.Core.Music;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    // A mix whose cover is the service's own artwork is read with its owner's service account. The image route has to
    // hand that owner on, and only for the owner's own mix: another listener's mix never reads their service.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ServiceMixCoverRoutesShowTheServicePictureToItsOwner(bool ownMix)
    {
        byte[] picture = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
        var account = Guid.NewGuid();
        var model = CoverPlaylist() with
        {
            MixCover = new(CoverPlaylist().LinkId.ToString(), 1, "external", Source: "lastfm", SourcePlaylistId: "loved",
                Name: "Loved tracks", Count: 3, ServiceArtwork: $"/api/admin/playlist-sources/{account}/playlists/loved/artwork?revision=cover-1",
                ProviderAccountId: account)
        };
        Guid? reader = null;
        var playlists = new Mock<IPlaylistVirtualizationService>(MockBehavior.Strict);
        playlists.Setup(service => service.ReadAsync(It.IsAny<ProtocolExecutionContext>(), model.ProtocolId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProtocolExecutionContext context, string _, CancellationToken _) =>
            {
                reader = context.Actor!.EffectiveUserId;
                return model with { CoverOwner = ownMix ? reader : Guid.NewGuid() };
            });
        var reads = new List<Guid>();
        using var factory = new ProtocolFactory("Jellyfin", request => BackendRoute(request) switch
        {
            "/Users/Me" => Json(200, """{"Id":"user-1"}"""),
            _ => throw new InvalidOperationException("Unexpected cover relay")
        }, services =>
        {
            AddArtworkPrincipal(services, "user-1");
            services.RemoveAll<IPlaylistVirtualizationService>();
            services.AddSingleton(playlists.Object);
            services.RemoveAll<MixCoverImageService>();
            services.AddSingleton(new MixCoverImageService(MixCoverRenderer.Render, serviceArt: (_, owner, _) =>
            {
                lock (reads) reads.Add(owner);
                return Task.FromResult<ResolvedMediaAsset?>(new(picture, "image/png", "fixture", null, null, false));
            }));
        });
        using var client = factory.CreateClient();
        using var response = await client.GetAsync($"/Items/{model.ProtocolId}/Images/Primary?api_key=fixture-key");
        Assert.NotNull(reader);
        if (ownMix)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(picture, await response.Content.ReadAsByteArrayAsync());
            Assert.Equal([reader!.Value], reads);
        }
        else
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Empty(reads);
        }
    }

    [Theory]
    [InlineData("Jellyfin")]
    [InlineData("Subsonic")]
    public async Task ServiceMixCoverRoutesReadTheServicePictureWithTheOwnersAccount(string backend)
    {
        const string provider = "lastfm";
        const string sourceId = "top:1month";
        const string artwork = "cover-revision-7";
        byte[] picture = [0xFF, 0xD8, 0xFF, 0xE0, 7, 7, 0xFF, 0xD9];
        var link = Guid.NewGuid();
        var account = Guid.NewGuid();
        var identities = new List<MediaAssetIdentity>();
        var assets = new Mock<IMediaAssetResolver>();
        assets.Setup(service => service.ResolveAsync(It.IsAny<MediaAssetIdentity>(), It.IsAny<Func<CancellationToken, Task<MediaAssetSource?>>>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MediaAssetIdentity identity, Func<CancellationToken, Task<MediaAssetSource?>> _, int _, CancellationToken _) =>
            {
                lock (identities) identities.Add(identity);
                return new ResolvedMediaAsset(picture, "image/jpeg", "fixture", null, null, false);
            });
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        using var factory = ClientApiFactory(request => request.RequestUri!.AbsolutePath switch
        {
            "/Users/Me" => Json(200, """{"Id":"listener"}"""),
            "/rest/ping.view" => Json(200, """{"subsonic-response":{"status":"ok","version":"1.16.1"}}"""),
            _ => throw new InvalidOperationException("Unexpected cover backend request")
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
            services.RemoveAll<IBackendLibraryAccessResolver>();
            services.AddSingleton<IBackendLibraryAccessResolver>(container => new TestBackendLibraryAccess(
                container.GetRequiredService<IDbContextFactory<AllstarrDbContext>>(), "library"));
            services.RemoveAll<IMediaAssetResolver>();
            services.AddSingleton(assets.Object);
        }, backend);
        using var client = CreateClientApiClient(factory);
        var owner = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new(backend, "listener")))!.UserId;
        await SeedServiceMixCoverAsync(factory, owner, backend.ToLowerInvariant(), provider, sourceId, link, account, 0, artwork);
        await factory.Services.GetRequiredService<IDurableRuntimeSettings>()
            .ApplyBatchAsync([new(PersonalMixService.PublishKey, "true")], "fixture");
        var playlist = PlaylistVirtualizationService.CreateProtocolId(link);
        var path = backend == "Jellyfin" ? $"/Items/{playlist}/Images/Primary?api_key=listener-token" :
            $"/rest/getCoverArt.view?id={playlist}-cover-1&u=listener&p=fixture&v=1.16.1&c=fixture";

        using var response = await client.GetAsync(path);

        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"{backend} cover returned {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(picture, await response.Content.ReadAsByteArrayAsync());
        MediaAssetIdentity[] seen;
        lock (identities) seen = identities.ToArray();
        Assert.NotEmpty(seen);
        Assert.All(seen, identity =>
        {
            Assert.Equal(owner, identity.UserId);
            Assert.Equal(account, identity.ProviderAccountId);
            Assert.Equal(provider, identity.ProviderId);
            Assert.Equal(sourceId, identity.ResourceId);
            Assert.Equal(artwork, identity.Revision);
        });
    }
}
