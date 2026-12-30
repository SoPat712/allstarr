using allstarr.Core.Caching;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using SkiaSharp;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Artwork;

public sealed record MediaAssetIdentity(
    Guid? UserId,
    Guid? ProviderAccountId,
    string ProviderId,
    string ResourceKind,
    string ResourceId,
    string? Revision = null,
    int? Width = null,
    int? Height = null);

public sealed record MediaAssetSource(
    byte[] Bytes,
    string ContentType,
    string? ETag = null,
    DateTimeOffset? LastModified = null,
    bool IsSizeSpecific = false,
    bool IsStandIn = false);

public sealed record ResolvedMediaAsset(
    byte[] Bytes,
    string ContentType,
    string Sha256,
    string? ETag,
    DateTimeOffset? LastModified,
    bool FromCache,
    bool IsStandIn = false);

public interface IMediaAssetResolver
{
    Task<string?> GetCachedBlurHashAsync(MediaAssetIdentity identity) => Task.FromResult<string?>(null);

    Task<string?> GetCachedBlurHashAsync(string descriptorOrPayloadKey) => Task.FromResult<string?>(null);

    Task<ResolvedMediaAsset?> ResolveAsync(
        MediaAssetIdentity identity,
        Func<CancellationToken, Task<MediaAssetSource?>> fetch,
        int maximumBytes,
        CancellationToken cancellationToken = default);
}

public sealed class MediaAssetResolver(
    IApplicationCache cache,
    ILogger<MediaAssetResolver> logger,
    ApplicationCacheActivityMetrics? activityMetrics = null,
    IDbContextFactory<AllstarrDbContext>? contextFactory = null) : IMediaAssetResolver
{
    public const int MaximumDecodedPixels = 16_000_000;

    /// <summary>
    /// How long a stand-in is shown before the cover is looked for again: a source that couldn't be reached, or didn't know
    /// the song yet, may have it by then.
    /// </summary>
    public static readonly TimeSpan StandInFreshFor = TimeSpan.FromHours(1);

    private readonly ApplicationCacheActivityMetrics _activity =
        activityMetrics ?? new ApplicationCacheActivityMetrics();
    private readonly ConcurrentDictionary<string, Lazy<Task<ResolvedMediaAsset?>>> _inflight =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<StoredPayload>>> _payloadInflight =
        new(StringComparer.Ordinal);

    public Task<string?> GetCachedBlurHashAsync(MediaAssetIdentity identity) =>
        GetCachedBlurHashAsync(CacheKeyBuilder.BuildMediaAssetDescriptorKey(identity));

    public async Task<string?> GetCachedBlurHashAsync(string descriptorOrPayloadKey)
    {
        if (string.IsNullOrWhiteSpace(descriptorOrPayloadKey)) return null;
        if (CacheKeyBuilder.IsMediaAssetDescriptorKey(descriptorOrPayloadKey))
            return (await cache.GetAsync<MediaAssetDescriptor>(descriptorOrPayloadKey))?.BlurHash;
        if (CacheKeyBuilder.IsMediaAssetPayloadKey(descriptorOrPayloadKey))
            return (await cache.GetAsync<MediaAssetPayload>(descriptorOrPayloadKey))?.BlurHash;
        return null;
    }

    public async Task<ResolvedMediaAsset?> ResolveAsync(
        MediaAssetIdentity identity,
        Func<CancellationToken, Task<MediaAssetSource?>> fetch,
        int maximumBytes,
        CancellationToken cancellationToken = default)
    {
        Validate(identity, maximumBytes);
        ArgumentNullException.ThrowIfNull(fetch);
        var descriptorKey = CacheKeyBuilder.BuildMediaAssetDescriptorKey(identity);
        if (await ReadAsync(descriptorKey, maximumBytes) is { } cached)
        {
            _activity.RecordUpstreamBytesAvoided(cached.Bytes.Length);
            return cached;
        }

        if (identity.UserId == null && identity.ProviderAccountId == null &&
            identity.ResourceKind is "song" or "album" or "artist")
        {
            var users = new List<Guid?> { null };
            if (contextFactory != null)
            {
                await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
                users.AddRange(await db.Users.Select(user => (Guid?)user.Id).ToArrayAsync(cancellationToken));
            }
            foreach (var user in users)
            {
                var scoped = identity with { UserId = user };
                var original = scoped with { Width = null, Height = null };
                var existing = await ReadAsync(CacheKeyBuilder.BuildMediaAssetDescriptorKey(scoped), maximumBytes);
                var sizeSpecific = existing != null && (identity.Width.HasValue || identity.Height.HasValue);
                existing ??= await ReadAsync(CacheKeyBuilder.BuildMediaAssetDescriptorKey(original), maximumBytes);
                if (existing == null) continue;
                var source = new MediaAssetSource(existing.Bytes, existing.ContentType, existing.ETag, existing.LastModified, sizeSpecific, existing.IsStandIn);
                fetch = _ => Task.FromResult<MediaAssetSource?>(source);
                break;
            }
        }

        var created = new Lazy<Task<ResolvedMediaAsset?>>(
            () => FetchAsync(identity, descriptorKey, fetch, maximumBytes, cancellationToken),
            LazyThreadSafetyMode.ExecutionAndPublication);
        var pending = _inflight.GetOrAdd(descriptorKey, created);
        using var waiting = ReferenceEquals(pending, created) ? null : allstarr.Core.Operations.RequestTiming.Current?.Stage("lock");
        if (!ReferenceEquals(pending, created))
        {
            _activity.RecordCoalesced();
        }
        try
        {
            return await pending.Value.WaitAsync(cancellationToken);
        }
        finally
        {
            _inflight.TryRemove(new KeyValuePair<string, Lazy<Task<ResolvedMediaAsset?>>>(
                descriptorKey, pending));
        }
    }

    private async Task<ResolvedMediaAsset?> ReadAsync(string descriptorKey, int maximumBytes)
    {
        var descriptor = await cache.GetAsync<MediaAssetDescriptor>(descriptorKey);
        if (descriptor == null || descriptor.PayloadBytes is <= 0 || descriptor.PayloadBytes > maximumBytes)
            return null;
        var payload = await cache.GetAsync<MediaAssetPayload>(descriptor.PayloadKey);
        if (payload?.Bytes is not { Length: > 0 } bytes ||
            bytes.Length != descriptor.PayloadBytes ||
            !Convert.ToHexStringLower(SHA256.HashData(bytes)).Equals(descriptor.Sha256, StringComparison.Ordinal))
            return null;
        var blurHash = payload.BlurHash;
        if (!payload.BlurHashComputed)
            blurHash = (await StorePayloadAsync(bytes,
                ApplicationCachePolicyRegistry.Resolve(ApplicationCacheCategory.Artwork))).BlurHash;
        if (blurHash is not null && descriptor.BlurHash != blurHash && !descriptor.IsStandIn)
            await cache.SetAsync(descriptorKey, descriptor with { BlurHash = blurHash },
                ApplicationCachePolicyRegistry.Resolve(ApplicationCacheCategory.Artwork).FreshFor);
        return new(bytes, descriptor.ContentType, descriptor.Sha256,
            descriptor.ETag, descriptor.LastModified, true, descriptor.IsStandIn);
    }

    private async Task<ResolvedMediaAsset?> FetchAsync(
        MediaAssetIdentity identity,
        string descriptorKey,
        Func<CancellationToken, Task<MediaAssetSource?>> fetch,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        try
        {
            var source = await fetch(cancellationToken);
            if (source?.Bytes is not { Length: > 0 } bytes ||
                bytes.Length > maximumBytes ||
                !source.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                return null;
            var policy = ApplicationCachePolicyRegistry.Resolve(ApplicationCacheCategory.Artwork);
            var freshFor = source.IsStandIn ? StandInFreshFor : policy.FreshFor;
            var selected = CreateVariant(source, identity, maximumBytes) with { IsStandIn = source.IsStandIn };
            var originalPayload = await StorePayloadAsync(bytes, policy);
            if (!originalPayload.Stored)
                return Asset(selected, false);

            var differentVariant = !bytes.AsSpan().SequenceEqual(selected.Bytes);
            if (!source.IsSizeSpecific && (differentVariant || originalPayload.BlurHash is not null &&
                (identity.Width.HasValue || identity.Height.HasValue)))
            {
                var originalSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
                await cache.SetAsync(
                    CacheKeyBuilder.BuildMediaAssetDescriptorKey(
                        identity with { Width = null, Height = null }),
                    new MediaAssetDescriptor(
                        CacheKeyBuilder.BuildMediaAssetPayloadKey(originalSha256),
                        originalSha256,
                        source.ContentType,
                        bytes.Length,
                        source.ETag,
                        source.LastModified,
                        originalPayload.BlurHash,
                        source.IsStandIn),
                    freshFor);
            }
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(selected.Bytes));
            var payloadKey = CacheKeyBuilder.BuildMediaAssetPayloadKey(sha256);
            var selectedPayload = differentVariant
                ? await StorePayloadAsync(selected.Bytes, policy)
                : originalPayload;
            if (!selectedPayload.Stored)
                return Asset(selected, false);
            await cache.SetAsync(
                descriptorKey,
                new MediaAssetDescriptor(
                    payloadKey, sha256, selected.ContentType, selected.Bytes.Length,
                    source.ETag, source.LastModified, selectedPayload.BlurHash, source.IsStandIn),
                freshFor);
            return Asset(selected, false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception,
                "Scoped media asset fetch failed for descriptor {DescriptorKey}", descriptorKey);
            return null;
        }
    }

    private async Task<StoredPayload> StorePayloadAsync(
        byte[] bytes,
        ApplicationCacheCategoryPolicy policy)
    {
        var key = CacheKeyBuilder.BuildMediaAssetPayloadKey(
            Convert.ToHexStringLower(SHA256.HashData(bytes)));
        var created = new Lazy<Task<StoredPayload>>(
            () => StorePayloadCoreAsync(key, bytes, policy), LazyThreadSafetyMode.ExecutionAndPublication);
        var pending = _payloadInflight.GetOrAdd(key, created);
        using var waiting = ReferenceEquals(pending, created) ? null : allstarr.Core.Operations.RequestTiming.Current?.Stage("lock");
        try
        {
            return await pending.Value;
        }
        finally
        {
            _payloadInflight.TryRemove(new KeyValuePair<string, Lazy<Task<StoredPayload>>>(key, pending));
        }
    }

    private async Task<StoredPayload> StorePayloadCoreAsync(
        string key,
        byte[] bytes,
        ApplicationCacheCategoryPolicy policy)
    {
        var existing = await cache.GetAsync<MediaAssetPayload>(key);
        string? blurHash;
        using (allstarr.Core.Operations.RequestTiming.Current?.Stage("render"))
            blurHash = existing is { BlurHashComputed: true } && existing.Bytes.AsSpan().SequenceEqual(bytes)
                ? existing.BlurHash
                : BlurHashEncoder.TryEncode(bytes);
        var stored = await cache.SetAsync(key, new MediaAssetPayload(bytes, blurHash, true), policy.FreshFor);
        return new(stored, blurHash);
    }

    private MediaAssetSource CreateVariant(
        MediaAssetSource source,
        MediaAssetIdentity identity,
        int maximumBytes)
    {
        if (identity.Width is null && identity.Height is null) return source;
        using var rendering = allstarr.Core.Operations.RequestTiming.Current?.Stage("render");
        try
        {
            using var data = SKData.CreateCopy(source.Bytes);
            using var codec = SKCodec.Create(data);
            var info = codec?.Info;
            if (info is not { Width: > 0, Height: > 0 })
                return source;
            var scale = Math.Min(
                identity.Width.HasValue ? identity.Width.Value / (double)info.Value.Width : 1,
                identity.Height.HasValue ? identity.Height.Value / (double)info.Value.Height : 1);
            if (scale >= 1) return source;
            var width = Math.Max(1, (int)Math.Round(info.Value.Width * scale));
            var height = Math.Max(1, (int)Math.Round(info.Value.Height * scale));
            // A JPEG or WebP cover decodes straight to a smaller size, so a 5000-pixel cover asked for as a thumbnail
            // costs a sixty-fourth of the memory and can be served small although it is too large to decode whole.
            var decoded = Enumerable.Range(1, 8).Select(eighths => codec!.GetScaledDimensions(eighths / 8f))
                .FirstOrDefault(size => size.Width >= width && size.Height >= height, new(info.Value.Width, info.Value.Height));
            if ((long)decoded.Width * decoded.Height > MaximumDecodedPixels) return source;
            using var original = SKBitmap.Decode(codec, new SKImageInfo(decoded.Width, decoded.Height, info.Value.ColorType,
                info.Value.AlphaType == SKAlphaType.Unpremul ? SKAlphaType.Premul : info.Value.AlphaType));
            if (original == null) return source;
            using var resized = new SKBitmap(new SKImageInfo(
                width, height, original.ColorType, original.AlphaType));
            if (!original.ScalePixels(
                    resized,
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)))
                return source;
            using var image = SKImage.FromBitmap(resized);
            var preservePng = identity.UserId == null && identity.ProviderAccountId == null &&
                identity.ResourceKind is "song" or "album" or "artist" && source.ContentType == "image/png";
            var format = original.AlphaType == SKAlphaType.Opaque && !preservePng
                ? SKEncodedImageFormat.Jpeg
                : SKEncodedImageFormat.Png;
            using var encoded = image.Encode(format, 85);
            var bytes = encoded?.ToArray();
            return bytes is not { Length: > 0 } || bytes.Length > maximumBytes
                ? source
                : new(bytes, format == SKEncodedImageFormat.Png ? "image/png" : "image/jpeg",
                    source.ETag, source.LastModified);
        }
        catch (Exception exception)
        {
            logger.LogDebug(exception,
                "Unable to create {Width}x{Height} media variant",
                identity.Width, identity.Height);
            return source;
        }
    }

    private static ResolvedMediaAsset Asset(MediaAssetSource source, bool fromCache) =>
        new(
            source.Bytes,
            source.ContentType,
            Convert.ToHexStringLower(SHA256.HashData(source.Bytes)),
            source.ETag,
            source.LastModified,
            fromCache,
            source.IsStandIn);

    private static void Validate(MediaAssetIdentity identity, int maximumBytes)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (maximumBytes is <= 0 or > 16 * 1024 * 1024 ||
            string.IsNullOrWhiteSpace(identity.ProviderId) ||
            string.IsNullOrWhiteSpace(identity.ResourceKind) ||
            string.IsNullOrWhiteSpace(identity.ResourceId) ||
            identity.Width is <= 0 ||
            identity.Height is <= 0)
            throw new ArgumentException("A complete bounded media asset identity is required.", nameof(identity));
    }

    private sealed record MediaAssetDescriptor(
        string PayloadKey,
        string Sha256,
        string ContentType,
        int PayloadBytes,
        string? ETag,
        DateTimeOffset? LastModified,
        string? BlurHash = null,
        bool IsStandIn = false);

    private sealed record MediaAssetPayload(byte[] Bytes, string? BlurHash = null, bool BlurHashComputed = false);

    private sealed record StoredPayload(bool Stored, string? BlurHash);
}
