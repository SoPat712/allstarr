using allstarr.Core.Artwork;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Caching;

public sealed record FileMediaCacheOptions(
    string RootPath,
    long MaximumBytes = 512L * 1024 * 1024,
    int MaximumEntryBytes = 16 * 1024 * 1024,
    int MaximumCleanupFiles = 10_000,
    int CleanupIntervalMinutes = 15,
    string? MetadataRootPath = null)
{
    public static FileMediaCacheOptions FromConfiguration(IConfiguration configuration)
    {
        const long mebibyte = 1024L * 1024;
        var maximumBytes = configuration.GetValue<long?>("Cache:MediaMaximumBytes") ??
                           (configuration.GetValue<long?>("Cache:MediaMaximumMegabytes") ?? 512) * mebibyte;
        var maximumEntryBytes = configuration.GetValue<int?>("Cache:MediaMaximumEntryBytes") ??
                                checked((int)((configuration.GetValue<int?>("Cache:MediaMaximumEntryMegabytes") ?? 16) * mebibyte));
        var cleanupLimit = configuration.GetValue<int?>("Cache:MediaCleanupFileLimit") ?? 10_000;
        var cleanupIntervalMinutes = Math.Clamp(
            configuration.GetValue<int?>("Cache:MediaCleanupMinutes") ?? 15,
            1,
            24 * 60);

        maximumBytes = Math.Clamp(maximumBytes, 16 * mebibyte, 1024L * 1024 * mebibyte);
        maximumEntryBytes = Math.Clamp(
            maximumEntryBytes,
            64 * 1024,
            (int)Math.Min(maximumBytes, int.MaxValue));
        cleanupLimit = Math.Clamp(cleanupLimit, 100, 100_000);

        // Startup fills Cache:MediaDirectory from the data folder; the fallback names the same place.
        var dataDirectory = configuration["Storage:DataDirectory"] ?? "/app/data";
        return new FileMediaCacheOptions(
            configuration["Cache:MediaDirectory"] ?? Path.Combine(dataDirectory, "cache", "media"),
            maximumBytes,
            maximumEntryBytes,
            cleanupLimit,
            cleanupIntervalMinutes,
            Path.Combine(dataDirectory, "cache", "metadata"));
    }
}

public sealed record FileMediaCacheMaintenancePreview(
    int ScannedFiles,
    bool ScanLimitReached,
    int TemporaryFiles,
    int MalformedMetadataFiles,
    int OrphanedMetadataFiles,
    int OrphanedPayloadFiles,
    int ExpiredEntries,
    int NoExpiryEntries,
    int OverQuotaEntries,
    long ReclaimableBytes,
    int CleanupIntervalSeconds,
    DateTimeOffset? LastCleanupAt,
    int LastCleanupDeletedEntries,
    DateTimeOffset CapturedAt);

public sealed record UnreferencedMediaPayloadPreview(
    IReadOnlyList<string> Keys,
    long ReclaimableBytes,
    bool ScanLimitReached);

/// <summary>
/// Bounded disk cache for artwork and other reconstructable media payloads.
/// Cache keys are hashed before becoming paths and original keys live only in sidecars.
/// </summary>
public sealed partial class FileMediaApplicationCache : IApplicationCache, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly FileMediaCacheOptions _options;
    private readonly IPlatformClock _clock;
    private readonly allstarr.Models.Settings.CacheSettings _settings;
    private readonly ILogger<FileMediaApplicationCache> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _hits;
    private long _misses;
    private long _writes;
    private long _evictions;
    private long _lastCleanupUnixMilliseconds;
    private int _lastCleanupDeletedEntries;

    public FileMediaApplicationCache(
        IConfiguration configuration,
        IPlatformClock clock,
        ILogger<FileMediaApplicationCache> logger,
        Microsoft.Extensions.Options.IOptions<allstarr.Models.Settings.CacheSettings>? configuredSettings = null)
        : this(
            FileMediaCacheOptions.FromConfiguration(configuration),
            clock,
            logger,
            configuredSettings)
    {
    }

    public FileMediaApplicationCache(
        FileMediaCacheOptions options,
        IPlatformClock clock,
        ILogger<FileMediaApplicationCache> logger,
        Microsoft.Extensions.Options.IOptions<allstarr.Models.Settings.CacheSettings>? configuredSettings = null)
    {
        _options = options;
        _settings = configuredSettings?.Value ?? new();
        _clock = clock;
        _logger = logger;
    }

    public bool IsEnabled =>
        _options.MaximumBytes > 0 &&
        _options.MaximumEntryBytes > 0 &&
        !string.IsNullOrWhiteSpace(_options.RootPath);

    public TimeSpan CleanupInterval => TimeSpan.FromMinutes(_options.CleanupIntervalMinutes);

    public async Task<ApplicationCacheTierUsage> GetUsageAsync(
        CancellationToken cancellationToken = default) =>
        (await GetUsageWithCategoriesAsync(cancellationToken)).Usage;

    public async Task<IReadOnlyDictionary<ApplicationCacheCategory, ApplicationCacheCategoryUsage>>
        GetCategoryUsageAsync(CancellationToken cancellationToken = default) =>
        (await GetUsageWithCategoriesAsync(cancellationToken)).Categories;

    public async Task<string?> GetStringAsync(string key) => (await ReadEntryAsync(key))?.Value;

    internal async Task<(string Value, TimeSpan Remaining)?> ReadEntryAsync(string key) =>
        await ReadStoredAsync(key) is { } entry ? (entry.Text ?? Encoding.UTF8.GetString(entry.Bytes.Span), entry.Remaining) : null;

    /// <summary>
    /// An entry as it waits to be written (<c>Text</c>), or as its file holds it (<c>Bytes</c>). Covers of several
    /// megabytes are read here all day, so a stored entry is checked and parsed from its bytes, never through a string.
    /// </summary>
    private async Task<(string? Text, ReadOnlyMemory<byte> Bytes, TimeSpan Remaining)?> ReadStoredAsync(string key)
    {
        if (!CanStore(key))
        {
            Interlocked.Increment(ref _misses);
            return null;
        }

        lock (_pendingLock)
        {
            if (_pendingValues.TryGetValue(key, out var pending))
            {
                if (pending.Value != null && pending.ExpiresAt > _clock.UtcNow)
                {
                    pending.LastAccessAt = _clock.UtcNow;
                    Interlocked.Increment(ref _hits);
                    return (pending.Value, default, pending.ExpiresAt - _clock.UtcNow);
                }
                Interlocked.Increment(ref _misses);
                return null;
            }
            // Provider searches still skip busy storage; media reads do not share the writer gate.
            if (ApplicationCachePayloadPolicy.IsRestartSafe(key) && _gate.CurrentCount == 0)
            {
                Interlocked.Increment(ref _misses);
                return null;
            }
            // Pending values cover writes already in progress; new writes and maintenance yield to these readers.
            _activeReaders++;
        }
        try
        {
            var paths = PathsFor(key);
            var metadata = await ReadMetadataAsync(paths.Metadata);
            if (metadata is null ||
                !string.Equals(metadata.Key, key, StringComparison.Ordinal) ||
                !File.Exists(paths.Payload))
            {
                Interlocked.Increment(ref _misses);
                return null;
            }

            if (metadata.ExpiresAt is not null && metadata.ExpiresAt <= _clock.UtcNow)
            {
                QueueWrite(key, null);
                Interlocked.Increment(ref _misses);
                return null;
            }

            if (ApplicationCachePayloadPolicy.IsRestartSafe(key) && FileLength(paths.Payload) > _options.MaximumEntryBytes + 3L) return null;
            ReadOnlyMemory<byte> value = await File.ReadAllBytesAsync(paths.Payload);
            if (value.Span.StartsWith(Encoding.UTF8.Preamble)) value = value[Encoding.UTF8.Preamble.Length..];
            if ((ApplicationCachePayloadPolicy.IsRestartSafe(key) && (metadata.ExpiresAt is null || metadata.PayloadHash is null)) ||
                (metadata.PayloadHash is not null && metadata.PayloadHash != PayloadHash(value.Span)))
            {
                Interlocked.Increment(ref _misses);
                return null;
            }
            metadata = metadata with { LastAccessAt = _clock.UtcNow };
            Enqueue(new(key, null, default, default, null, 0, metadata));
            Interlocked.Increment(ref _hits);
            return (null, value, (metadata.ExpiresAt ?? DateTimeOffset.MaxValue) - _clock.UtcNow);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Disk media cache GET failed for key {Key}", key);
            Interlocked.Increment(ref _misses);
            return null;
        }
        finally
        {
            lock (_pendingLock) _activeReaders--;
        }
    }

    public async Task<T?> GetAsync<T>(string key) where T : class
    {
        if (await ReadStoredAsync(key) is not { } entry) return null;
        using var serialization = RequestTiming.Current?.Stage("serialize");
        try
        {
            return entry.Text != null ? JsonSerializer.Deserialize<T>(entry.Text) : JsonSerializer.Deserialize<T>(entry.Bytes.Span);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public Task<bool> SetStringAsync(string key, string value, TimeSpan? expiry = null) =>
        WriteAsync(key, value, expiry);

    private async Task<bool> PersistEntryAsync(PendingWrite write)
    {
        var key = write.Key;
        var value = write.Value!;
        if (!CanStore(key) || write.ExpiresAt <= _clock.UtcNow)
        {
            return false;
        }

        if (ApplicationCachePayloadPolicy.IsRestartSafe(key) && !CanPersistMetadata(value)) return false;
        var payloadBytes = Encoding.UTF8.GetByteCount(value);
        if (payloadBytes > _options.MaximumEntryBytes)
        {
            _logger.LogWarning(
                "Disk media cache rejected {Bytes} byte payload for key {Key}; limit is {Limit}",
                payloadBytes,
                key,
                _options.MaximumEntryBytes);
            return false;
        }

        await WaitForWriteAsync();
        try
        {
            // A newer write of this key owns it now; this older value must not land after it.
            if (IsSuperseded(write)) return true;
            if (write.ExpiresAt <= _clock.UtcNow) return false;
            var paths = PathsFor(key);
            Directory.CreateDirectory(paths.Directory);
            var bytes = Encoding.UTF8.GetBytes(value);
            await WritePayloadAsync(paths.Payload, bytes);
            DateTimeOffset lastAccessAt;
            lock (_pendingLock) lastAccessAt = write.LastAccessAt;
            await WriteMetadataAsync(
                paths.Metadata,
                new MediaEntryMetadata(
                    key,
                    payloadBytes,
                    write.ExpiresAt,
                    lastAccessAt,
                    write.WrittenAt,
                    PayloadHash(bytes),
                    write.ListenerId));
            TrackStored(key, payloadBytes, write.ExpiresAt, lastAccessAt);
            Interlocked.Add(ref _evictions, await TrimToQuotaAsync());
            Interlocked.Increment(ref _writes);
            return true;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Disk media cache SET failed for key {Key}", key);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<bool> SetAsync<T>(string key, T value, TimeSpan? expiry = null) where T : class
    {
        using var serialization = RequestTiming.Current?.Stage("serialize");
        try
        {
            return SetStringAsync(key, JsonSerializer.Serialize(value), expiry);
        }
        catch (JsonException)
        {
            return Task.FromResult(false);
        }
    }

    public async Task<bool> DeleteAsync(string key)
    {
        await FlushWritesAsync();
        return await DeleteEntryAsync(key);
    }

    private async Task<bool> DeleteEntryAsync(string key, PendingWrite? write = null)
    {
        await WaitForWriteAsync();
        try
        {
            if (write != null && IsSuperseded(write)) return false;
            var paths = PathsFor(key);
            var existed = File.Exists(paths.Payload) || File.Exists(paths.Metadata);
            DeleteFiles(key, paths);
            if (existed)
            {
                Interlocked.Increment(ref _evictions);
            }

            return existed;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Disk media cache DELETE failed for key {Key}", key);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> ExistsAsync(string key) =>
        await GetStringAsync(key) is not null;

    public async Task<int> DeleteByPatternAsync(string pattern)
    {
        await FlushWritesAsync();
        await WaitForWriteAsync();
        try
        {
            var matcher = ApplicationCachePayloadPolicy.PatternMatcher(pattern);
            var matches = ReadAllMetadata()
                .Where(item => matcher(item.Key))
                .ToArray();
            foreach (var match in matches)
            {
                DeleteFiles(match.Key);
            }

            Interlocked.Add(ref _evictions, matches.Length);
            return matches.Length;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Disk media cache pattern delete failed for {Pattern}", pattern);
            return 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> PurgeAllAsync()
    {
        await FlushWritesAsync();
        await WaitForWriteAsync();
        try
        {
            var deleted = CacheFiles("*.json").Count();
            foreach (var root in CacheRoots.Where(Directory.Exists)) Directory.Delete(root, recursive: true);
            Interlocked.Add(ref _evictions, deleted);
            return deleted;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Disk media cache purge failed");
            return 0;
        }
        finally
        {
            ResetIndex();
            _gate.Release();
        }
    }

    public async Task<int> DeleteCategoryAsync(ApplicationCacheCategory category)
    {
        await FlushWritesAsync();
        await WaitForWriteAsync();
        try
        {
            var matches = ReadAllMetadata()
                .Where(item => ApplicationCachePolicyRegistry.Classify(item.Key) == category)
                .ToArray();
            foreach (var match in matches)
            {
                DeleteFiles(match.Key);
            }

            Interlocked.Add(ref _evictions, matches.Length);
            return matches.Length;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Disk media cache category purge failed for {Category}", category);
            return 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Removes what has expired and what is over the limits, from the index alone. The full cleanup reads every
    /// sidecar, with writes waiting, to find what the index can't know: leftovers and files changed behind the cache.
    /// </summary>
    internal async Task<int> RemoveExpiredAsync(CancellationToken cancellationToken)
    {
        await CountEntriesAsync(cancellationToken);
        await FlushWritesAsync().WaitAsync(cancellationToken);
        await WaitForWriteAsync(cancellationToken);
        try
        {
            var now = _clock.UtcNow;
            var expired = await ReadIndexAsync(index => index.Entries
                .Where(item => item.Value.ExpiresAt is null || item.Value.ExpiresAt <= now)
                .Select(item => item.Key).ToArray(), cancellationToken);
            foreach (var key in expired) DeleteFiles(key);
            var deleted = expired.Length + await TrimToQuotaAsync();
            NoteCleanup(deleted);
            return deleted;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Disk media cache cleanup failed");
            return 0;
        }
        finally { _gate.Release(); }
    }

    private void NoteCleanup(int deleted)
    {
        Interlocked.Add(ref _evictions, deleted);
        Volatile.Write(ref _lastCleanupDeletedEntries, deleted);
        Interlocked.Exchange(ref _lastCleanupUnixMilliseconds, _clock.UtcNow.ToUnixTimeMilliseconds());
    }

    public async Task<int> CleanupAsync(CancellationToken cancellationToken = default)
    {
        await FlushWritesAsync().WaitAsync(cancellationToken);
        await WaitForWriteAsync(cancellationToken);
        try
        {
            var deleted = CleanupOrphanedFiles();
            foreach (var metadata in ReadAllMetadata())
            {
                if (metadata.ExpiresAt is not null && metadata.ExpiresAt > _clock.UtcNow)
                {
                    continue;
                }

                DeleteFiles(metadata.Key);
                deleted++;
            }

            // Cleanup removes sidecars it cannot read back to a key, and files can change behind the cache, so the
            // trim below counts the folder afresh and the index starts again from what is there.
            ResetIndex();
            deleted += await TrimToQuotaAsync();
            NoteCleanup(deleted);
            return deleted;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Disk media cache cleanup failed");
            return 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<FileMediaCacheMaintenancePreview> PreviewCleanupAsync(
        CancellationToken cancellationToken = default)
    {
        await FlushWritesAsync().WaitAsync(cancellationToken);
        await WaitForWriteAsync(cancellationToken);
        try
        {
            if (!CacheRoots.Any(Directory.Exists))
            {
                return new FileMediaCacheMaintenancePreview(
                    0, false, 0, 0, 0, 0, 0, 0, 0, 0,
                    Math.Max(60, (int)CleanupInterval.TotalSeconds),
                    LastCleanupAt(),
                    Volatile.Read(ref _lastCleanupDeletedEntries),
                    _clock.UtcNow);
            }

            var files = CacheFiles("*")
                .OrderBy(path => path, StringComparer.Ordinal)
                .Take(Math.Max(1, _options.MaximumCleanupFiles) + 1)
                .ToArray();
            var scanLimitReached = files.Length > _options.MaximumCleanupFiles;
            var scanned = files.Take(_options.MaximumCleanupFiles).ToArray();
            var temporary = scanned.Where(path =>
                    path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var metadataFiles = scanned.Where(path =>
                    path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var payloadFiles = scanned.Where(path =>
                    path.EndsWith(".payload", StringComparison.OrdinalIgnoreCase))
                .ToArray();

            var malformedMetadata = 0;
            var orphanedMetadata = 0;
            var expiredEntries = 0;
            var noExpiryEntries = 0;
            long reclaimableBytes = temporary.Sum(FileLength);
            var validEntries = new List<MediaEntryMetadata>();

            foreach (var metadataPath in metadataFiles)
            {
                MediaEntryMetadata? metadata;
                try
                {
                    metadata = JsonSerializer.Deserialize<MediaEntryMetadata>(
                        File.ReadAllText(metadataPath, Encoding.UTF8),
                        JsonOptions);
                }
                catch
                {
                    metadata = null;
                }

                if (metadata is null || !ApplicationCachePayloadPolicy.IsValidKey(metadata.Key))
                {
                    malformedMetadata++;
                    reclaimableBytes += FileLength(metadataPath);
                    continue;
                }

                var expected = PathsFor(metadata.Key);
                var payloadPath = Path.ChangeExtension(metadataPath, ".payload");
                var validPair = File.Exists(payloadPath) &&
                                string.Equals(
                                    Path.GetFullPath(metadataPath),
                                    Path.GetFullPath(expected.Metadata),
                                    StringComparison.Ordinal);
                if (!validPair)
                {
                    orphanedMetadata++;
                    reclaimableBytes += FileLength(metadataPath) + FileLength(payloadPath);
                    continue;
                }

                if (metadata.ExpiresAt is not null && metadata.ExpiresAt <= _clock.UtcNow)
                {
                    expiredEntries++;
                    reclaimableBytes += FileLength(metadataPath) + FileLength(payloadPath);
                    continue;
                }

                if (metadata.ExpiresAt is null)
                {
                    noExpiryEntries++;
                    reclaimableBytes += FileLength(metadataPath) + FileLength(payloadPath);
                    continue;
                }

                validEntries.Add(metadata);
            }

            var orphanedPayloads = payloadFiles.Count(path =>
                !File.Exists(Path.ChangeExtension(path, ".json")));
            reclaimableBytes += payloadFiles
                .Where(path => !File.Exists(Path.ChangeExtension(path, ".json")))
                .Sum(FileLength);

            var candidates = new EntryIndex();
            foreach (var entry in validEntries)
                candidates.Set(entry.Key, IndexEntry.For(entry.Key, entry.PayloadBytes, entry.ExpiresAt, entry.LastAccessAt));
            var overQuota = QuotaOverflow(candidates);
            foreach (var key in overQuota)
            {
                var paths = PathsFor(key);
                reclaimableBytes += FileLength(paths.Metadata) + FileLength(paths.Payload);
            }

            return new FileMediaCacheMaintenancePreview(
                scanned.Length,
                scanLimitReached,
                temporary.Length,
                malformedMetadata,
                orphanedMetadata,
                orphanedPayloads,
                expiredEntries,
                noExpiryEntries,
                overQuota.Count,
                Math.Max(0, reclaimableBytes),
                Math.Max(60, (int)CleanupInterval.TotalSeconds),
                LastCleanupAt(),
                Volatile.Read(ref _lastCleanupDeletedEntries),
                _clock.UtcNow);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<UnreferencedMediaPayloadPreview> PreviewUnreferencedArtworkAsync(
        IReadOnlySet<string> referencedPayloadKeys,
        int maximumEntries = 1000,
        CancellationToken cancellationToken = default)
    {
        await FlushWritesAsync().WaitAsync(cancellationToken);
        await WaitForWriteAsync(cancellationToken);
        try
        {
            var take = Math.Clamp(maximumEntries, 1, _options.MaximumCleanupFiles);
            var entries = ReadAllMetadata()
                .Where(item =>
                    CacheKeyBuilder.IsMediaAssetPayloadKey(item.Key) &&
                    item.LastAccessAt <= _clock.UtcNow.AddMinutes(-5) &&
                    !referencedPayloadKeys.Contains(item.Key))
                .OrderBy(item => item.LastAccessAt)
                .ThenBy(item => item.Key, StringComparer.Ordinal)
                .Take(take + 1)
                .ToArray();
            return new(
                entries.Take(take).Select(item => item.Key).ToArray(),
                entries.Take(take).Sum(item => Math.Max(0, item.PayloadBytes)),
                entries.Length > take);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> CleanupUnreferencedArtworkAsync(
        IReadOnlySet<string> referencedPayloadKeys,
        CancellationToken cancellationToken = default)
    {
        var preview = await PreviewUnreferencedArtworkAsync(
            referencedPayloadKeys,
            cancellationToken: cancellationToken);
        var deleted = 0;
        foreach (var key in preview.Keys)
        {
            if (await DeleteAsync(key))
            {
                deleted++;
            }
        }

        return deleted;
    }

    internal async Task<FileCacheEntrySnapshot> SnapshotAsync(CancellationToken cancellationToken)
    {
        await FlushWritesAsync().WaitAsync(cancellationToken);
        await WaitForWriteAsync(cancellationToken);
        try
        {
            var entries = ReadAllMetadata().OrderBy(item => item.Key, StringComparer.Ordinal)
                .Take(_options.MaximumCleanupFiles + 1).ToArray();
            return new(entries.Take(_options.MaximumCleanupFiles).Select(item => new ApplicationCacheEntryInfo(
                item.Key, item.PayloadBytes, item.ExpiresAt, item.WrittenAt ?? item.LastAccessAt,
                ApplicationCacheStorageTier.Media, HasInvalidDescriptor(item))).ToArray(), entries.Length > _options.MaximumCleanupFiles);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            _logger.LogWarning("Cache metadata scan deferred ({ErrorType})", exception.GetType().Name);
            return new(Array.Empty<ApplicationCacheEntryInfo>(), true);
        }
        finally { _gate.Release(); }
    }

    private bool HasInvalidDescriptor(MediaEntryMetadata entry)
    {
        if (!CacheKeyBuilder.IsMediaAssetDescriptorKey(entry.Key)) return false;
        try { return ReadArtworkPayloadKey(File.ReadAllText(PathsFor(entry.Key).Payload)) is null; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    public async Task<ArtworkPayloadReferenceSnapshot> GetArtworkPayloadReferencesAsync(
        CancellationToken cancellationToken = default)
    {
        await FlushWritesAsync().WaitAsync(cancellationToken);
        await WaitForWriteAsync(cancellationToken);
        try
        {
            var descriptors = ReadAllMetadata()
                .Where(item => CacheKeyBuilder.IsMediaAssetDescriptorKey(item.Key) && item.ExpiresAt > _clock.UtcNow)
                .OrderBy(item => item.Key, StringComparer.Ordinal).Take(_options.MaximumCleanupFiles + 1).ToArray();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var incomplete = descriptors.Length > _options.MaximumCleanupFiles;
            foreach (var descriptor in descriptors.Take(_options.MaximumCleanupFiles))
            {
                var value = await File.ReadAllTextAsync(PathsFor(descriptor.Key).Payload, cancellationToken);
                var key = ReadArtworkPayloadKey(value);
                if (key is null) incomplete = true;
                else keys.Add(key);
            }
            return new(keys, incomplete);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            return new(new HashSet<string>(StringComparer.Ordinal), true);
        }
        finally { _gate.Release(); }
    }

    private static string? ReadArtworkPayloadKey(string value)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var property in document.RootElement.EnumerateObject())
                if (property.Name.Equals("PayloadKey", StringComparison.OrdinalIgnoreCase) &&
                    property.Value.ValueKind == JsonValueKind.String &&
                    property.Value.GetString() is { } key && CacheKeyBuilder.IsMediaAssetPayloadKey(key))
                    return key;
        }
        catch (JsonException) { }
        return null;
    }

    public void Dispose()
    {
        lock (_pendingLock) _disposed = true;
        FlushWritesAsync().GetAwaiter().GetResult();
        _gate.Dispose();
    }

    private int CleanupOrphanedFiles()
    {
        if (!CacheRoots.Any(Directory.Exists))
        {
            return 0;
        }

        var deleted = 0;
        var files = CacheFiles("*")
            .OrderBy(path => path, StringComparer.Ordinal)
            .Take(Math.Max(1, _options.MaximumCleanupFiles))
            .ToArray();

        foreach (var temporary in files.Where(path =>
                     path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)))
        {
            File.Delete(temporary);
            deleted++;
        }

        foreach (var metadataPath in files.Where(path =>
                     path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
        {
            var payloadPath = Path.ChangeExtension(metadataPath, ".payload");
            MediaEntryMetadata? metadata;
            try
            {
                metadata = JsonSerializer.Deserialize<MediaEntryMetadata>(
                    File.ReadAllText(metadataPath, Encoding.UTF8),
                    JsonOptions);
            }
            catch
            {
                metadata = null;
            }

            var expectedMetadataPath = metadata is null || !ApplicationCachePayloadPolicy.IsValidKey(metadata.Key)
                ? null
                : Path.GetFullPath(PathsFor(metadata.Key).Metadata);
            var validPair = metadata is not null &&
                            File.Exists(payloadPath) &&
                            string.Equals(
                                Path.GetFullPath(metadataPath),
                                expectedMetadataPath,
                                StringComparison.Ordinal);
            if (validPair)
            {
                continue;
            }

            if (expectedMetadataPath != null &&
                string.Equals(Path.GetFullPath(metadataPath), expectedMetadataPath, StringComparison.Ordinal))
                TrackRemoved(metadata!.Key);
            File.Delete(metadataPath);
            File.Delete(payloadPath);
            deleted++;
        }

        foreach (var payloadPath in files.Where(path =>
                     path.EndsWith(".payload", StringComparison.OrdinalIgnoreCase)))
        {
            if (!File.Exists(payloadPath) ||
                File.Exists(Path.ChangeExtension(payloadPath, ".json")))
            {
                continue;
            }

            File.Delete(payloadPath);
            deleted++;
        }

        return deleted;
    }

    private IEnumerable<MediaEntryMetadata> ReadAllMetadata()
    {
        if (!CacheRoots.Any(Directory.Exists))
        {
            return Array.Empty<MediaEntryMetadata>();
        }

        return CacheFiles("*.json")
            .Select(path =>
            {
                try
                {
                    return JsonSerializer.Deserialize<MediaEntryMetadata>(
                        File.ReadAllText(path, Encoding.UTF8),
                        JsonOptions);
                }
                catch
                {
                    return null;
                }
            })
            .Where(item => item is not null && ApplicationCachePayloadPolicy.IsValidKey(item.Key))
            .Cast<MediaEntryMetadata>()
            .ToArray();
    }

    private CachePaths PathsFor(string key)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))
            .ToLowerInvariant();
        var root = ApplicationCachePayloadPolicy.IsRestartSafe(key) ? MetadataRoot : _options.RootPath;
        var directory = Path.Combine(root, hash[..2]);
        return new CachePaths(
            directory,
            Path.Combine(directory, $"{hash}.payload"),
            Path.Combine(directory, $"{hash}.json"));
    }

    private static async Task WritePayloadAsync(string path, ReadOnlyMemory<byte> value)
    {
        var temporary = path + $".{Guid.CreateVersion7():N}.tmp";
        await File.WriteAllBytesAsync(temporary, value);
        File.Move(temporary, path, overwrite: true);
    }

    private static async Task WriteMetadataAsync(string path, MediaEntryMetadata metadata)
    {
        var temporary = path + $".{Guid.CreateVersion7():N}.tmp";
        await File.WriteAllTextAsync(
            temporary,
            JsonSerializer.Serialize(metadata, JsonOptions),
            Encoding.UTF8);
        File.Move(temporary, path, overwrite: true);
    }

    private static async Task<MediaEntryMetadata?> ReadMetadataAsync(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        return JsonSerializer.Deserialize<MediaEntryMetadata>(
            await File.ReadAllTextAsync(path, Encoding.UTF8),
            JsonOptions);
    }

    private void DeleteFiles(string key) => DeleteFiles(key, PathsFor(key));

    private void DeleteFiles(string key, CachePaths paths)
    {
        File.Delete(paths.Payload);
        TrackRemoved(key);
        File.Delete(paths.Metadata);
    }

    private static long FileLength(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch
        {
            return 0;
        }
    }

    private DateTimeOffset? LastCleanupAt()
    {
        var milliseconds = Interlocked.Read(ref _lastCleanupUnixMilliseconds);
        return milliseconds <= 0
            ? null
            : DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
    }

    private sealed record CachePaths(string Directory, string Payload, string Metadata);

    private sealed record MediaEntryMetadata(
        string Key,
        long PayloadBytes,
        DateTimeOffset? ExpiresAt,
        DateTimeOffset LastAccessAt,
        DateTimeOffset? WrittenAt = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PayloadHash = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ListenerId = null);
}

public sealed partial class HybridApplicationCache(
    MemoryApplicationCache metadata,
    FileMediaApplicationCache media,
    Microsoft.Extensions.Options.IOptions<allstarr.Models.Settings.CacheSettings>? configuredSettings = null,
    ApplicationCacheActivityMetrics? activityMetrics = null,
    IDbContextFactory<AllstarrDbContext>? contextFactory = null,
    IPlatformClock? clock = null,
    ILogger<HybridApplicationCache>? logger = null, IApplicationCacheWriteObserver? writeObserver = null,
    IHttpContextAccessor? httpContextAccessor = null) : IApplicationCache
{
    private readonly allstarr.Models.Settings.CacheSettings _settings = configuredSettings?.Value ?? new();
    private readonly ApplicationCacheActivityMetrics _activity = activityMetrics ?? new();
    private DateTimeOffset Now => clock?.UtcNow ?? DateTimeOffset.UtcNow;
    public bool IsEnabled => metadata.IsEnabled || media.IsEnabled;

    public async Task<string?> GetStringAsync(string key)
    {
        if (!IsCategoryEnabled(key)) return null;
        var value = await Target(key).GetStringAsync(key);
        if (value != null || !ApplicationCachePayloadPolicy.IsRestartSafe(key)) return value;
        return await RefillAsync(key);
    }

    public async Task<T?> GetAsync<T>(string key) where T : class
    {
        if (!ApplicationCachePayloadPolicy.IsMemoryEligible(key) && !ApplicationCachePayloadPolicy.IsRestartSafe(key))
            return IsCategoryEnabled(key) ? await media.GetAsync<T>(key) : null;
        var value = await GetStringAsync(key);
        try { return value is null ? null : JsonSerializer.Deserialize<T>(value); }
        catch (JsonException)
        {
            if (ApplicationCachePayloadPolicy.IsRestartSafe(key)) await DeleteAsync(key);
            return null;
        }
    }

    public async Task<bool> SetStringAsync(string key, string value, TimeSpan? expiry = null)
    {
        if (!IsCategoryEnabled(key))
        {
            NoteUnowned(key);
            return false;
        }
        var lifetime = EffectiveExpiry(key, expiry);
        var inMemory = ApplicationCachePayloadPolicy.IsMemoryEligible(key);
        var saved = inMemory && await metadata.SetStringAsync(key, value, lifetime);
        var listener = httpContextAccessor?.HttpContext?.GetProtocolExecutionContext()?.Actor?.EffectiveUserId;
        if (ApplicationCachePayloadPolicy.IsRestartSafe(key))
            await media.WriteAsync(key, saved ? value : null, lifetime, listener);
        else if (!inMemory) saved = await media.WriteAsync(key, value, lifetime);
        if (saved) NotifyWritten(key);
        return saved;
    }

    public Task<bool> SetAsync<T>(string key, T value, TimeSpan? expiry = null) where T : class
    {
        try { return SetStringAsync(key, JsonSerializer.Serialize(value), expiry); }
        catch (JsonException) { return Task.FromResult(false); }
    }
    private readonly ConcurrentDictionary<string, bool> _unowned = new(StringComparer.Ordinal);

    // Said once per kind of key, and only by its first word: the rest can name a listener or a search.
    private void NoteUnowned(string key)
    {
        if (logger == null || !ApplicationCachePayloadPolicy.IsValidKey(key) || ApplicationCachePolicyRegistry.TryClassify(key, out _)) return;
        var kind = key.Split(':', 2)[0];
        if (_unowned.Count < 64 && _unowned.TryAdd(kind, true)) logger.LogWarning("Nothing is cached for {Kind} keys, because no cache category owns them", kind);
    }

    private void NotifyWritten(string key)
    {
        try { writeObserver?.Written(key); }
        catch (Exception error) { logger?.LogWarning("Cache write notification deferred ({ErrorType})", error.GetType().Name); }
    }
    public async Task<bool> DeleteAsync(string key)
    {
        if (!ApplicationCachePayloadPolicy.IsValidKey(key)) return false;
        var inMemory = ApplicationCachePayloadPolicy.IsMemoryEligible(key);
        var deleted = inMemory && await metadata.DeleteAsync(key);
        if (!inMemory || ApplicationCachePayloadPolicy.IsRestartSafe(key)) deleted |= await media.WriteAsync(key, null);
        return deleted;
    }
    public async Task<bool> ExistsAsync(string key) => await GetStringAsync(key) is not null;
    public async Task<int> DeleteByPatternAsync(string pattern)
    {
        var deleted = await metadata.DeleteByPatternAsync(pattern);
        if (ApplicationCachePayloadPolicy.CanPatternTouchDisk(pattern))
            deleted += await media.DeleteByPatternAsync(pattern);
        return deleted;
    }

    public async Task<ApplicationCacheDiagnosticsSnapshot> GetDiagnosticsAsync(CancellationToken cancellationToken = default)
    {
        var memoryCategories = metadata.GetCategoryUsage();
        var (mediaUsage, mediaCategories) = await media.GetUsageWithCategoriesAsync(cancellationToken);
        return new(metadata.GetUsageSnapshot(), mediaUsage,
            ApplicationCachePolicyRegistry.All(_settings).Select(policy => ApplicationCacheCategoryDiagnostics.From(
                policy, ApplicationCachePolicyRegistry.IsEnabled(policy.Category, _settings),
                (policy.StorageTier == ApplicationCacheStorageTier.Metadata ? memoryCategories : mediaCategories)
                    .GetValueOrDefault(policy.Category))).ToArray(), _activity.Snapshot(), Now)
        {
            ArtworkLimits = new(mediaUsage.MaximumEntryBytes ?? 0, MediaAssetResolver.MaximumDecodedPixels)
        };
    }

    public async Task<int> PurgeMetadataAsync() =>
        await metadata.PurgeAllAsync() + await media.DeleteByPatternAsync("protocol:metadata:*") +
        await media.DeleteByPatternAsync("search:v3:*") + await media.DeleteByPatternAsync("search:v4:*");
    public async Task<int> PurgeMediaAsync()
    {
        var deleted = 0;
        foreach (var policy in ApplicationCachePolicyRegistry.All(_settings).Where(item => item.StorageTier == ApplicationCacheStorageTier.Media))
            deleted += await media.DeleteCategoryAsync(policy.Category);
        return deleted;
    }
    public async Task<int> PurgeAllAsync() => await metadata.PurgeAllAsync() + await media.PurgeAllAsync();
    public async Task<int> PurgeCategoryAsync(ApplicationCacheCategory category) =>
        await metadata.DeleteCategoryAsync(category) + await media.DeleteCategoryAsync(category);

    public async Task<ApplicationCacheMaintenancePreview> PreviewMaintenanceAsync(CancellationToken cancellationToken = default)
    {
        var candidates = await MaintenanceCandidatesAsync(cancellationToken);
        var mediaPreview = await media.PreviewCleanupAsync(cancellationToken);
        var references = await media.GetArtworkPayloadReferencesAsync(cancellationToken);
        var unreferenced = await media.PreviewUnreferencedArtworkAsync(references.PayloadKeys,
            cancellationToken: cancellationToken);
        return new(candidates.Preview, mediaPreview,
            references.ScanLimitReached ? 0 : unreferenced.Keys.Count,
            references.ScanLimitReached ? 0 : unreferenced.ReclaimableBytes,
            references.ScanLimitReached || unreferenced.ScanLimitReached, Now);
    }

    /// <summary>What the regular cleanup does between two full ones: no sidecar is read.</summary>
    internal async Task<int> RemoveExpiredAsync(CancellationToken cancellationToken)
    {
        var deleted = 0;
        foreach (var entry in metadata.Snapshot().Where(item => item.ExpiresAt <= Now).ToArray())
            if (await metadata.DeleteAsync(entry.Key)) deleted++;
        return deleted + await media.RemoveExpiredAsync(cancellationToken);
    }

    public async Task<int> CleanupAsync(CancellationToken cancellationToken = default)
    {
        var candidates = await MaintenanceCandidatesAsync(cancellationToken);
        var deleted = 0;
        foreach (var entry in candidates.Entries)
            if (await DeleteAsync(entry.Key)) deleted++;
        deleted += await media.CleanupAsync(cancellationToken);
        var references = await media.GetArtworkPayloadReferencesAsync(cancellationToken);
        if (!references.ScanLimitReached)
            deleted += await media.CleanupUnreferencedArtworkAsync(references.PayloadKeys, cancellationToken);
        return deleted;
    }

    private async Task<(CacheMetadataMaintenancePreview Preview, ApplicationCacheEntryInfo[] Entries)>
        MaintenanceCandidatesAsync(CancellationToken cancellationToken)
    {
        var files = await media.SnapshotAsync(cancellationToken);
        var entries = metadata.Snapshot().Concat(files.Entries).ToArray();
        var expired = entries.Where(item => item.Tier == ApplicationCacheStorageTier.Metadata && item.ExpiresAt <= Now).ToArray();
        var unknown = entries.Where(item => item.InvalidDescriptor || !ApplicationCachePayloadPolicy.IsValidKey(item.Key) ||
            !ApplicationCachePolicyRegistry.TryClassify(item.Key, out _)).ToArray();
        var disabled = entries.Except(unknown).Where(item => !IsCategoryEnabled(item.Key)).ToArray();
        HashSet<string> staleKeys;
        try
        {
            staleKeys = await StaleScopeKeysAsync(entries.Except(unknown).Select(item => item.Key), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            logger?.LogWarning("Cache account scope cleanup deferred ({ErrorType})", exception.GetType().Name);
            staleKeys = new(StringComparer.Ordinal);
        }
        var stale = entries.Where(item => staleKeys.Contains(item.Key)).ToArray();
        var superseded = entries.Except(expired).Except(unknown).Except(disabled).Except(stale)
            .Where(item => CacheKeyBuilder.IsMediaAssetDescriptorKey(item.Key) && item.ExpiresAt > Now)
            .GroupBy(item => item.Key[..item.Key.LastIndexOf(':')], StringComparer.Ordinal)
            .SelectMany(group => group.OrderByDescending(item => item.UpdatedAt)
                .ThenByDescending(item => item.Key, StringComparer.Ordinal).Skip(1)).ToArray();
        var deleted = expired.Concat(unknown).Concat(disabled).Concat(stale).Concat(superseded)
            .DistinctBy(item => item.Key).ToArray();
        return (new(entries.Length, files.ScanLimitReached, expired.Length, unknown.Length, disabled.Length,
            0, stale.Length, superseded.Length, 0, deleted.Sum(item => item.PayloadBytes), Now), deleted);
    }

    private async Task<HashSet<string>> StaleScopeKeysAsync(IEnumerable<string> keys, CancellationToken cancellationToken)
    {
        var scoped = keys.Select(key => (Key: key, Id: ScopedAccountId(key)))
            .Where(item => item.Id.HasValue).ToArray();
        var stale = new HashSet<string>(StringComparer.Ordinal);
        if (scoped.Length == 0 || contextFactory is null) return stale;
        var ids = scoped.Select(item => item.Id!.Value).Distinct().ToArray();
        await using var database = await contextFactory.CreateDbContextAsync(cancellationToken);
        var accounts = await database.ProviderAccounts.AsNoTracking().Where(item => ids.Contains(item.Id))
            .Select(item => new { item.Id, item.OwnerUserId, item.ProviderId, item.Revision, item.Enabled })
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        foreach (var item in scoped)
        {
            var parts = item.Key.Split(':');
            if (!accounts.TryGetValue(item.Id!.Value, out var account) || !account.Enabled ||
                (account.OwnerUserId is { } owner && !parts[3].Equals(owner.ToString("N"), StringComparison.Ordinal)) ||
                !parts[parts.Length == 8 ? 6 : 5].Equals(account.ProviderId, StringComparison.OrdinalIgnoreCase) ||
                (parts.Length == 8 && (!long.TryParse(parts[5], out var revision) || revision != account.Revision)))
                stale.Add(item.Key);
        }
        return stale;
    }

    private static Guid? ScopedAccountId(string key)
    {
        var parts = key.Split(':');
        var account = parts.Length switch
        {
            8 when key.StartsWith("playlist:discovery:v3:", StringComparison.Ordinal) => parts[4],
            10 when CacheKeyBuilder.IsMediaAssetDescriptorKey(key) => parts[4],
            _ => null
        };
        return Guid.TryParseExact(account, "N", out var id) ? id : null;
    }

    private IApplicationCache Target(string key) => ApplicationCachePayloadPolicy.IsMemoryEligible(key) ? metadata : media;
    private bool IsCategoryEnabled(string key) => ApplicationCachePayloadPolicy.IsValidKey(key) &&
        ApplicationCachePolicyRegistry.TryClassify(key, out _) && ApplicationCachePolicyRegistry.IsEnabled(key, _settings);
    private TimeSpan EffectiveExpiry(string key, TimeSpan? expiry) => expiry ?? ApplicationCachePolicyRegistry.Resolve(key, _settings).FreshFor;
    internal TimeSpan CleanupInterval => media.CleanupInterval;
    internal Task CountMediaEntriesAsync(CancellationToken cancellationToken) => media.CountEntriesAsync(cancellationToken);
}

public sealed class ApplicationCacheMaintenanceService(
    HybridApplicationCache cache,
    ILogger<ApplicationCacheMaintenanceService> logger, allstarr.Core.Operations.BackgroundTaskActivity? taskActivity = null) : BackgroundService
{
    // The full cleanup reads every sidecar several times. What it finds beyond expired entries only takes up space.
    internal static readonly TimeSpan FullEvery = TimeSpan.FromHours(6);

    public Task<int> RunOnceAsync(CancellationToken cancellationToken = default) => RunOnceAsync(true, cancellationToken);

    internal async Task<int> RunOnceAsync(bool full, CancellationToken cancellationToken)
    {
        taskActivity?.Register("media-cache-cleanup", "Media cache cleanup", cache.CleanupInterval, false);
        taskActivity?.Started("media-cache-cleanup");
        try
        {
            var deleted = full ? await cache.CleanupAsync(cancellationToken) : await cache.RemoveExpiredAsync(cancellationToken);
            if (taskActivity != null) await taskActivity.CompletedAsync("media-cache-cleanup", true, cancellationToken);
            return deleted;
        }
        catch
        {
            if (taskActivity != null) await taskActivity.CompletedAsync("media-cache-cleanup", false, cancellationToken);
            throw;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        taskActivity?.Register("media-cache-cleanup", "Media cache cleanup", cache.CleanupInterval, false);
        // A full cache on a busy disk takes a quarter of a minute to count. The first write after a start would do it
        // with every other write waiting, and the cache page would wait for it too.
        try { await cache.CountMediaEntriesAsync(stoppingToken); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogDebug(exception, "The media cache could not be counted at the start; the first write counts it");
        }
        using var timer = new PeriodicTimer(cache.CleanupInterval);
        var fullRuns = Math.Max(1, (int)(FullEvery / cache.CleanupInterval));
        for (var run = 0; await timer.WaitForNextTickAsync(stoppingToken); run++)
        {
            await TryRunOnceAsync(run % fullRuns == 0, stoppingToken);
        }
    }

    // A full disk or a folder that is briefly unreachable is what a cleanup is for, so one must not end the later ones.
    internal async Task TryRunOnceAsync(bool full, CancellationToken stoppingToken)
    {
        try
        {
            var deleted = await RunOnceAsync(full, stoppingToken);
            if (deleted > 0) logger.LogDebug("Removed {Count} expired, orphaned, or over-quota cache entries", deleted);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "The media cache could not be cleaned up; the next cleanup tries again");
        }
    }
}
