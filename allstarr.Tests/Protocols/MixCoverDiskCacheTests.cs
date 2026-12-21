using allstarr.Core.Artwork;
using allstarr.Core.Caching;
using System.Diagnostics;
using allstarr.Core.Music;
using allstarr.Core.Operations;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;
using Xunit.Abstractions;

namespace allstarr.Tests;

public sealed class MixCoverDiskCacheTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mix-cover-" + Guid.NewGuid().ToString("N"));
    private readonly TestClock _clock = new(DateTimeOffset.UtcNow);

    private FileMediaApplicationCache Cache(long maximumBytes = 1024 * 1024) => new(
        new FileMediaCacheOptions(_root, MaximumBytes: maximumBytes, MaximumEntryBytes: 1024 * 1024),
        _clock, NullLogger<FileMediaApplicationCache>.Instance);

    [Fact]
    public async Task NoArtworkDiskHitKeepsShortPrivateCachingWithoutAValidator()
    {
        using var cache = Cache();
        var renders = 0;
        MixCoverImageService Service() => new(_ => { renders++; return [9]; }, cache: cache);
        var input = new MixCoverInput("mix", 1, "daily", Count: 17);
        await Service().CreateResponseAsync(input, new DefaultHttpContext());
        var context = new DefaultHttpContext();
        context.Request.Headers.IfNoneMatch = $"\"{MixCoverImageService.GetTag(input)}\"";
        Assert.IsType<FileContentResult>(await Service().CreateResponseAsync(input, context, MixCoverImageService.Version(input)));
        Assert.Equal(1, renders);
        Assert.Equal("private, max-age=60", context.Response.Headers.CacheControl);
        Assert.False(context.Response.Headers.ContainsKey("ETag"));
        _clock.UtcNow += TimeSpan.FromSeconds(61);
        await Service().CreateResponseAsync(input, new DefaultHttpContext());
        Assert.Equal(2, renders);
    }

    [Fact]
    public async Task ServiceArtworkIsFetchedOnceAcrossServiceInstances()
    {
        using var cache = Cache();
        var fetches = 0;
        MixCoverImageService Service() => new(_ => [9], cache: cache, serviceArt: (_, _, _) =>
        {
            fetches++;
            return Task.FromResult<ResolvedMediaAsset?>(new(Picture(), "image/png", "hash", null, null, false));
        });
        var input = new MixCoverInput("mix", 1, "external", ServiceArtwork: "saved-art");
        var owner = Guid.NewGuid();
        var context = new DefaultHttpContext();
        var first = Assert.IsType<FileContentResult>(await Service().CreateResponseAsync(input, context, owner: owner));
        var second = Assert.IsType<FileContentResult>(await Service().CreateResponseAsync(input, new DefaultHttpContext(), owner: owner));
        Assert.Equal(first.FileContents, second.FileContents);
        Assert.Equal(1, fetches);
        // The picture is the service's artwork: a new generation or song count shows the same one, new artwork is fetched.
        await Service().CreateResponseAsync(input with { Generation = 2, Count = 30 }, new DefaultHttpContext(), owner: owner);
        Assert.Equal(1, fetches);
        await Service().CreateResponseAsync(input with { ServiceArtwork = "new-art" }, new DefaultHttpContext(), owner: owner);
        Assert.Equal(2, fetches);
    }

    [Fact]
    public async Task ListedServiceCoverVersionSurvivesRestartWithoutReadingTheMixOrTheService()
    {
        var id = Guid.NewGuid();
        var owner = Guid.NewGuid();
        // The dashboard list gives out the version of the saved card; the cover route draws the input its playlist link
        // completes, which has another version.
        var listedInput = new MixCoverInput(id.ToString(), 1, "external", Source: "spotify", Name: "Discover Weekly", Count: 30,
            Art: [], ServiceArtwork: "/api/admin/playlist-sources/account/playlists/weekly/artwork?revision=7");
        var listed = MixCoverImageService.Version(listedInput);
        var drawn = listedInput with { SourcePlaylistId = "weekly" };
        Assert.NotEqual(listed, MixCoverImageService.Version(drawn));
        var picture = Picture();
        var fetches = 0;
        using (var cache = Cache())
        {
            var original = new MixCoverImageService(_ => throw new InvalidOperationException("Unexpected render"), cache: cache,
                serviceArt: (_, _, _) =>
                {
                    fetches++;
                    return Task.FromResult<ResolvedMediaAsset?>(new(picture, "image/png", "hash", null, null, false));
                });
            Assert.IsType<FileContentResult>(await original.CreateResponseAsync(drawn, new DefaultHttpContext(), listed, owner));
            await original.RememberListedVersionAsync(id, owner, listed, drawn);
            await cache.FlushWritesAsync();
        }
        Assert.Equal(1, fetches);

        using var restartedCache = Cache();
        var restarted = new MixCoverImageService(_ => throw new InvalidOperationException("Unexpected render"),
            (_, _) => throw new InvalidOperationException("Unexpected artwork read"), cache: restartedCache,
            serviceArt: (_, _, _) => throw new InvalidOperationException("Unexpected service read"));
        restarted.RememberListed(owner, [id]);
        for (var read = 0; read < 3; read++)
        {
            var context = new DefaultHttpContext();
            var result = Assert.IsType<FileContentResult>(await restarted.TryCreateListedResponseAsync(id, owner, listed, context));
            Assert.Equal(picture, result.FileContents);
            Assert.Equal("private, max-age=300", context.Response.Headers.CacheControl);
        }
        Assert.Null(await restarted.TryCreateListedResponseAsync(id, Guid.NewGuid(), listed, new DefaultHttpContext()));
        Assert.Null(await restarted.TryCreateCachedResponseAsync(Guid.NewGuid(), owner, listed, new DefaultHttpContext()));
    }

    [Fact]
    public async Task ServiceCoverListedWithAnotherInputFindsItsKeptPictureOnEveryRead()
    {
        // Apps' mix list remembers each cover input under the version it gives out, while the cover itself is drawn from
        // the mix read on its own, whose count and generation can differ. Both name the same service artwork, so the
        // list's version must find the picture the cover route kept instead of missing on every read.
        var id = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var drawn = new MixCoverInput(id.ToString(), 3, "external", Source: "spotify", SourcePlaylistId: "weekly", Name: "Discover Weekly",
            Count: 30, Art: [], ServiceArtwork: "/api/admin/playlist-sources/account/playlists/weekly/artwork?revision=7");
        var listedInput = drawn with { Generation = 2, Count = 28 };
        var listed = MixCoverImageService.Version(listedInput);
        var picture = Picture();
        var fetches = 0;
        using (var cache = Cache())
        {
            var original = new MixCoverImageService(_ => throw new InvalidOperationException("Unexpected render"), cache: cache,
                serviceArt: (_, _, _) =>
                {
                    fetches++;
                    return Task.FromResult<ResolvedMediaAsset?>(new(picture, "image/png", "hash", null, null, false));
                });
            await MixCoverImageService.RememberInputAsync(cache, listedInput, owner);
            Assert.IsType<FileContentResult>(await original.CreateResponseAsync(drawn, new DefaultHttpContext(), listed, owner));
            await cache.FlushWritesAsync();
        }
        using var restartedCache = Cache();
        var restarted = new MixCoverImageService(_ => throw new InvalidOperationException("Unexpected render"), cache: restartedCache,
            serviceArt: (_, _, _) => throw new InvalidOperationException("Unexpected service read"));
        for (var read = 0; read < 3; read++)
            Assert.Equal(picture, Assert.IsType<FileContentResult>(
                await restarted.TryCreateCachedResponseAsync(id, owner, listed, new DefaultHttpContext())).FileContents);
        Assert.Equal(1, fetches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VersionLookupKeepsOldBytesAndHeadersAcrossRestartAndSeparatesImageVariants(bool serviceArtwork)
    {
        var id = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var input = new MixCoverInput(id.ToString(), 1, serviceArtwork ? "external" : "daily", Count: 1,
            Art: ["library:album"], ServiceArtwork: serviceArtwork ? "saved-art" : null);
        var version = MixCoverImageService.Version(input);
        using var cache = Cache();
        var original = new MixCoverImageService(_ => [9], (_, _) => Task.FromResult<byte[]?>(Picture()), cache: cache,
            serviceArt: (_, _, _) => Task.FromResult<ResolvedMediaAsset?>(new(Picture(), "image/png", "hash", null, null, false)));
        var firstContext = new DefaultHttpContext();
        firstContext.Request.QueryString = new("?width=300&format=jpeg");
        var first = Assert.IsType<FileContentResult>(await original.CreateResponseAsync(input, firstContext, version, owner));
        await original.CreateResponseAsync(input with { Generation = 2 }, new DefaultHttpContext(), owner: owner);
        // Disk writes are queued to a background writer; let them land before the simulated restart reads the disk.
        await cache.FlushWritesAsync();
        using var restartedCache = Cache();
        var restarted = new MixCoverImageService(_ => throw new InvalidOperationException("Unexpected render"),
            (_, _) => throw new InvalidOperationException("Unexpected artwork read"), cache: restartedCache,
            serviceArt: (_, _, _) => throw new InvalidOperationException("Unexpected service read"));
        var context = new DefaultHttpContext();
        context.Request.QueryString = new("?width=300&format=jpeg");
        var result = Assert.IsType<FileContentResult>(await restarted.TryCreateCachedResponseAsync(id, owner, version, context));
        Assert.Equal(first.FileContents, result.FileContents);
        Assert.Equal(first.ContentType, result.ContentType);
        Assert.Equal(firstContext.Response.Headers.ETag, context.Response.Headers.ETag);
        Assert.Equal(serviceArtwork ? "private, max-age=300" : "private, max-age=31536000, immutable", context.Response.Headers.CacheControl);
        context.Request.Headers.IfNoneMatch = context.Response.Headers.ETag;
        Assert.Equal(304, Assert.IsType<StatusCodeResult>(await restarted.TryCreateCachedResponseAsync(id, owner, version, context)).StatusCode);
        Assert.Null(await restarted.TryCreateCachedResponseAsync(id, Guid.NewGuid(), version, context));
        Assert.Null(await restarted.TryCreateCachedResponseAsync(id, owner, "missing", context));
        context.Request.QueryString = new("?width=600&format=jpeg");
        Assert.Null(await restarted.TryCreateCachedResponseAsync(id, owner, version, context));
        context.Request.QueryString = new("?width=300&format=png");
        Assert.Null(await restarted.TryCreateCachedResponseAsync(id, owner, version, context));
    }

    [Fact]
    public async Task VersionLookupWithoutArtworkKeepsShortCachingAndExpiresWithTheImage()
    {
        var id = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var input = new MixCoverInput(id.ToString(), 1, "daily", Count: 17);
        using var cache = Cache();
        var service = new MixCoverImageService(_ => [9], cache: cache);
        var version = MixCoverImageService.Version(input);
        var first = Assert.IsType<FileContentResult>(await service.CreateResponseAsync(input, new DefaultHttpContext(), version, owner));
        var context = new DefaultHttpContext();
        context.Request.Headers.IfNoneMatch = $"\"{MixCoverImageService.GetTag(input)}\"";
        var cached = Assert.IsType<FileContentResult>(await service.TryCreateCachedResponseAsync(id, owner, version, context));
        Assert.Equal(first.FileContents, cached.FileContents);
        Assert.Equal("private, max-age=60", context.Response.Headers.CacheControl);
        Assert.False(context.Response.Headers.ContainsKey("ETag"));
        _clock.UtcNow += TimeSpan.FromSeconds(61);
        Assert.Null(await service.TryCreateCachedResponseAsync(id, owner, version, new DefaultHttpContext()));
    }

    [Fact]
    public async Task CompleteCoverSurvivesRestartAndVersionChangeRendersAgain()
    {
        var input = new MixCoverInput("mix", 1, "daily", Count: 4, Art: ["library:album"]);
        var bytes = Picture();
        var loads = 0;
        async Task<byte[]?> Load(string reference, CancellationToken token)
        {
            Interlocked.Increment(ref loads);
            await Task.Delay(150, token);
            return bytes;
        }
        using var cache = Cache();
        var service = new MixCoverImageService(MixCoverRenderer.Render, Load, cache: cache);
        var timer = Stopwatch.StartNew();
        var first = Assert.IsType<FileContentResult>(await service.CreateResponseAsync(input, new DefaultHttpContext()));
        var cold = timer.Elapsed.TotalMilliseconds;
        Assert.Equal(MixCoverRenderer.RenderCollage([bytes]), first.FileContents);
        await cache.FlushWritesAsync();
        using var restartedCache = Cache();
        var restarted = new MixCoverImageService(_ => throw new InvalidOperationException(), Load, cache: restartedCache);
        timer.Restart();
        var repeated = Assert.IsType<FileContentResult>(await restarted.CreateResponseAsync(input, new DefaultHttpContext()));
        var warm = timer.Elapsed.TotalMilliseconds;
        Assert.Equal(first.FileContents, repeated.FileContents);
        Assert.Equal(1, loads);
        await restartedCache.FlushWritesAsync();
        var conditional = new DefaultHttpContext();
        conditional.Request.Headers.IfNoneMatch = $"\"{MixCoverImageService.GetTag(input)}\"";
        Assert.Equal(304, Assert.IsType<StatusCodeResult>(await restarted.CreateResponseAsync(input, conditional)).StatusCode);
        Assert.Equal(1, loads);
        await restarted.CreateResponseAsync(input with { Generation = 2 }, new DefaultHttpContext());
        Assert.Equal(2, loads);
        output.WriteLine($"Mix cover: uncached {cold:F2} ms; restarted disk hit {warm:F2} ms; backend calls 1 -> 0 per repeat.");
    }

    [Fact]
    public async Task ConcurrentColdRequestsShareRenderAndWarmupRunsOneCoverAtATime()
    {
        using var cache = Cache();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loads = 0;
        var active = 0;
        var maximumActive = 0;
        var service = new MixCoverImageService(_ => [9], async (_, _) =>
        {
            Interlocked.Increment(ref loads);
            maximumActive = Math.Max(maximumActive, Interlocked.Increment(ref active));
            entered.TrySetResult();
            await release.Task;
            Interlocked.Decrement(ref active);
            return Picture();
        }, cache: cache);
        var input = new MixCoverInput("mix", 1, "daily", Count: 1, Art: ["library:album"]);
        var requests = Enumerable.Range(0, 10).Select(_ => service.CreateResponseAsync(input, new DefaultHttpContext())).ToArray();
        await entered.Task;
        release.SetResult();
        await Task.WhenAll(requests);
        Assert.Equal(1, loads);
        await service.WarmAsync([input with { Generation = 2 }, input with { Generation = 3 }], Guid.NewGuid());
        Assert.Equal(3, loads);
        Assert.Equal(1, maximumActive);
        await cache.FlushWritesAsync();
        using var afterRestart = Cache();
        var restarted = new MixCoverImageService(_ => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(), cache: afterRestart);
        await restarted.CreateResponseAsync(input with { Generation = 3 }, new DefaultHttpContext());
    }

    [Fact]
    public async Task DiskQuotaEvictsLeastRecentlyUsedCover()
    {
        using var cache = Cache(700);
        var renders = 0;
        MixCoverImageService Service() => new(_ => { renders++; return new byte[120]; }, cache: cache);
        var input = new MixCoverInput("mix", 1, "daily");
        await Service().CreateResponseAsync(input, new DefaultHttpContext());
        await cache.FlushWritesAsync();
        _clock.UtcNow += TimeSpan.FromSeconds(1);
        await Service().CreateResponseAsync(input with { Id = "second" }, new DefaultHttpContext());
        await cache.FlushWritesAsync();
        _clock.UtcNow += TimeSpan.FromSeconds(1);
        await Service().CreateResponseAsync(input, new DefaultHttpContext());
        await cache.FlushWritesAsync();
        _clock.UtcNow += TimeSpan.FromSeconds(1);
        await Service().CreateResponseAsync(input with { Id = "third" }, new DefaultHttpContext());
        await cache.FlushWritesAsync();
        await Service().CreateResponseAsync(input, new DefaultHttpContext());
        Assert.Equal(3, renders);
        await Service().CreateResponseAsync(input with { Id = "second" }, new DefaultHttpContext());
        Assert.Equal(4, renders);
    }

    private static byte[] Picture()
    {
        using var bitmap = new SKBitmap(40, 30);
        bitmap.Erase(SKColors.Blue);
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(SKEncodedImageFormat.Png, 100).ToArray();
    }

    private sealed class TestClock(DateTimeOffset now) : IPlatformClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
