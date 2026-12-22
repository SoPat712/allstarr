using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.Caching;
using allstarr.Core.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace allstarr.Tests;

/// <summary>
/// Settings → Storage reads the disk cache's totals. On a real install with thousands of entries that read used to scan
/// every sidecar twice and check every payload on disk while holding the write gate, so it took half a minute cold.
/// </summary>
public sealed class FileMediaCacheUsageTests(ITestOutputHelper output) : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"allstarr-media-usage-{Guid.CreateVersion7():N}");
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 7, 23, 14, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task UsageOfTenThousandEntriesIsReadWithoutTheWriteGate()
    {
        const int live = 9_000, expired = 1_000;
        long liveArtworkBytes = 0, liveLyricsBytes = 0;
        for (var i = 0; i < live + expired; i++)
        {
            var artwork = i % 3 != 0;
            var key = artwork ? $"artwork:payload:v1:fixture-{i}" : $"lyrics:v3:lrclib:fixture-{i}";
            var bytes = 100 + (i % 50);
            var isExpired = i >= live;
            Seed(key, bytes, isExpired ? _clock.UtcNow.AddMinutes(-1) : _clock.UtcNow.AddDays(1));
            if (isExpired) continue;
            if (artwork) liveArtworkBytes += bytes;
            else liveLyricsBytes += bytes;
        }
        // A sidecar whose payload is gone and a payload whose sidecar is gone are not entries.
        var orphan = Seed("artwork:payload:v1:orphan-metadata", 999, _clock.UtcNow.AddDays(1));
        File.Delete(orphan.Payload);
        var stray = Seed("artwork:payload:v1:orphan-payload", 999, _clock.UtcNow.AddDays(1));
        File.Delete(stray.Metadata);

        using var cache = NewCache();
        var gate = Gate(cache);
        await gate.WaitAsync();
        try
        {
            var watch = Stopwatch.StartNew();
            var usage = await cache.GetUsageAsync().WaitAsync(TimeSpan.FromSeconds(30));
            var categories = await cache.GetCategoryUsageAsync().WaitAsync(TimeSpan.FromSeconds(30));
            output.WriteLine($"First read of {live + expired} entries: {watch.ElapsedMilliseconds} ms");

            Assert.Equal(live, usage.EntryCount);
            Assert.Equal(liveArtworkBytes + liveLyricsBytes, usage.PayloadBytes);
            Assert.Equal(liveArtworkBytes, categories[ApplicationCacheCategory.Artwork].PayloadBytes);
            Assert.Equal(liveLyricsBytes, categories[ApplicationCacheCategory.Lyrics].PayloadBytes);
            Assert.Equal(live, categories.Values.Sum(item => item.EntryCount));

            watch.Restart();
            Assert.Equal(usage, await cache.GetUsageAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            output.WriteLine($"Second read: {watch.ElapsedMilliseconds} ms");

            // Expiry is judged when the totals are read, not when they were counted.
            _clock.UtcNow = _clock.UtcNow.AddDays(2);
            Assert.Equal(0, (await cache.GetUsageAsync().WaitAsync(TimeSpan.FromSeconds(5))).EntryCount);
        }
        finally { gate.Release(); }
    }

    [Fact]
    public async Task KeptTotalsMatchAFreshCountAfterEveryChange()
    {
        using var cache = NewCache();
        Assert.Equal(0, (await cache.GetUsageAsync()).EntryCount);

        Assert.True(await cache.SetStringAsync("artwork:payload:v1:a", "aaaa", TimeSpan.FromHours(1)));
        Assert.True(await cache.SetStringAsync("artwork:payload:v1:b", "bbbbbb", TimeSpan.FromHours(2)));
        Assert.True(await cache.SetStringAsync("lyrics:v3:lrclib:c", "\"cc\"", TimeSpan.FromHours(3)));
        await AssertMatchesFreshCountAsync(cache, 3, 14);

        Assert.True(await cache.SetStringAsync("artwork:payload:v1:a", "a", TimeSpan.FromHours(1)));
        await AssertMatchesFreshCountAsync(cache, 3, 11);

        Assert.True(await cache.DeleteAsync("artwork:payload:v1:b"));
        await AssertMatchesFreshCountAsync(cache, 2, 5);

        _clock.UtcNow = _clock.UtcNow.AddMinutes(90);
        await AssertMatchesFreshCountAsync(cache, 1, 4);
        Assert.True(await cache.CleanupAsync() >= 1);
        await AssertMatchesFreshCountAsync(cache, 1, 4);

        Assert.True(await cache.SetStringAsync("artwork:payload:v1:d", "dd", TimeSpan.FromHours(1)));
        Assert.Equal(1, await cache.DeleteCategoryAsync(ApplicationCacheCategory.Lyrics));
        await AssertMatchesFreshCountAsync(cache, 1, 2);

        Assert.Equal(1, await cache.DeleteByPatternAsync("artwork:payload:v1:*"));
        await AssertMatchesFreshCountAsync(cache, 0, 0);

        Assert.True(await cache.SetStringAsync("artwork:payload:v1:e", "eee", TimeSpan.FromHours(1)));
        await cache.FlushWritesAsync();
        Assert.Equal(1, await cache.PurgeAllAsync());
        await AssertMatchesFreshCountAsync(cache, 0, 0);

        Assert.True(await cache.SetStringAsync("artwork:payload:v1:f", "ffff", TimeSpan.FromHours(1)));
        await AssertMatchesFreshCountAsync(cache, 1, 4);
    }

    [Fact]
    public async Task TheRegularCleanupRemovesExpiredEntriesWithoutCountingTheFolderAgain()
    {
        var options = new FileMediaCacheOptions(_root, MaximumBytes: 1000, MaximumEntryBytes: 64);
        using (var before = new FileMediaApplicationCache(options, _clock, NullLogger<FileMediaApplicationCache>.Instance))
        {
            Assert.True(await before.SetStringAsync("artwork:payload:v1:short", "short", TimeSpan.FromMinutes(5)));
            Assert.True(await before.SetStringAsync("artwork:payload:v1:long", "long", TimeSpan.FromHours(5)));
        }

        using var cache = new FileMediaApplicationCache(options, _clock, NullLogger<FileMediaApplicationCache>.Instance);
        await cache.CountEntriesAsync(default);
        Assert.Equal(0, await cache.RemoveExpiredAsync(default));
        _clock.UtcNow = _clock.UtcNow.AddMinutes(10);
        Assert.Equal(1, await cache.RemoveExpiredAsync(default));
        Assert.Equal("long", await cache.GetStringAsync("artwork:payload:v1:long"));
        Assert.Single(Directory.GetFiles(_root, "*.payload", SearchOption.AllDirectories));
        var usage = await cache.GetUsageAsync();
        Assert.Equal((1L, 4L), (usage.EntryCount, usage.PayloadBytes));
        Assert.Equal(1, cache.IndexRebuilds);
    }

    [Fact]
    public async Task OneIndexMatchesAFreshCountAfterWritesDeletesExpiryTrimAndPurge()
    {
        // A quota small enough that writes trim, so the index serves the totals and the trim alike.
        var options = new FileMediaCacheOptions(_root, MaximumBytes: 100, MaximumEntryBytes: 64);
        using var cache = new FileMediaApplicationCache(options, _clock, NullLogger<FileMediaApplicationCache>.Instance);

        await WriteAsync("artwork:payload:v1:a", new string('a', 30), TimeSpan.FromHours(1));
        await WriteAsync("artwork:payload:v1:b", new string('b', 30), TimeSpan.FromHours(2));
        await WriteAsync("lyrics:v3:lrclib:c", $"\"{new string('c', 18)}\"", TimeSpan.FromHours(3));
        await AssertIndexMatchesDiskAsync(3, 80);

        // A read moves the first entry's last use past the second's, so the trim drops the second.
        _clock.UtcNow = _clock.UtcNow.AddSeconds(1);
        Assert.NotNull(await cache.GetStringAsync("artwork:payload:v1:a"));
        await AssertIndexMatchesDiskAsync(3, 80);
        await WriteAsync("artwork:payload:v1:d", new string('d', 30), TimeSpan.FromHours(1));
        Assert.Null(await cache.GetStringAsync("artwork:payload:v1:b"));
        await AssertIndexMatchesDiskAsync(3, 80);

        await WriteAsync("artwork:payload:v1:a", new string('a', 10), TimeSpan.FromHours(1));
        await AssertIndexMatchesDiskAsync(3, 60);
        Assert.True(await cache.DeleteAsync("lyrics:v3:lrclib:c"));
        await AssertIndexMatchesDiskAsync(2, 40);

        // An expired entry stays in the index until cleanup removes it: the trim counts it, the totals do not.
        await WriteAsync("artwork:payload:v1:e", new string('e', 40), TimeSpan.FromMinutes(30));
        _clock.UtcNow = _clock.UtcNow.AddMinutes(45);
        await AssertIndexMatchesDiskAsync(2, 40);
        await WriteAsync("artwork:payload:v1:f", new string('f', 40), TimeSpan.FromHours(1));
        Assert.Null(await cache.GetStringAsync("artwork:payload:v1:d"));
        await AssertIndexMatchesDiskAsync(2, 50);
        Assert.Equal(1, cache.IndexRebuilds);

        Assert.Equal(1, await cache.CleanupAsync());
        await AssertIndexMatchesDiskAsync(2, 50);
        await WriteAsync("lyrics:v3:lrclib:g", "\"g\"", TimeSpan.FromHours(1));
        Assert.Equal(1, await cache.DeleteCategoryAsync(ApplicationCacheCategory.Lyrics));
        Assert.Equal(1, await cache.DeleteByPatternAsync("artwork:payload:v1:f*"));
        await AssertIndexMatchesDiskAsync(1, 10);

        Assert.Equal(1, await cache.PurgeAllAsync());
        await AssertIndexMatchesDiskAsync(0, 0);
        await WriteAsync("artwork:payload:v1:h", "hhhh", TimeSpan.FromHours(1));
        await AssertIndexMatchesDiskAsync(1, 4);

        // Counted from disk only at the first write, by cleanup, and after the purge.
        Assert.Equal(3, cache.IndexRebuilds);

        async Task WriteAsync(string key, string value, TimeSpan expiry)
        {
            _clock.UtcNow = _clock.UtcNow.AddSeconds(1);
            Assert.True(await cache.SetStringAsync(key, value, expiry));
            await cache.FlushWritesAsync();
        }

        async Task AssertIndexMatchesDiskAsync(long liveEntries, long liveBytes)
        {
            var kept = await cache.IndexedEntriesAsync();
            var keptUsage = await cache.GetUsageAsync();
            var keptCategories = await cache.GetCategoryUsageAsync();
            using var fresh = new FileMediaApplicationCache(options, _clock, NullLogger<FileMediaApplicationCache>.Instance);
            Assert.Equal(await fresh.IndexedEntriesAsync(), kept);
            var counted = await fresh.GetUsageAsync();
            Assert.Equal((liveEntries, liveBytes), (keptUsage.EntryCount, keptUsage.PayloadBytes));
            Assert.Equal((liveEntries, liveBytes), (counted.EntryCount, counted.PayloadBytes));
            Assert.Equal(
                (await fresh.GetCategoryUsageAsync()).OrderBy(item => item.Key),
                keptCategories.OrderBy(item => item.Key));
        }
    }

    private async Task AssertMatchesFreshCountAsync(FileMediaApplicationCache cache, long entries, long bytes)
    {
        var kept = await cache.GetUsageAsync();
        var keptCategories = await cache.GetCategoryUsageAsync();
        using var fresh = NewCache();
        var counted = await fresh.GetUsageAsync();
        Assert.Equal((entries, bytes), (kept.EntryCount, kept.PayloadBytes));
        Assert.Equal((entries, bytes), (counted.EntryCount, counted.PayloadBytes));
        Assert.Equal(
            (await fresh.GetCategoryUsageAsync()).OrderBy(item => item.Key),
            keptCategories.OrderBy(item => item.Key));
    }

    private FileMediaApplicationCache NewCache() => new(
        new FileMediaCacheOptions(_root, MaximumBytes: 64L * 1024 * 1024, MaximumEntryBytes: 1024 * 1024),
        _clock,
        NullLogger<FileMediaApplicationCache>.Instance);

    private static SemaphoreSlim Gate(FileMediaApplicationCache cache) =>
        (SemaphoreSlim)typeof(FileMediaApplicationCache)
            .GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cache)!;

    private (string Payload, string Metadata) Seed(string key, int bytes, DateTimeOffset expiresAt)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        var directory = Path.Combine(_root, hash[..2]);
        Directory.CreateDirectory(directory);
        var payload = Path.Combine(directory, $"{hash}.payload");
        var metadata = Path.Combine(directory, $"{hash}.json");
        File.WriteAllText(payload, new string('x', bytes));
        File.WriteAllText(metadata, JsonSerializer.Serialize(new
        {
            key,
            payloadBytes = bytes,
            expiresAt,
            lastAccessAt = _clock.UtcNow,
            writtenAt = _clock.UtcNow
        }, JsonOptions));
        return (payload, metadata);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class TestClock(DateTimeOffset now) : IPlatformClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }
}
