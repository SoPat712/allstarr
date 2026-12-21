using allstarr.Core.Caching;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
using allstarr.Core.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace allstarr.Tests;

public sealed class FileMediaApplicationCacheConcurrencyTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"allstarr-concurrent-media-{Guid.NewGuid():N}");

    private FileMediaApplicationCache Cache() => new(new FileMediaCacheOptions(_root),
        new SystemPlatformClock(), NullLogger<FileMediaApplicationCache>.Instance);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SixteenDifferentImagesHitWhileBackgroundWriterIsBusy(bool busyWriter)
    {
        using var cache = Cache();
        var keys = Enumerable.Range(0, 16).Select(index => $"artwork:payload:v1:burst-{index}").ToArray();
        var values = keys.Select((_, index) => new string((char)('a' + index), 112 * 1024)).ToArray();
        for (var index = 0; index < keys.Length; index++)
            Assert.True(await cache.SetStringAsync(keys[index], values[index]));
        await cache.FlushWritesAsync();
        if (busyWriter)
        {
            foreach (var path in Directory.GetFiles(_root, "*.json", SearchOption.AllDirectories))
            {
                var metadata = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
                metadata.Remove("payloadHash");
                await File.WriteAllTextAsync(path, metadata.ToJsonString());
            }
        }
        var gate = (SemaphoreSlim)typeof(FileMediaApplicationCache).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cache)!;
        if (busyWriter) await gate.WaitAsync();
        var fallbacks = 0;
        var elapsed = new double[keys.Length];
        try
        {
            if (busyWriter)
            {
                Assert.True(await cache.SetStringAsync("artwork:payload:v1:background", new string('x', 65536)));
                Assert.False(cache.FlushWritesAsync().IsCompleted);
            }
            await Task.WhenAll(keys.Select(async (key, index) =>
            {
                var timer = Stopwatch.StartNew();
                var value = await cache.GetStringAsync(key);
                if (value == null)
                {
                    Interlocked.Increment(ref fallbacks);
                    await Task.Delay(1200);
                    value = values[index];
                }
                elapsed[index] = timer.Elapsed.TotalMilliseconds;
                Assert.Equal(values[index], value);
            })).WaitAsync(TimeSpan.FromSeconds(10));
            output.WriteLine($"16 different 112 KiB images: busy-writer={busyWriter}; hits={16 - fallbacks}; fallbacks={fallbacks}; min={elapsed.Min():F2} ms; max={elapsed.Max():F2} ms.");
            Assert.Equal(0, fallbacks);
        }
        finally
        {
            if (busyWriter) gate.Release();
            await cache.FlushWritesAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MediaReadsKeepLegacyEntriesAndRejectMismatchedPayloads(bool legacy)
    {
        const string key = "artwork:payload:v1:consistency";
        using var cache = Cache();
        Assert.True(await cache.SetStringAsync(key, "original"));
        await cache.FlushWritesAsync();
        var sidecar = Assert.Single(Directory.GetFiles(_root, "*.json", SearchOption.AllDirectories));
        var metadata = JsonNode.Parse(await File.ReadAllTextAsync(sidecar))!.AsObject();
        if (legacy)
        {
            metadata.Remove("payloadHash");
            await File.WriteAllTextAsync(sidecar, metadata.ToJsonString());
        }
        else Assert.NotNull(metadata["payloadHash"]);
        Assert.Equal("original", await cache.GetStringAsync(key));
        await cache.FlushWritesAsync();
        if (!legacy)
        {
            await File.WriteAllTextAsync(Path.ChangeExtension(sidecar, ".payload"), "replaced");
            Assert.Null(await cache.GetStringAsync(key));
        }
    }

    [Fact]
    public async Task BurstOfWritesPastTheQueueKeepsEveryEntry()
    {
        const string read = "artwork:payload:v1:burst-read";
        var keys = Enumerable.Range(0, 200).Select(index => $"artwork:payload:v1:burst-write-{index}").ToArray();
        using (var cache = Cache())
        {
            Assert.True(await cache.SetStringAsync(read, "read"));
            await cache.FlushWritesAsync();
            // Each read from disk queues its last-use update, so these take half of the write queue.
            for (var index = 0; index < 64; index++) Assert.Equal("read", await cache.GetStringAsync(read));
            var accepted = await Task.WhenAll(keys.Select(key => cache.SetStringAsync(key, "value " + key)))
                .WaitAsync(TimeSpan.FromSeconds(60));
            output.WriteLine($"Accepted {accepted.Count(item => item)} of {keys.Length} writes after 64 reads.");
            Assert.All(accepted, Assert.True);
            await cache.FlushWritesAsync().WaitAsync(TimeSpan.FromSeconds(60));
        }
        using var reopened = Cache();
        foreach (var key in keys) Assert.Equal("value " + key, await reopened.GetStringAsync(key));
    }

    [Fact]
    public async Task FullQueueWritesTheNewestValueAndRemovalDirectly()
    {
        const string key = "artwork:payload:v1:newest";
        const string removed = "artwork:payload:v1:removed";
        using var memory = new MemoryApplicationCache(new SystemPlatformClock());
        using (var cache = Cache())
        {
            var hybrid = new HybridApplicationCache(memory, cache);
            Assert.True(await cache.SetStringAsync(key, "first"));
            Assert.True(await cache.SetStringAsync(removed, "to remove"));
            await cache.FlushWritesAsync();
            var gate = (SemaphoreSlim)typeof(FileMediaApplicationCache).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cache)!;
            await gate.WaitAsync();
            Task<bool> newest, removal;
            try
            {
                // With the writer held, an older value of the key waits in the queue and fillers take the rest of it.
                Assert.True(await cache.SetStringAsync(key, "older"));
                for (var index = 0; index < 127; index++)
                    Assert.True(await cache.SetStringAsync($"artwork:payload:v1:filler-{index}", "filler"));
                newest = cache.SetStringAsync(key, "newest");
                removal = hybrid.DeleteAsync(removed);
            }
            finally { gate.Release(); }
            Assert.True(await newest.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.True(await removal.WaitAsync(TimeSpan.FromSeconds(30)));
            await cache.FlushWritesAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal("newest", await cache.GetStringAsync(key));
            Assert.Null(await cache.GetStringAsync(removed));
        }
        using var reopened = Cache();
        Assert.Equal("newest", await reopened.GetStringAsync(key));
        Assert.Null(await reopened.GetStringAsync(removed));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
