using allstarr.Core.Artwork;
using allstarr.Core.Caching;
using allstarr.Core.Operations;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

namespace allstarr.Core.Music;

public sealed class MixCoverImageService
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (byte[] Bytes, string ContentType)> _images = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private readonly Dictionary<string, Task<(byte[] Bytes, string ContentType, bool Complete)>> _pending = new(StringComparer.Ordinal);
    private readonly Func<MixCoverInput, byte[]> _render;
    private readonly Func<MixCoverInput, string, CancellationToken, Task<byte[]?>>? _loadArt;
    private readonly Action<string, string, string>? _reportFailure;
    private readonly Func<MixCoverInput, Guid, CancellationToken, Task<ResolvedMediaAsset?>>? _serviceArt;
    private readonly int _maxEntries;
    private readonly long _maxBytes;
    private long _bytes;
    private readonly IApplicationCache? _cache;
    private readonly SemaphoreSlim _warmup = new(1, 1);

    public MixCoverImageService() : this(MixCoverRenderer.Render) { }

    public MixCoverImageService(MixCoverArtLoader art) : this(MixCoverRenderer.Render)
    {
        _loadArt = (input, reference, token) => art.LoadAsync(reference, token, reason => art.ReportFailure(input.Id, reference, reason));
        _reportFailure = art.ReportFailure;
    }

    public MixCoverImageService(MixCoverArtLoader art, IServiceProvider services, IApplicationCache cache)
        : this(art)
    {
        _cache = cache;
        _serviceArt = (input, owner, token) => services.GetRequiredService<PersonalMixService>()
            .LoadServiceArtworkAsync(input, owner, services.GetRequiredService<IMediaAssetResolver>(), token);
    }

    internal MixCoverImageService(Func<MixCoverInput, byte[]> render, Func<string, CancellationToken, Task<byte[]?>>? loadArt = null,
        int maxEntries = 96, long maxBytes = 24 * 1024 * 1024,
        Func<MixCoverInput, Guid, CancellationToken, Task<ResolvedMediaAsset?>>? serviceArt = null, IApplicationCache? cache = null)
    {
        _cache = cache;
        _render = render;
        _serviceArt = serviceArt;
        _loadArt = loadArt == null ? null : (_, reference, token) => loadArt(reference, token);
        _maxEntries = maxEntries;
        _maxBytes = maxBytes;
    }

    public static string GetTag(MixCoverInput input) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Input = input, Renderer = "collage-v4" }))) +
        "-collage-v4";

    // A short form of the tag that apps can put in the cover URL.
    public static string Version(MixCoverInput input) => GetTag(input)[..16].ToLowerInvariant();

    private static string InputKey(string id, Guid owner, string version) =>
        CacheKeyBuilder.BuildImageVariantKey("mix-cover-input", id, owner, version);

    // Keep the original input beside the image so a versioned URL can find its bytes without matching songs again.
    internal static Task<bool> RememberInputAsync(IApplicationCache cache, MixCoverInput input, Guid owner) =>
        cache.SetAsync(InputKey(input.Id, owner, Version(input)), input, TimeSpan.FromDays(365));

    // How long a mix the dashboard just listed may show its kept cover without the mix being read again.
    internal static readonly TimeSpan ListedFor = TimeSpan.FromMinutes(10);

    // Which mixes were just listed. It lasts minutes and only saves work, so it stays in this process: after a restart
    // the dashboard lists the mixes again before it asks for their covers.
    private readonly MemoryCache _listed = new(new MemoryCacheOptions { SizeLimit = 20_000 });
    private sealed record ListedKey(Guid Id, Guid Owner);

    // The dashboard lists a listener's mixes and then asks for every cover. Reading a mix again for each cover (its saved
    // document is close to a megabyte, a service mix also asks the media server) made a page of 100 covers take seconds,
    // so the mixes just listed to their owner may answer a cover URL with its current version from the kept image.
    public void RememberListed(Guid owner, IEnumerable<Guid> ids)
    {
        if (_cache == null) return;
        foreach (var id in ids) _listed.Set(new ListedKey(id, owner), true, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = ListedFor });
    }

    // A service mix's cover is read apart from its card (and one saved without its source playlist gets it from the
    // playlist link), so the input it is drawn from has another version than the URL the list gave out. The URL's
    // version is kept on disk beside the inputs, pointing at the input that was drawn, so after a restart the listed URL
    // still finds its picture without reading the mix or asking the service. Only service covers do this: their picture
    // is the service's artwork, which both inputs name.
    public async Task RememberListedVersionAsync(Guid id, Guid owner, string listedVersion, MixCoverInput input)
    {
        if (_cache != null && input.ServiceArtwork != null && input.Id == id.ToString() && Version(input) != listedVersion)
            await _cache.SetAsync(InputKey(input.Id, owner, listedVersion), input, TimeSpan.FromDays(365));
    }

    public async Task<IActionResult?> TryCreateListedResponseAsync(Guid id, Guid owner, string version, HttpContext context)
    {
        if (_cache == null || !_listed.TryGetValue(new ListedKey(id, owner), out _)) return null;
        return await TryCreateCachedResponseAsync(id, owner, version, context);
    }

    public async Task<IActionResult?> TryCreateCachedResponseAsync(Guid id, Guid owner, string version, HttpContext context)
    {
        // A service input may be kept under the version its list gave out (see RememberListedVersionAsync).
        if (_cache == null || await _cache.GetAsync<MixCoverInput>(InputKey(id.ToString(), owner, version)) is not { } input ||
            input.Id != id.ToString() || (Version(input) != version && input.ServiceArtwork == null)) return null;
        var key = input.ServiceArtwork != null ? ServiceKey(input, context, owner) : CacheKey(input, context);
        if (await _cache.GetAsync<MediaAssetSource>(key) is not { } image) return null;
        RequestTiming.Current?.NoteCache(true);
        if (input.ServiceArtwork != null)
            return ServiceResponse(image, context);
        if ((input.Art is not { Count: > 0 } || _loadArt == null) && input.Count > 0)
        {
            context.Response.Headers.CacheControl = "private, max-age=60";
            return new FileContentResult(image.Bytes, image.ContentType);
        }
        var etag = $"\"{GetTag(input)}\"";
        SetCaching(context, etag, true);
        return ImageConditionalRequestHelper.MatchesIfNoneMatch(context.Request.Headers, etag)
            ? new StatusCodeResult(StatusCodes.Status304NotModified) : new FileContentResult(image.Bytes, image.ContentType);
    }

    // Service covers stay intact. Otherwise show song covers or a gradient. A collage missing a picture has no validator,
    // so apps ask again later instead of keeping it.
    public async Task<IActionResult> CreateResponseAsync(MixCoverInput input, HttpContext context, string? version = null, Guid? owner = null, string? cacheVariant = null)
    {
        var response = await CreateCoreAsync(input, context, version, owner, cacheVariant);
        if (_cache != null && owner.HasValue && response is FileContentResult or StatusCodeResult { StatusCode: 304 })
            await RememberInputAsync(_cache, input, owner.Value);
        return response;
    }

    private async Task<IActionResult> CreateCoreAsync(MixCoverInput input, HttpContext context, string? version, Guid? owner, string? cacheVariant)
    {
        if (input.ServiceArtwork != null)
        {
            var key = ServiceKey(input, context, owner, cacheVariant);
            MediaAssetSource? asset;
            try { asset = owner.HasValue && _serviceArt != null ? await LoadServiceAsync(input, owner.Value, key) : null; }
            catch (TimeoutException)
            {
                context.Response.Headers.CacheControl = "private, max-age=60";
                return new FileContentResult(_render(input), "image/png");
            }
            if (asset == null)
            {
                context.Response.Headers.CacheControl = "private, no-store";
                return new NotFoundResult();
            }
            return ServiceResponse(asset, context);
        }
        var tag = GetTag(input);
        var etag = $"\"{tag}\"";
        var versioned = version == Version(input);
        var noArtwork = input.Art is not { Count: > 0 } || _loadArt == null;
        if (noArtwork && input.Count == 0 && ImageConditionalRequestHelper.MatchesIfNoneMatch(context.Request.Headers, etag))
        {
            SetCaching(context, etag, versioned);
            return new StatusCodeResult(StatusCodes.Status304NotModified);
        }
        var cacheKey = CacheKey(input, context, variant: cacheVariant);
        Task<(byte[] Bytes, string ContentType, bool Complete)> work;
        bool shared;
        lock (_gate)
        {
            if (_cache == null && _images.TryGetValue(cacheKey, out var cached))
            {
                SetCaching(context, etag, versioned);
                if (ImageConditionalRequestHelper.MatchesIfNoneMatch(context.Request.Headers, etag))
                    return new StatusCodeResult(StatusCodes.Status304NotModified);
                return new FileContentResult(cached.Bytes, cached.ContentType);
            }
            // Requests for one collage share its picture downloads.
            shared = _pending.TryGetValue(cacheKey, out work!);
            if (!shared)
                _pending[cacheKey] = work = LoadOrRenderAsync(input, cacheKey, noArtwork);
        }
        (byte[] bytes, string contentType, bool complete) result;
        try
        {
            using (shared ? RequestTiming.Current?.Stage("lock") : null) result = await work;
            lock (_gate)
                if (_cache == null && result.complete && !_images.ContainsKey(cacheKey)) Remember(cacheKey, (result.bytes, result.contentType));
        }
        finally
        {
            lock (_gate)
                if (_pending.TryGetValue(cacheKey, out var current) && current == work) _pending.Remove(cacheKey);
        }
        var (bytes, contentType, complete) = result;
        if (!complete)
        {
            context.Response.Headers.CacheControl = "private, max-age=60";
            return new FileContentResult(bytes, contentType);
        }
        SetCaching(context, etag, versioned);
        if (ImageConditionalRequestHelper.MatchesIfNoneMatch(context.Request.Headers, etag))
            return new StatusCodeResult(StatusCodes.Status304NotModified);
        return new FileContentResult(bytes, contentType);
    }

    private static IActionResult ServiceResponse(MediaAssetSource asset, HttpContext context)
    {
        var tag = ImageConditionalRequestHelper.ComputeStrongETag(asset.Bytes);
        context.Response.Headers.CacheControl = "private, max-age=300";
        context.Response.Headers.ETag = tag;
        return ImageConditionalRequestHelper.MatchesIfNoneMatch(context.Request.Headers, tag)
            ? new StatusCodeResult(StatusCodes.Status304NotModified) : new FileContentResult(asset.Bytes, asset.ContentType);
    }

    private static string CacheKey(MixCoverInput input, HttpContext context, Guid? owner = null, string? variant = null) =>
        ImageKey(GetTag(input), context, owner, variant);

    // A service cover is the service's artwork for its owner, so only the artwork's address (which names the account,
    // the playlist and the artwork revision) picks the kept picture. The rest of the input (song count, generation, a
    // source filled in from the playlist link) differs between the list, the cover route and the warm-up, and made each
    // of them keep and look for the same picture under a key of its own.
    private static string ServiceKey(MixCoverInput input, HttpContext context, Guid? owner, string? variant = null) =>
        ImageKey("mix-service-cover-v1:" + input.ServiceArtwork, context, owner, variant);

    private static string ImageKey(string identity, HttpContext context, Guid? owner, string? variant) =>
        CacheKeyBuilder.BuildImageVariantKey(identity, owner, variant,
            context.Request.Query["tag"], context.Request.Query["maxWidth"], context.Request.Query["maxHeight"],
            context.Request.Query["fillWidth"], context.Request.Query["fillHeight"], context.Request.Query["width"],
            context.Request.Query["height"], context.Request.Query["quality"], context.Request.Query["format"]);

    private async Task<(byte[] Bytes, string ContentType, bool Complete)> LoadOrRenderAsync(MixCoverInput input, string key, bool noArtwork)
    {
        if (_cache != null && await _cache.GetAsync<MediaAssetSource>(key) is { } cached)
            return (cached.Bytes, cached.ContentType, !noArtwork || input.Count == 0);
        var image = noArtwork ? (_render(input), "image/png", input.Count == 0) : await RenderCollageAsync(input);
        if ((image.Item3 || noArtwork) && _cache != null)
            await _cache.SetAsync(key, new MediaAssetSource(image.Item1, image.Item2),
                image.Item3 ? TimeSpan.FromDays(365) : TimeSpan.FromSeconds(60));
        return image;
    }

    private async Task<MediaAssetSource?> LoadServiceAsync(MixCoverInput input, Guid owner, string key)
    {
        Task<(byte[] Bytes, string ContentType, bool Complete)> work;
        bool shared;
        lock (_gate)
        {
            shared = _pending.TryGetValue(key, out work!);
            if (!shared)
                _pending[key] = work = Fetch();
        }
        try
        {
            using var waiting = shared ? RequestTiming.Current?.Stage("lock") : null;
            var image = await work;
            return image.Complete ? new(image.Bytes, image.ContentType) : null;
        }
        finally
        {
            lock (_gate)
                if (_pending.TryGetValue(key, out var current) && current == work) _pending.Remove(key);
        }

        async Task<(byte[], string, bool)> Fetch()
        {
            if (_cache != null && await _cache.GetAsync<MediaAssetSource>(key) is { } cached)
                return (cached.Bytes, cached.ContentType, true);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            ResolvedMediaAsset? asset;
            try { asset = await _serviceArt!(input, owner, timeout.Token).WaitAsync(timeout.Token); }
            catch (OperationCanceledException exception) { throw new TimeoutException("Mix artwork lookup timed out.", exception); }
            if (asset == null) return ([], "", false);
            if (_cache != null)
                await _cache.SetAsync(key, new MediaAssetSource(asset.Bytes, asset.ContentType), TimeSpan.FromDays(365));
            return (asset.Bytes, asset.ContentType, true);
        }
    }

    public Task WarmAsync(IEnumerable<MixCoverInput> inputs, Guid owner) => Task.Run(async () =>
    {
        foreach (var input in inputs)
        {
            await _warmup.WaitAsync();
            try
            {
                await Task.Delay(100);
                await CreateResponseAsync(input, new DefaultHttpContext(), Version(input), owner);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException) { }
            finally { _warmup.Release(); }
        }
    });

    private (byte[] Bytes, string ContentType) Remember(string tag, (byte[] Bytes, string ContentType) image)
    {
        if (image.Bytes.LongLength > _maxBytes) return image;
        while (_images.Count >= _maxEntries || _bytes + image.Bytes.LongLength > _maxBytes)
        {
            var oldest = _order.Dequeue();
            _bytes -= _images[oldest].Bytes.LongLength;
            _images.Remove(oldest);
        }
        _images.Add(tag, image);
        _order.Enqueue(tag);
        _bytes += image.Bytes.LongLength;
        return image;
    }

    private async Task<(byte[] Bytes, string ContentType, bool Complete)> RenderCollageAsync(MixCoverInput input)
    {
        var art = input.Art!;
        var references = art.Concat(input.FallbackArt?.Keys ?? []).Distinct(StringComparer.Ordinal).ToArray();
        var pictures = new List<byte[]>(4);
        var albums = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var wanted = art.Count == 1 ? 1 : 4;
        var primaryLoaded = false;
        for (var index = 0; index < references.Length && pictures.Count < wanted;)
        {
            var batch = new List<string>(wanted - pictures.Count);
            while (index < references.Length && batch.Count < wanted - pictures.Count)
            {
                var reference = references[index++];
                if (input.FallbackArt != null && input.FallbackArt.TryGetValue(reference, out var knownAlbum) && albums.Contains(knownAlbum)) continue;
                batch.Add(reference);
            }
            var loaded = await Task.WhenAll(batch.Select(reference => _loadArt!(input, reference, CancellationToken.None)));
            for (var tile = 0; tile < loaded.Length; tile++)
            {
                if (loaded[tile] is not { } picture) continue;
                using var image = SkiaSharp.SKImage.FromEncodedData(picture);
                if (image is not { Width: > 0, Height: > 0 })
                {
                    _reportFailure?.Invoke(input.Id, batch[tile], "artwork could not be decoded");
                    continue;
                }
                if (input.FallbackArt != null && input.FallbackArt.TryGetValue(batch[tile], out var album) && !albums.Add(album)) continue;
                if (batch[tile] == art[0]) primaryLoaded = true;
                pictures.Add(picture);
            }
        }
        if (pictures.Count == 4 && MixCoverRenderer.RenderCollage(pictures) is { } collage)
            return (collage, "image/jpeg", true);
        // Whatever loaded still beats a gradient for now; the full cover follows on a later request.
        return pictures.Count > 0 && MixCoverRenderer.RenderCollage([pictures[0]]) is { } single
            ? (single, "image/jpeg", art.Count == 1 && primaryLoaded)
            : (_render(input), "image/png", false);
    }

    // A URL naming the current version never changes, so apps can keep it; any other request revalidates.
    private static void SetCaching(HttpContext context, string etag, bool versioned)
    {
        context.Response.Headers.ETag = etag;
        context.Response.Headers.CacheControl = versioned
            ? "private, max-age=31536000, immutable" : "private, max-age=0, must-revalidate";
    }
}
