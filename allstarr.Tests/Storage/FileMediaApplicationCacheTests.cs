using allstarr.Core.Caching;
using allstarr.Core.Operations;
using allstarr.Core.Capabilities;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json.Nodes;
using System.Reflection;

namespace allstarr.Tests;

public sealed class FileMediaApplicationCacheTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"allstarr-media-cache-{Guid.CreateVersion7():N}");
    private TestClock _clock = null!;
    private FileMediaApplicationCache _cache = null!;

    public Task InitializeAsync()
    {
        _clock = new TestClock(new DateTimeOffset(2026, 7, 23, 14, 0, 0, TimeSpan.Zero));
        _cache = new FileMediaApplicationCache(
            new FileMediaCacheOptions(_root, MaximumBytes: 64, MaximumEntryBytes: 48),
            _clock,
            NullLogger<FileMediaApplicationCache>.Instance);
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData("artwork:payload:v1:../track")]
    [InlineData("artwork:payload:v1:release/radar")]
    [InlineData("artwork:payload:v1:album")]
    public async Task MediaKey_RoundTripsThroughHashedPaths(string key)
    {
        Assert.True(await _cache.SetStringAsync(key, "\"image-bytes\"", TimeSpan.FromHours(1)));
        Assert.Equal("\"image-bytes\"", await _cache.GetStringAsync(key));

        await _cache.FlushWritesAsync();

        var files = Directory.GetFiles(_root, "*", SearchOption.AllDirectories);
        Assert.Equal(2, files.Length);
        Assert.All(files, path => Assert.DoesNotContain("..", Path.GetFileName(path), StringComparison.Ordinal));
        Assert.All(files, path => Assert.DoesNotContain("release", path, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("lyrics:v3:lyricsplus:fixture")]
    [InlineData("lyrics:v3:musixmatch:fixture")]
    [InlineData("lyrics:v4:musixmatch:fixture")]
    [InlineData("lrclib:automatic:v2:lyrics:v2:fixture")]
    [InlineData("lyrics:miss:v1:fixture")]
    public void NewLyricsNamespacesKeepTheMediaTier(string key)
    {
        Assert.True(ApplicationCachePolicyRegistry.TryClassify(key, out var category));
        Assert.Equal(ApplicationCacheCategory.Lyrics, category);
        Assert.Equal(ApplicationCacheStorageTier.Media, ApplicationCachePolicyRegistry.Resolve(key).StorageTier);
    }

    [Fact]
    public async Task AnEntryWrittenWithAByteOrderMarkIsStillRead()
    {
        const string key = "artwork:payload:v1:marked";
        Assert.True(await _cache.SetAsync(key, new Marked("Beyoncé"), TimeSpan.FromHours(1)));
        await _cache.FlushWritesAsync();
        var payload = Assert.Single(Directory.GetFiles(_root, "*.payload", SearchOption.AllDirectories));
        var written = await File.ReadAllBytesAsync(payload);
        await File.WriteAllBytesAsync(payload, [.. System.Text.Encoding.UTF8.GetPreamble(), .. written]);

        Assert.Equal("Beyoncé", (await _cache.GetAsync<Marked>(key))?.Name);
        Assert.StartsWith("{", await _cache.GetStringAsync(key), StringComparison.Ordinal);

        await File.WriteAllTextAsync(payload, "{\"Name\":\"changed\"}");
        Assert.Null(await _cache.GetAsync<Marked>(key));
    }

    private sealed record Marked(string Name);

    [Fact]
    public async Task CachedWordTimingSurvivesAFileCacheRestart()
    {
        var options = new FileMediaCacheOptions(Path.Combine(_root, "timing"), MaximumBytes: 16_384, MaximumEntryBytes: 8192);
        // Both caches are disposed before the folder is removed: a read queues a background access-time write, and a
        // write still landing while the folder is deleted made the cleanup fail now and then.
        using var first = new FileMediaApplicationCache(options, _clock, NullLogger<FileMediaApplicationCache>.Instance);
        var data = new ProviderLyricsResult(ProviderLyricsAvailabilityState.Available, "fixture",
            ProviderLyricsFormat.LineTimed, "[00:01.235]Words", timedLines:
            [new("Words", TimeSpan.FromSeconds(1), segments: [new("Words", TimeSpan.FromTicks(12_345_678), null, true, false)])]);
        const string key = "lyrics:v3:musixmatch:fixture";
        Assert.True(await first.SetAsync(key, data, TimeSpan.FromHours(1)));
        await first.FlushWritesAsync();
        using var restarted = new FileMediaApplicationCache(options, _clock, NullLogger<FileMediaApplicationCache>.Instance);
        var retained = await restarted.GetAsync<ProviderLyricsResult>(key);
        Assert.NotNull(retained);
        var segment = Assert.Single(Assert.Single(retained.TimedLines!).Segments!);
        Assert.Equal(TimeSpan.FromTicks(12_345_678), segment.Start);
        Assert.True(segment.IsBackground);
        Assert.False(segment.Synthetic);
        Assert.Null(segment.Duration);
        Assert.Equal(data.Content, retained.Content);
    }

    [Fact]
    public async Task QueuedWritesRetainTheirOriginalExpiryWhileDiskIsBusy()
    {
        const string key = "artwork:payload:v1:queued";
        var gate = (SemaphoreSlim)typeof(FileMediaApplicationCache).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_cache)!;
        await gate.WaitAsync();
        try
        {
            Assert.True(await _cache.SetStringAsync(key, "image", TimeSpan.FromMinutes(1)).WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.Equal("image", await _cache.GetStringAsync(key).WaitAsync(TimeSpan.FromSeconds(1)));
            _clock.UtcNow = _clock.UtcNow.AddMinutes(2);
            Assert.Null(await _cache.GetStringAsync(key).WaitAsync(TimeSpan.FromSeconds(1)));
        }
        finally { gate.Release(); }
        await _cache.FlushWritesAsync();
        using var restarted = new FileMediaApplicationCache(new FileMediaCacheOptions(_root), _clock, NullLogger<FileMediaApplicationCache>.Instance);
        Assert.Null(await restarted.GetStringAsync(key));
    }

    [Fact]
    public async Task QueuedHitsPreserveLeastRecentlyUsedOrder()
    {
        var gate = (SemaphoreSlim)typeof(FileMediaApplicationCache).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_cache)!;
        await gate.WaitAsync();
        try
        {
            await _cache.SetStringAsync("artwork:payload:v1:first", new string('a', 20));
            _clock.UtcNow = _clock.UtcNow.AddSeconds(1);
            await _cache.SetStringAsync("artwork:payload:v1:second", new string('b', 20));
            _clock.UtcNow = _clock.UtcNow.AddSeconds(1);
            Assert.Equal(new string('a', 20), await _cache.GetStringAsync("artwork:payload:v1:first"));
            _clock.UtcNow = _clock.UtcNow.AddSeconds(1);
            await _cache.SetStringAsync("artwork:payload:v1:third", new string('c', 40));
        }
        finally { gate.Release(); }
        await _cache.FlushWritesAsync();
        Assert.Equal(2, (await _cache.GetUsageAsync()).EntryCount);
        Assert.Equal(new string('a', 20), await _cache.GetStringAsync("artwork:payload:v1:first"));
        await _cache.FlushWritesAsync();
        Assert.Null(await _cache.GetStringAsync("artwork:payload:v1:second"));
        Assert.Equal(new string('c', 40), await _cache.GetStringAsync("artwork:payload:v1:third"));
    }

    [Fact]
    public async Task MetadataKey_IsRejected()
    {
        Assert.False(await _cache.SetStringAsync("spotify:playlist:items", "metadata"));
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public async Task ExpiredEntry_IsRemovedOnRead()
    {
        await _cache.SetStringAsync("artwork:payload:v1:expired", "value", TimeSpan.FromMinutes(1));
        await _cache.FlushWritesAsync();
        _clock.UtcNow = _clock.UtcNow.AddMinutes(2);

        Assert.Null(await _cache.GetStringAsync("artwork:payload:v1:expired"));
        await _cache.FlushWritesAsync();
        Assert.Empty(Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Quota_RemovesOldestEntry()
    {
        await _cache.SetStringAsync("artwork:payload:v1:first", new string('a', 40));
        _clock.UtcNow = _clock.UtcNow.AddSeconds(1);
        await _cache.SetStringAsync("artwork:payload:v1:second", new string('b', 40));
        await _cache.FlushWritesAsync();

        Assert.Null(await _cache.GetStringAsync("artwork:payload:v1:first"));
        Assert.Equal(new string('b', 40), await _cache.GetStringAsync("artwork:payload:v1:second"));
    }

    [Fact]
    public async Task WritesKeepTheQuotaWithoutReadingEveryMetadataFileEachTime()
    {
        using var cache = new FileMediaApplicationCache(
            new FileMediaCacheOptions(Path.Combine(_root, "many"), MaximumBytes: 16 * 1024 * 1024, MaximumEntryBytes: 64 * 1024,
                MaximumCleanupFiles: 100), _clock, NullLogger<FileMediaApplicationCache>.Instance);
        for (var index = 0; index < 120; index++)
        {
            _clock.UtcNow = _clock.UtcNow.AddSeconds(1);
            await cache.SetStringAsync($"artwork:payload:v1:song-{index:D3}", "value");
            await cache.FlushWritesAsync();
        }

        // The folder is read once, by the first write; the other writes trim from the kept index.
        Assert.Equal(1, cache.IndexRebuilds);
        // The quota still holds exactly, dropping the least recently used songs first.
        Assert.Equal(100, (await cache.GetUsageAsync()).EntryCount);
        Assert.Null(await cache.GetStringAsync("artwork:payload:v1:song-019"));
        Assert.Equal("value", await cache.GetStringAsync("artwork:payload:v1:song-020"));

        // A pattern delete takes its entries out of the index one by one, so later writes still trim without
        // reading the folder, from what is left.
        Assert.Equal(10, await cache.DeleteByPatternAsync("artwork:payload:v1:song-02*"));
        for (var index = 120; index < 135; index++)
        {
            _clock.UtcNow = _clock.UtcNow.AddSeconds(1);
            await cache.SetStringAsync($"artwork:payload:v1:song-{index:D3}", "value");
            await cache.FlushWritesAsync();
        }
        Assert.Equal(1, cache.IndexRebuilds);
        Assert.Equal(100, (await cache.GetUsageAsync()).EntryCount);
        Assert.Null(await cache.GetStringAsync("artwork:payload:v1:song-034"));
        Assert.Equal("value", await cache.GetStringAsync("artwork:payload:v1:song-035"));
    }

    // One search leaves a record of every song, album and artist it found.
    [Fact]
    public async Task SearchRecordsDoNotPushOutCoversLyricsOrArtistPages()
    {
        var settings = new allstarr.Models.Settings.CacheSettings();
        settings.CategoryMaximumEntries[nameof(ApplicationCacheCategory.ProviderResponse)] = 1_100;
        using var cache = new FileMediaApplicationCache(
            new FileMediaCacheOptions(Path.Combine(_root, "kinds"), MaximumBytes: 16 * 1024 * 1024, MaximumEntryBytes: 64 * 1024,
                MaximumCleanupFiles: 100), _clock, NullLogger<FileMediaApplicationCache>.Instance,
            Microsoft.Extensions.Options.Options.Create(settings));
        string[] kept = ["artwork:payload:v1:cover", "lyrics:v3:service:song", "protocol:metadata:v2:library-additions:artist-albums:listener:page"];
        foreach (var key in kept) Assert.True(await cache.SetStringAsync(key, "\"value\""));
        for (var index = 0; index < 1_102; index++)
        {
            _clock.UtcNow = _clock.UtcNow.AddSeconds(1);
            Assert.True(await cache.SetStringAsync($"protocol:metadata:v1:deezer:scope:track:{index:D4}", "\"record\""));
        }
        await cache.FlushWritesAsync();

        foreach (var key in kept) Assert.Equal("\"value\"", await cache.GetStringAsync(key));
        // The oldest records went at once with some to spare, so a full cache isn't sorted on every write.
        var records = (await cache.IndexedEntriesAsync()).Count(entry => entry.Category == ApplicationCacheCategory.ProviderResponse);
        Assert.InRange(records, 1_078, 1_080);
        Assert.NotNull(await cache.GetStringAsync("protocol:metadata:v1:deezer:scope:track:1101"));
    }

    [Fact]
    public async Task OneLargeWriteDropsAsManyOfTheOldestEntriesAsItsSizeNeeds()
    {
        using var cache = new FileMediaApplicationCache(
            new FileMediaCacheOptions(Path.Combine(_root, "large"), MaximumBytes: 4000, MaximumEntryBytes: 4000),
            _clock, NullLogger<FileMediaApplicationCache>.Instance);
        for (var index = 0; index < 40; index++)
        {
            _clock.UtcNow = _clock.UtcNow.AddSeconds(1);
            await cache.SetStringAsync($"artwork:payload:v1:small-{index:D2}", new string('s', 100));
            await cache.FlushWritesAsync();
        }
        Assert.Equal(40, (await cache.GetUsageAsync()).EntryCount);

        _clock.UtcNow = _clock.UtcNow.AddSeconds(1);
        await cache.SetStringAsync("artwork:payload:v1:large", new string('l', 3000));
        await cache.FlushWritesAsync();

        // Thirty of the oldest go, more than the few a full cache usually drops per write, and no newer one.
        var usage = await cache.GetUsageAsync();
        Assert.Equal(11, usage.EntryCount);
        Assert.True(usage.PayloadBytes <= 4000, $"{usage.PayloadBytes} bytes kept");
        Assert.Null(await cache.GetStringAsync("artwork:payload:v1:small-29"));
        Assert.Equal(new string('s', 100), await cache.GetStringAsync("artwork:payload:v1:small-30"));
        Assert.Equal(new string('l', 3000), await cache.GetStringAsync("artwork:payload:v1:large"));
    }

    [Fact]
    public async Task PatternDelete_RemovesOnlyMatchingMediaKeys()
    {
        await _cache.SetStringAsync("artwork:payload:v1:track-one", "one");
        await _cache.SetStringAsync("artwork:payload:v1:playlist-two", "two");

        Assert.Equal(1, await _cache.DeleteByPatternAsync("artwork:payload:v1:playlist-*"));
        Assert.Equal("one", await _cache.GetStringAsync("artwork:payload:v1:track-one"));
        Assert.Null(await _cache.GetStringAsync("artwork:payload:v1:playlist-two"));
    }

    [Theory]
    [InlineData("{not-json")]
    [InlineData("{}")]
    [InlineData("{\"key\":null}")]
    public async Task Cleanup_RemovesMalformedOrphanedAndTemporaryFiles(string invalidMetadata)
    {
        await _cache.SetStringAsync("artwork:payload:v1:malformed", "value");
        await _cache.FlushWritesAsync();
        var entryFiles = Directory.GetFiles(_root, "*", SearchOption.AllDirectories);
        var metadataPath = Assert.Single(
            entryFiles,
            path => path.EndsWith(".json", StringComparison.Ordinal));
        await File.WriteAllTextAsync(metadataPath, invalidMetadata);

        var shard = Path.Combine(_root, "ff");
        Directory.CreateDirectory(shard);
        await File.WriteAllTextAsync(Path.Combine(shard, "orphan.payload"), "orphan");
        await File.WriteAllTextAsync(
            Path.Combine(shard, "interrupted.payload.1.tmp"),
            "temporary");

        Assert.Equal(3, await _cache.CleanupAsync());
        Assert.Empty(Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Cleanup_RemovesEntriesWithoutTtl()
    {
        const string key = "artwork:payload:v1:no-ttl";
        await _cache.SetStringAsync(key, "value");
        await _cache.FlushWritesAsync();
        var metadataPath = Assert.Single(Directory.GetFiles(_root, "*.json", SearchOption.AllDirectories));
        var metadata = JsonNode.Parse(await File.ReadAllTextAsync(metadataPath))!.AsObject();
        metadata["expiresAt"] = null;
        await File.WriteAllTextAsync(metadataPath, metadata.ToJsonString());

        Assert.Equal(1, (await _cache.PreviewCleanupAsync()).NoExpiryEntries);
        Assert.Equal(1, await _cache.CleanupAsync());
        Assert.Null(await _cache.GetStringAsync(key));
    }

    public Task DisposeAsync()
    {
        _cache.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }

        return Task.CompletedTask;
    }

    private sealed class TestClock(DateTimeOffset now) : IPlatformClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }
}
