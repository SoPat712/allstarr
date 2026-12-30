using allstarr.Core.Artwork;
using allstarr.Core.Caching;
using System.Collections.Concurrent;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Providers.Contracts;
using allstarr.Services.Local;

namespace allstarr.Core.Playback;

public sealed class ExternalPlaybackMetadataResolver(
    IProtocolProviderGateway providerGateway,
    IApplicationCache cache,
    IHttpClientFactory httpClientFactory,
    IPlatformClock clock,
    ILogger<ExternalPlaybackMetadataResolver> logger,
    ApplicationCacheActivityMetrics? activityMetrics = null,
    IServiceProvider? services = null) : IPlaybackMetadataResolver
{
    private const int MaximumArtworkBytes = 5 * 1024 * 1024;
    private static readonly TimeSpan MetadataCacheDuration = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan FailureCacheDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ListenerReadLimit = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, Lazy<Task<PlaybackTrackMetadata?>>> _inflight =
        new(StringComparer.Ordinal);
    private readonly ApplicationCacheActivityMetrics _activity =
        activityMetrics ?? new ApplicationCacheActivityMetrics();

    public async Task<PlaybackTrackMetadata?> ResolveAsync(string itemId, CancellationToken cancellationToken) =>
        ParseTrackIdentity(itemId) is { } identity
            ? await ResolveAsync(identity.Provider, identity.ExternalId,
                token => providerGateway.GetPublicSongAsync(identity.Provider, identity.ExternalId, token), cancellationToken)
            : null;

    /// <summary>
    /// A song of a service that only the listener's own account reaches has no public details, and a play without a title
    /// and a length never counts as a listen. It is read as the listener who plays it then, and kept for that listener only.
    /// </summary>
    public async Task<PlaybackTrackMetadata?> ResolveAsync(string itemId, ProtocolExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (await ResolveAsync(itemId, cancellationToken) is { } shared) return shared;
        if (ParseTrackIdentity(itemId) is not { } identity || context.Actor?.EffectiveUserId is not { } listener) return null;
        return await ResolveAsync(identity.Provider, $"{listener:N}:{identity.ExternalId}",
            token => providerGateway.GetSongAsync(context.Detached(clock.UtcNow.Add(ListenerReadLimit), token),
                identity.Provider, identity.ExternalId), cancellationToken);
    }

    private async Task<PlaybackTrackMetadata?> ResolveAsync(string provider, string keptAs,
        Func<CancellationToken, Task<Song?>> read, CancellationToken cancellationToken)
    {
        var cacheKey = CacheKeyBuilder.BuildPlaybackMetadataKey(provider, keptAs);
        var negativeKey = CacheKeyBuilder.BuildPlaybackMetadataNegativeKey(provider, keptAs);
        var cached = await cache.GetAsync<PlaybackMetadataCacheEntry>(cacheKey);
        if (cached != null)
        {
            if (cached.FreshUntil <= clock.UtcNow)
            {
                _activity.RecordStaleServe();
                _ = RefreshStaleAsync(read, cacheKey, negativeKey);
            }

            return cached.Metadata;
        }
        if (await cache.ExistsAsync(negativeKey)) return null;

        return await ResolveCoalescedAsync(read, cacheKey, negativeKey, cancellationToken);
    }

    private async Task<PlaybackTrackMetadata?> ResolveCoalescedAsync(
        Func<CancellationToken, Task<Song?>> read,
        string cacheKey,
        string negativeKey,
        CancellationToken cancellationToken)
    {
        var created = new Lazy<Task<PlaybackTrackMetadata?>>(
            () => ResolveUncachedAsync(read, cacheKey, negativeKey, cancellationToken),
            LazyThreadSafetyMode.ExecutionAndPublication);
        var pending = _inflight.GetOrAdd(cacheKey, created);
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
            _inflight.TryRemove(new(cacheKey, pending));
        }
    }

    private async Task<PlaybackTrackMetadata?> ResolveUncachedAsync(
        Func<CancellationToken, Task<Song?>> read,
        string cacheKey,
        string negativeKey,
        CancellationToken cancellationToken)
    {
        PlaybackTrackMetadata? metadata = null;
        try
        {
            if (await read(cancellationToken) is { } song)
            {
                metadata = new(song.Title, song.Artist, song.Album,
                    song.CoverArtUrlLarge ?? song.CoverArtUrl, song.Duration,
                    song.AlbumArtist, TrackNumber: song.Track);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            logger.LogDebug("Unable to resolve playback metadata.");
        }

        if (metadata == null)
        {
            await cache.SetStringAsync(negativeKey, "1", FailureCacheDuration);
            return null;
        }
        await cache.SetAsync(
            cacheKey,
            new PlaybackMetadataCacheEntry(metadata, clock.UtcNow.Add(MetadataCacheDuration)),
            MetadataCacheDuration +
            ApplicationCachePolicyRegistry.Resolve(ApplicationCacheCategory.CanonicalMetadata).StaleFor);
        return metadata;
    }

    private async Task RefreshStaleAsync(
        Func<CancellationToken, Task<Song?>> read,
        string cacheKey,
        string negativeKey)
    {
        try
        {
            await ResolveCoalescedAsync(read, cacheKey, negativeKey, CancellationToken.None);
        }
        catch (Exception)
        {
            logger.LogDebug("Stale playback metadata refresh failed.");
        }
    }

    public async Task<PlaybackArtwork?> ResolveArtworkAsync(
        string itemId,
        CancellationToken cancellationToken)
    {
        var identity = ParseTrackIdentity(itemId);
        if (identity == null) return null;
        try
        {
            var song = await providerGateway.GetPublicSongAsync(
                identity.Value.Provider, identity.Value.ExternalId, cancellationToken);
            var artworkUrl = song?.CoverArtUrlLarge ?? song?.CoverArtUrl;
            if (services != null && ProviderArtworkFallback.IsFallback(song?.ExternalProvider ?? identity.Value.Provider, artworkUrl, "track"))
            {
                var fallback = await ProviderArtworkFallback.ReadAsync(services, song?.ExternalProvider ?? identity.Value.Provider,
                    96, cancellationToken, artworkUrl);
                return fallback == null ? null : new PlaybackArtwork(fallback.Bytes, fallback.ContentType);
            }
            return await FetchAsync(artworkUrl, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            logger.LogDebug("Unable to resolve public playback artwork.");
            return null;
        }
    }

    /// <summary>
    /// The song's real cover, read as the listener, for writing into a file. A service that gives no cover of its own for
    /// a song shows its mark in apps; that mark is never a cover, so the saved art, the song as the listener reads it and
    /// then its album are asked instead, and nothing is returned when none of them has one.
    /// </summary>
    public async Task<PlaybackArtwork?> ResolveArtworkAsync(string itemId, ProtocolExecutionContext context, CancellationToken cancellationToken)
    {
        var identity = ParseTrackIdentity(itemId);
        if (identity == null) return null;
        var (provider, externalId) = identity.Value;
        bool Missing(string? url) => string.IsNullOrWhiteSpace(url) || ProviderArtworkFallback.IsFallback(provider, url, "song");
        try
        {
            var url = await providerGateway.GetStoredSongArtworkAsync(context, provider, externalId);
            Song? song = null;
            if (Missing(url))
            {
                song = await providerGateway.GetSongAsync(context, provider, externalId);
                url = song?.CoverArtUrlLarge ?? song?.CoverArtUrl;
            }
            if (Missing(url))
                url = (await providerGateway.GetPublicArtworkUriAsync(provider, ProviderResourceKind.Track, externalId, cancellationToken))?.AbsoluteUri;
            if (Missing(url) && LocalLibraryService.ParseExternalResource(song?.AlbumId ?? "") is { isExternal: true, type: "album", provider: { } albumProvider, externalId: { } albumId })
                url = (await providerGateway.GetAlbumAsync(context, albumProvider, albumId))?.CoverArtUrl;
            return Missing(url) ? null : await FetchAsync(url, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            logger.LogDebug("Unable to resolve a song's cover.");
            return null;
        }
    }

    private async Task<PlaybackArtwork?> FetchAsync(string? artworkUrl, CancellationToken cancellationToken)
    {
        if (!OutboundRequestGuard.TryCreateSafeHttpUri(
                artworkUrl, out var artworkUri, out _) || artworkUri == null)
            return null;
        using var response = await httpClientFactory.CreateClient(OutboundRequestGuard.MetadataHttpClientName).GetAsync(
            artworkUri, cancellationToken);
        var contentType = response.Content.Headers.ContentType?.MediaType;
        if (!response.IsSuccessStatusCode ||
            contentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true ||
            response.Content.Headers.ContentLength > MaximumArtworkBytes)
            return null;
        await response.Content.LoadIntoBufferAsync(MaximumArtworkBytes, cancellationToken);
        return new PlaybackArtwork(
            await response.Content.ReadAsByteArrayAsync(cancellationToken),
            contentType);
    }

    internal static (string Provider, string ExternalId)? ParseTrackIdentity(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId) || !itemId.StartsWith("ext-", StringComparison.OrdinalIgnoreCase))
            return null;

        var remainder = itemId[4..];
        const string marker = "-song-";
        var markerIndex = remainder.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (markerIndex > 0 && markerIndex + marker.Length < remainder.Length)
            return (remainder[..markerIndex], remainder[(markerIndex + marker.Length)..]);

        var separator = remainder.IndexOf('-');
        return separator > 0 && separator + 1 < remainder.Length
            ? (remainder[..separator], remainder[(separator + 1)..])
            : null;
    }

    private sealed record PlaybackMetadataCacheEntry(
        PlaybackTrackMetadata Metadata,
        DateTimeOffset FreshUntil);
}
