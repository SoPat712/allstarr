using allstarr.Core.Artwork;
using allstarr.Core.Music;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SkiaSharp;

namespace allstarr.Tests;

public sealed class MixCoverListedResponseTests
{
    [Fact]
    public async Task AMixJustListedToItsOwnerAnswersItsVersionedCoverFromTheKeptImage()
    {
        var cache = new TestMemoryApplicationCache();
        var owner = Guid.NewGuid();
        var mix = Guid.NewGuid();
        var input = new MixCoverInput(mix.ToString(), 1, "daily-1", Count: 1, Art: ["library:album"]);
        var version = MixCoverImageService.Version(input);
        var loads = 0;
        var service = new MixCoverImageService(_ => throw new InvalidOperationException("Unexpected render"), (_, _) =>
        {
            Interlocked.Increment(ref loads);
            return Task.FromResult<byte[]?>(Picture());
        }, cache: cache);
        var built = Assert.IsType<FileContentResult>(await service.CreateResponseAsync(input, new DefaultHttpContext(), version, owner));
        Assert.Equal(1, loads);

        // Not listed yet: the caller reads the mix as before.
        Assert.Null(await service.TryCreateListedResponseAsync(mix, owner, version, new DefaultHttpContext()));

        service.RememberListed(owner, [mix]);
        var context = new DefaultHttpContext();
        var kept = Assert.IsType<FileContentResult>(await service.TryCreateListedResponseAsync(mix, owner, version, context));
        Assert.Equal(built.FileContents, kept.FileContents);
        Assert.Equal("private, max-age=31536000, immutable", context.Response.Headers.CacheControl.ToString());
        Assert.Equal(1, loads);

        // Another listener, another mix or an older version never borrows the kept image.
        Assert.Null(await service.TryCreateListedResponseAsync(mix, Guid.NewGuid(), version, new DefaultHttpContext()));
        Assert.Null(await service.TryCreateListedResponseAsync(Guid.NewGuid(), owner, version, new DefaultHttpContext()));
        Assert.Null(await service.TryCreateListedResponseAsync(mix, owner, "0000000000000000", new DefaultHttpContext()));
    }

    [Fact]
    public async Task AListedServiceMixFindsTheCoverItsPlaylistLinkCompleted()
    {
        var cache = new TestMemoryApplicationCache();
        var owner = Guid.NewGuid();
        var mix = Guid.NewGuid();
        var fetches = 0;
        var service = new MixCoverImageService(_ => throw new InvalidOperationException("Unexpected render"),
            serviceArt: (_, _, _) =>
            {
                Interlocked.Increment(ref fetches);
                return Task.FromResult<ResolvedMediaAsset?>(new(Picture(), "image/png", "fixture", null, null, false));
            }, cache: cache);
        // The list hands out the version of the mix as saved; its cover is read with the source its playlist link adds.
        var saved = new MixCoverInput(mix.ToString(), 1, "external", Source: "deezer", Name: "Mix", Count: 3,
            Art: [], ServiceArtwork: "https://images.example.com/mix.jpg");
        var listed = MixCoverImageService.Version(saved);
        var linked = saved with { SourcePlaylistId = "playlist-1" };
        Assert.IsType<FileContentResult>(await service.CreateResponseAsync(linked, new DefaultHttpContext(), listed, owner));
        service.RememberListed(owner, [mix]);
        Assert.Null(await service.TryCreateListedResponseAsync(mix, owner, listed, new DefaultHttpContext()));

        await service.RememberListedVersionAsync(mix, owner, listed, linked);
        Assert.IsType<FileContentResult>(await service.TryCreateListedResponseAsync(mix, owner, listed, new DefaultHttpContext()));
        Assert.Equal(1, fetches);
        Assert.Null(await service.TryCreateListedResponseAsync(mix, Guid.NewGuid(), listed, new DefaultHttpContext()));
    }

    private static byte[] Picture()
    {
        using var bitmap = new SKBitmap(40, 30);
        bitmap.Erase(SKColors.Blue);
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(SKEncodedImageFormat.Png, 100).ToArray();
    }
}
