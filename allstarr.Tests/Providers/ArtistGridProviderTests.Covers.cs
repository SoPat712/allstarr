using System.Collections.Immutable;
using System.Net;
using allstarr.Core.Capabilities;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Providers.ArtistGrid;
using allstarr.Core.Routing;
using allstarr.Core.Settings;
using allstarr.Services.Jellyfin;
using Moq;

namespace allstarr.Tests.Providers;

public sealed partial class ArtistGridProviderTests
{
    [Fact]
    public async Task ListedCover_ReachesTheSongAndItsAlbum()
    {
        const string cover = "https://images.example/era.jpg";
        const string payload = $$"""
            {"name":"Mira Vane","tab":{"gid":"g-1"},"eras":[{"name":"Harbor","cover_art":"{{cover}}","era_logo":"https://images.example/logo.png",
              "tracks":[{"name":"Glass Harbor","links":[{"url":"https://pillows.su/f/song"}]}]}]}
            """;
        using var client = Client(request => request.RequestUri!.AbsolutePath == "/artists.csv"
            ? Response(Csv("Mira Vane", "mira"), null, "text/csv") : Response(payload, null, "application/json"));
        var adapter = Metadata(client);

        var song = Assert.Single((await adapter.SearchTracksAsync(Context(), new("Mira Vane Glass Harbor", new(10)))).RequireValue().Items);

        Assert.Equal(cover, song.Artwork!.PublicUri!.AbsoluteUri);
        Assert.Equal(cover, (await adapter.GetAlbumAsync(Context(), new(song.AlbumId!))).RequireValue().Artwork!.PublicUri!.AbsoluteUri);
    }

    /// <summary>A list that hasn't changed is normally not sent again, but a copy stored without its covers needs them.</summary>
    [Fact]
    public async Task IndexRefresh_FetchesAnUnchangedListAgainThatWasStoredWithoutCovers()
    {
        var site = new Site(("Mira Vane", "mira"), ("Otto Lark", "otto"));
        var store = Store();
        await BuildAsync(site, store);
        var earlier = (await store.ReadListAsync("mira", default))!;
        Assert.True(earlier.HasCovers);
        Assert.True(await store.SaveListAsync(earlier with { HasCovers = false }, default));

        await BuildAsync(site, store, refresh: true);

        Assert.Equal(1, site.NotModified);
        Assert.True((await store.ReadListAsync("mira", default))!.HasCovers);
    }

    [Theory]
    [InlineData("mp3", 3_000)]
    [InlineData("mp3", 900_000)]
    [InlineData("flac", 3_000)]
    [InlineData("flac", 900_000)]
    public async Task FileCover_IsReadWithoutTheMusicBehindIt(string kind, int size)
    {
        var picture = Picture(size);
        var tag = kind == "mp3" ? Mp3Tag(picture) : FlacBlocks(picture);
        var file = new CountedStream([.. tag, .. new byte[8_000_000]]);

        var cover = (await FileCoverAsync(file, 10 << 20)).RequireValue();

        Assert.Equal("image/jpeg", cover.ContentType);
        Assert.Equal(picture, cover.Bytes);
        Assert.InRange(file.Position, 1, tag.Length + 200_000);
    }

    [Theory]
    [InlineData("no tag")]
    [InlineData("no picture")]
    [InlineData("not a picture")]
    [InlineData("too large")]
    [InlineData("cut off")]
    public async Task FileCover_IsMissingWhenTheFileHasNoneToShow(string kind)
    {
        byte[] file = kind switch
        {
            "no tag" => new byte[200_000],
            "no picture" => [.. Mp3Tag(null), .. new byte[200_000]],
            "not a picture" => [.. Mp3Tag("<html>not a picture</html>"u8.ToArray()), .. new byte[200_000]],
            "too large" => [.. Mp3Tag(Picture(900_000)), .. new byte[200_000]],
            _ => Mp3Tag(Picture(900_000))[..400_000]
        };

        var cover = await FileCoverAsync(new CountedStream(file), 500_000);

        Assert.Equal(ProviderErrorKind.NotFound, cover.Error!.Kind);
    }

    /// <summary>ArtistGrid is only used when it is chosen, and a song's id chooses it. Switched off, it isn't asked.</summary>
    [Theory]
    [InlineData(ProviderUseMode.ManualOnly, 1)]
    [InlineData(ProviderUseMode.Off, 0)]
    public async Task FileCover_IsReadFromASourceThatIsOnlyUsedWhenItIsChosen(ProviderUseMode mode, int reads)
    {
        const string url = "https://pillows.su/f/song";
        var picture = Picture(50_000);
        var opened = 0;
        using var client = SourceClient(url, _ =>
        {
            opened++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([.. Mp3Tag(picture), .. new byte[1_000]]) };
        });
        var catalog = new ArtistGridCatalog(client);
        var streaming = new ArtistGridStreamingCapabilityAdapter(catalog, client);
        var registry = new ProviderRegistry([ArtistGridProviderRegistration.CreateRegistration(
            new ArtistGridMetadataCapabilityAdapter(catalog, streaming), streaming)]);
        var policies = new Mock<IEffectiveProviderPolicyResolver>(MockBehavior.Strict);
        policies.Setup(item => item.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new EffectiveProviderPolicySnapshot(
            ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty.Add(ProviderCapabilityKind.Metadata, ["artistgrid"]),
            ImmutableHashSet<string>.Empty, AudioQualityPolicy.DefaultStep, 0.07)
        {
            ProviderModes = ImmutableDictionary<string, ProviderUseMode>.Empty.Add("artistgrid", mode)
        });
        var health = new Mock<IProviderRouteHealthSource>(MockBehavior.Strict);
        health.Setup(item => item.Get(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<ProviderCapabilityKind>()))
            .Returns(new ProviderRouteHealthSnapshot(ProviderRouteHealthState.Healthy, false));
        var router = new ProviderRouter(registry, Mock.Of<IProviderRouteAccountResolver>(MockBehavior.Strict), health.Object,
            Mock.Of<IProviderRouteSidecarSource>(MockBehavior.Strict), Mock.Of<ITrackIdentityService>(MockBehavior.Strict),
            effectivePolicies: policies.Object);
        var gateway = new ProtocolProviderGateway(router, registry, Mock.Of<IHttpClientFactory>(MockBehavior.Strict),
            audioVerifier: FixtureAudioVerifier.Instance);

        var cover = await gateway.ReadSongFileCoverAsync("artistgrid", SourceId(url).Value, 500_000);

        Assert.Equal(reads, opened);
        Assert.Equal(reads == 0 ? null : picture, cover?.Bytes);
    }

    /// <summary>ArtistGrid's song ids are far longer than other services', and the picture's address names one twice.</summary>
    [Fact]
    public void ArtworkUrl_HoldsTheLongestSongId()
    {
        var id = "ext-artistgrid-song-" + ArtistGridConstantsForTests.TrackId(new string('t', 86), "1234567890", "https://pillows.su/f/song");
        var artwork = V2ArtworkUrls.For(id, JellyfinItemArtwork.PrimaryImageTag(id, false));

        var (path, query) = V2ArtworkUrls.Resolve(artwork!.Url.Split('/')[^1], "300")!.Value;

        Assert.Equal($"/Items/{Uri.EscapeDataString(id)}/Images/Primary", path);
        Assert.Contains("maxWidth=300", query.Value);
    }

    private static async Task<ProviderOutcome<ProviderTrackCover>> FileCoverAsync(Stream file, int maximumBytes)
    {
        const string url = "https://pillows.su/f/song";
        using var client = SourceClient(url, _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new UnknownLengthContent(file) });
        var catalog = new ArtistGridCatalog(client);
        return await new ArtistGridMetadataCapabilityAdapter(catalog, new ArtistGridStreamingCapabilityAdapter(catalog, client))
            .ReadTrackCoverAsync(Context(), SourceId(url), maximumBytes);
    }

    private static byte[] Picture(int size)
    {
        var bytes = new byte[size];
        new Random(7).NextBytes(bytes);
        (bytes[0], bytes[1], bytes[2]) = (0xFF, 0xD8, 0xFF);
        return bytes;
    }

    private static byte[] Mp3Tag(byte[]? picture)
    {
        var tag = new TagLib.Id3v2.Tag { Title = "Glass Harbor" };
        if (picture != null)
            tag.Pictures = [new TagLib.Picture(new TagLib.ByteVector(picture)) { Type = TagLib.PictureType.FrontCover, MimeType = "image/jpg" }];
        return tag.Render().Data;
    }

    // A real file starts with its stream facts; the pictures follow, and the last block carries the mark that ends them.
    private static byte[] FlacBlocks(byte[] picture)
    {
        var block = new TagLib.Flac.Picture(new TagLib.Picture(new TagLib.ByteVector(picture)) { Type = TagLib.PictureType.FrontCover, MimeType = "image/jpeg" })
            .Render().Data;
        return [.. "fLaC"u8, 0, 0, 0, 34, .. new byte[34], 0x86, (byte)(block.Length >> 16), (byte)(block.Length >> 8), (byte)block.Length, .. block];
    }

    private sealed class CountedStream(byte[] bytes) : MemoryStream(bytes)
    {
        private long _read;

        public override long Position { get => _read; set => base.Position = value; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            _read += read;
            return read;
        }

        protected override void Dispose(bool disposing) { }
    }
}
