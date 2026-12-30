namespace allstarr.Core.Caching;

/// <summary>A cache that may lose anything at any time: a failure costs speed, never saved state or an answer.</summary>
public interface IApplicationCache
{
    bool IsEnabled { get; }

    Task<string?> GetStringAsync(string key);

    Task<T?> GetAsync<T>(string key) where T : class;

    Task<bool> SetStringAsync(string key, string value, TimeSpan? expiry = null);

    Task<bool> SetAsync<T>(string key, T value, TimeSpan? expiry = null) where T : class;

    Task<bool> DeleteAsync(string key);

    Task<bool> ExistsAsync(string key);

    Task<int> DeleteByPatternAsync(string pattern);

    Task<int> PurgeAllAsync();
}

public interface IApplicationCacheWriteObserver
{
    void Written(string key);
}
