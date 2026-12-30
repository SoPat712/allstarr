using allstarr.Models.Settings;

namespace allstarr.Core.Caching;

public enum ApplicationCacheCategory
{
    SearchResults,
    PlaylistDiscovery,
    DerivedProjection,
    CanonicalMetadata,
    ProviderResponse,
    Artwork,
    Lyrics,
    TemporaryAudio,
    NegativeResult,
    Coordination,
    AudioQuality
}

public enum ApplicationCacheStorageTier
{
    Metadata,
    Media
}

public enum ApplicationCacheWarmingRule
{
    None,
    VisibleOrSelected,
    OnDemand
}

public sealed record ApplicationCacheCategoryPolicy(
    ApplicationCacheCategory Category,
    string Owner,
    ApplicationCacheStorageTier StorageTier,
    TimeSpan FreshFor,
    TimeSpan StaleFor,
    long MaximumBytes,
    int MaximumEntries,
    ApplicationCacheWarmingRule WarmingRule,
    string InvalidationTrigger);

/// <summary>Who owns each cache key and how long it is kept. Nothing that can't be rebuilt belongs in the cache.</summary>
public static class ApplicationCachePolicyRegistry
{
    private const long Megabyte = 1024L * 1024L;

    public static ApplicationCacheCategory Classify(string key)
    {
        return TryClassify(key, out var category)
            ? category
            : ApplicationCacheCategory.ProviderResponse;
    }

    /// <summary>A key no category owns is not cached, so a new kind of key, or a new version of one, is added here.</summary>
    public static bool TryClassify(string key, out ApplicationCacheCategory category)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        category = default;

        if (key.StartsWith("audio_quality:", StringComparison.Ordinal))
            category = ApplicationCacheCategory.AudioQuality;
        if (CacheKeyBuilder.IsMediaAssetPayloadKey(key) ||
            StartsWithAny(key, "media:descriptor:v5:", "playlist:artwork-descriptor:v1:", "artwork:image:v1:"))
            category = ApplicationCacheCategory.Artwork;
        if (StartsWithAny(key, "lyrics:v2:", "lyrics:v3:", "lyrics:v4:", "lyrics:v5:", "lyrics:id:v2:", "lyrics:translation:v3:", "lrclib:automatic:v2:", "lyrics:miss:v1:"))
            category = ApplicationCacheCategory.Lyrics;
        if (StartsWithAny(
                key,
                "negative:playback:metadata:v1:",
                "negative:playback:better:v1:",
                "negative:playback:route:v1:",
                "negative:musicbrainz:",
                "playback:availability:",
                "item-details:unknown-song:"))
            category = ApplicationCacheCategory.NegativeResult;
        if (StartsWithAny(key, "playback:signal:dedupe:v1:", "playback:signal:dedupe:v2:", "playback:listed:v1:"))
            category = ApplicationCacheCategory.Coordination;
        if (StartsWithAny(
                key,
                "metadata:album:v1:",
                "metadata:artist:v1:",
                "musicbrainz:",
                "playback:metadata:v1:"))
            category = ApplicationCacheCategory.CanonicalMetadata;
        if (StartsWithAny(key, "search:v2:", "search:v3:", "search:v4:"))
            category = ApplicationCacheCategory.SearchResults;
        if (key.StartsWith("playlist:discovery:v3:", StringComparison.Ordinal))
            category = ApplicationCacheCategory.PlaylistDiscovery;
        if (StartsWithAny(key, "track-matches:summary:v1:", "feed:read:v1:", "artist-review:library:", "album-review:library:", "promotion:naming-detection:"))
            category = ApplicationCacheCategory.DerivedProjection;
        if (key.StartsWith("spotify:source-user:", StringComparison.Ordinal))
            category = ApplicationCacheCategory.ProviderResponse;
        if (StartsWithAny(
                key,
                "odesli:tidal-to-spotify:v2:",
                "odesli:url-to-spotify:v2:",
                "odesli:translate:v2:",
                "cross-links:v2:",
                "search-link:v1:",
                "match:choices:v1:",
                "lyrics:services:",
                "lyrics:order:v1:",
                "music:listenbrainz:",
                "music:deezer-public:",
                "playlist:charts:",
                "jellyfin:catalog-type:",
                "protocol:metadata:v1:",
                "protocol:metadata:v2:",
                "jellyfin:item-type:v1:",
                "jellyfin:item-type:v2:",
                "backend:libraries:v1:",
                "playback:route:available:v1:"))
            category = ApplicationCacheCategory.ProviderResponse;
        // What the services add to an artist's or an album's page took several searches to find, so it has its own place
        // beside the records those searches leave.
        if (StartsWithAny(key, "protocol:metadata:v2:library-additions:", "protocol:metadata:v2:album-twins:"))
            category = ApplicationCacheCategory.CanonicalMetadata;

        return category != default ||
               StartsWithAny(key, "search:v2:", "search:v3:", "search:v4:");
    }

    public static ApplicationCacheCategoryPolicy Resolve(string key, CacheSettings? settings = null) =>
        Resolve(Classify(key), settings);

    public static IReadOnlyList<ApplicationCacheCategoryPolicy> All(CacheSettings? settings = null) =>
        Enum.GetValues<ApplicationCacheCategory>()
            .Select(category => Resolve(category, settings))
            .ToArray();

    public static bool IsEnabled(string key, CacheSettings? settings = null) =>
        IsEnabled(Classify(key), settings);

    public static bool IsEnabled(
        ApplicationCacheCategory category,
        CacheSettings? settings = null)
    {
        settings ??= new CacheSettings();
        return !settings.CategoryEnabled.TryGetValue(category.ToString(), out var enabled) || enabled;
    }

    public static ApplicationCacheCategoryPolicy Resolve(
        ApplicationCacheCategory category,
        CacheSettings? settings = null)
    {
        settings ??= new CacheSettings();
        ApplicationCacheCategoryPolicy policy = category switch
        {
            ApplicationCacheCategory.SearchResults => new(
                category, "provider-search", ApplicationCacheStorageTier.Metadata,
                settings.SearchResultsTTL, TimeSpan.Zero, 16 * Megabyte, 10_000,
                ApplicationCacheWarmingRule.None, "query-or-account-revision"),
            ApplicationCacheCategory.PlaylistDiscovery => new(
                category, "playlist-discovery", ApplicationCacheStorageTier.Metadata,
                TimeSpan.FromMinutes(5), TimeSpan.Zero, 16 * Megabyte, 10_000,
                ApplicationCacheWarmingRule.VisibleOrSelected, "provider-account-or-source-revision"),
            ApplicationCacheCategory.DerivedProjection => new(
                category, "admin-read-model", ApplicationCacheStorageTier.Metadata,
                TimeSpan.FromMinutes(5), TimeSpan.Zero, 16 * Megabyte, 10_000,
                ApplicationCacheWarmingRule.VisibleOrSelected, "database-revision"),
            ApplicationCacheCategory.CanonicalMetadata => new(
                category, "canonical-media", ApplicationCacheStorageTier.Metadata,
                settings.MetadataTTL, TimeSpan.FromHours(12), 96 * Megabyte, 100_000,
                ApplicationCacheWarmingRule.VisibleOrSelected, "provider-or-library-revision"),
            ApplicationCacheCategory.ProviderResponse => new(
                category, "provider-gateway", ApplicationCacheStorageTier.Metadata,
                settings.MetadataTTL, TimeSpan.FromMinutes(30), 64 * Megabyte, 30_000,
                ApplicationCacheWarmingRule.None, "provider-account-or-storefront-revision"),
            ApplicationCacheCategory.AudioQuality => new(
                category, "audio-quality", ApplicationCacheStorageTier.Media,
                TimeSpan.FromDays(30), TimeSpan.Zero, 4 * Megabyte, 20_000,
                ApplicationCacheWarmingRule.None, "file-size-or-modification-time"),
            ApplicationCacheCategory.Artwork => new(
                category, "media-assets", ApplicationCacheStorageTier.Media,
                settings.ProxyImagesTTL, TimeSpan.FromDays(1),
                Math.Max(Megabyte, settings.MediaMaximumMegabytes * Megabyte),
                Math.Max(1, settings.MediaCleanupFileLimit),
                ApplicationCacheWarmingRule.VisibleOrSelected, "resource-or-artwork-revision"),
            ApplicationCacheCategory.Lyrics => new(
                category, "lyrics-routing", ApplicationCacheStorageTier.Media,
                settings.LyricsTTL, TimeSpan.FromDays(1), 96 * Megabyte, 100_000,
                ApplicationCacheWarmingRule.OnDemand, "provider-or-track-revision"),
            ApplicationCacheCategory.TemporaryAudio => new(
                category, "playback-delivery", ApplicationCacheStorageTier.Media,
                settings.TranscodeCacheTTL, TimeSpan.Zero, 128 * Megabyte, 512,
                ApplicationCacheWarmingRule.None, "playback-complete-or-expiry"),
            ApplicationCacheCategory.NegativeResult => new(
                category, "provider-gateway", ApplicationCacheStorageTier.Metadata,
                TimeSpan.FromMinutes(2), TimeSpan.Zero, 8 * Megabyte, 10_000,
                ApplicationCacheWarmingRule.None, "provider-account-or-query-change"),
            ApplicationCacheCategory.Coordination => new(
                category, "runtime-coordination", ApplicationCacheStorageTier.Metadata,
                TimeSpan.FromMinutes(5), TimeSpan.Zero, 8 * Megabyte, 20_000,
                ApplicationCacheWarmingRule.None, "operation-complete-or-expiry"),
            _ => throw new ArgumentOutOfRangeException(nameof(category), category, null)
        };
        var categoryKey = category.ToString();
        var maximumEntries = settings.CategoryMaximumEntries.TryGetValue(categoryKey, out var configuredEntries)
            ? Math.Clamp(configuredEntries, 1, 1_000_000)
            : policy.MaximumEntries;
        var maximumBytes = settings.CategoryMaximumMegabytes.TryGetValue(categoryKey, out var configuredMegabytes)
            ? Math.Clamp(configuredMegabytes, 1, 1024 * 1024) * Megabyte
            : policy.MaximumBytes;
        return policy with
        {
            MaximumEntries = maximumEntries,
            MaximumBytes = maximumBytes
        };
    }

    // Every cache read and write asks this for each kind of key, so the prefixes stay off the heap.
    private static bool StartsWithAny(string key, params ReadOnlySpan<string> prefixes)
    {
        foreach (var prefix in prefixes)
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
