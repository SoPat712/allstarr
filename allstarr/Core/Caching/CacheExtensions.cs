using Microsoft.Extensions.Options;
using allstarr.Models.Settings;

namespace allstarr.Core.Caching;

public static class CacheExtensions
{
    private static CacheSettings? _cacheSettings;
    private static readonly object _lock = new();

    public static void InitializeCacheSettings(IServiceProvider serviceProvider)
    {
        lock (_lock)
        {
            if (_cacheSettings == null)
            {
                var options = serviceProvider.GetService<IOptions<CacheSettings>>();
                _cacheSettings = options?.Value ?? new CacheSettings();
            }
        }
    }

    private static readonly CacheSettings Defaults = new();

    /// <summary>The configured settings once the host has started, the defaults before that and in tools without a host.</summary>
    public static CacheSettings GetCacheSettings() => _cacheSettings ?? Defaults;

    public static ApplicationCacheCategoryPolicy Policy(ApplicationCacheCategory category) =>
        ApplicationCachePolicyRegistry.Resolve(category, GetCacheSettings());

    private static ApplicationCacheCategoryPolicy Policy(
        ApplicationCacheCategory category,
        TimeSpan freshFor) =>
        Policy(category) with { FreshFor = freshFor };

    public static TimeSpan PlaylistImagesTTL =>
        Policy(ApplicationCacheCategory.Artwork, GetCacheSettings().PlaylistImagesTTL).FreshFor;
    public static TimeSpan LyricsTTL =>
        Policy(ApplicationCacheCategory.Lyrics).FreshFor;
    public static TimeSpan GenreTTL =>
        Policy(ApplicationCacheCategory.CanonicalMetadata, GetCacheSettings().GenreTTL).FreshFor;
    public static TimeSpan MetadataTTL =>
        Policy(ApplicationCacheCategory.CanonicalMetadata).FreshFor;
    public static TimeSpan OdesliLookupTTL =>
        Policy(ApplicationCacheCategory.ProviderResponse, GetCacheSettings().OdesliLookupTTL).FreshFor;
    public static TimeSpan ProxyImagesTTL =>
        Policy(ApplicationCacheCategory.Artwork).FreshFor;
    public static TimeSpan TranscodeCacheTTL =>
        Policy(ApplicationCacheCategory.TemporaryAudio).FreshFor;
}
