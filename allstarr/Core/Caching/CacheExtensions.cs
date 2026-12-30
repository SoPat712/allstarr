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
    private static CacheSettings GetCacheSettings() => _cacheSettings ?? Defaults;

    public static TimeSpan LyricsTTL => GetCacheSettings().LyricsTTL;
    public static TimeSpan OdesliLookupTTL => GetCacheSettings().OdesliLookupTTL;
}
