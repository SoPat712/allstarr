using allstarr.Core.Caching;
using System.Collections.Immutable;
using System.Data.Common;
using allstarr.Core.AudioMuse;
using allstarr.Core.Capabilities;
using allstarr.Core.ClientApi;
using allstarr.Core.Enrichment;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Operations;
using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using allstarr.Core.Routing;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;

namespace allstarr.Tests;

public sealed class TasteWarmUpTests
{
    [Fact]
    public async Task SoundProfileRequestDoesNotJoinBlockedWarmUp()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var gate = new FirstReadGate();
        var factory = new Factory(new DbContextOptionsBuilder<AllstarrDbContext>(database.Options).AddInterceptors(gate).Options);
        var clock = new Clock(new ManualTimeProvider());
        var analysis = new AudioMuseDiscovery(factory, null!, null!, null!, null!, null!, null!, null!, null!, null!);
        var sound = new SoundProfileService(factory, new Mock<IEffectiveProviderPolicyResolver>().Object, clock, analysis);
        var user = Guid.NewGuid();
        var warming = sound.WarmAsync(user, default);
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(await sound.GetAsync(user, default).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(warming.IsCompleted);
        }
        finally
        {
            gate.Release.TrySetResult();
            await warming;
        }
    }

    [Fact]
    public async Task StartupWaitsForRestorationThenWarmsOnlyRecentListenersOneAtATime()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-11-09T12:00:00Z"));
        var clock = new Clock(time);
        var factory = new Factory(database.Options);
        var recent = Guid.NewGuid();
        var boundary = Guid.NewGuid();
        var cutoff = clock.UtcNow.AddSeconds(1).AddDays(-14);
        await using (var db = factory.CreateDbContext())
        {
            foreach (var (id, at, enabled, synthetic) in new[]
            {
                (recent, clock.UtcNow, true, false), (boundary, cutoff, true, false),
                (Guid.NewGuid(), cutoff.AddTicks(-1), true, false),
                (Guid.NewGuid(), clock.UtcNow, false, false), (Guid.NewGuid(), clock.UtcNow, true, true)
            })
                await SqliteTestDatabase.InsertHistoricalUserAsync(db, new()
                {
                    Id = id,
                    BackendType = "jellyfin",
                    BackendInstanceId = "main",
                    BackendPrincipalId = id.ToString(),
                    DisplayName = "Listener",
                    LastSeenAt = at,
                    CreatedAt = at,
                    UpdatedAt = at,
                    Enabled = enabled,
                    IsSynthetic = synthetic
                });
        }
        var tags = new SharedTagStore(factory, clock);
        var taste = new TasteService(factory, tags, clock);
        using var stats = new ListeningStatsService(factory, clock);
        var policies = new Mock<IEffectiveProviderPolicyResolver>();
        policies.Setup(item => item.ResolveForUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(
            new EffectiveProviderPolicySnapshot(ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty,
                ImmutableHashSet<string>.Empty, "lossless", .07));
        var sound = new SoundProfileService(factory, policies.Object, clock);
        var gateway = new Mock<IProtocolProviderGateway>().Object;
        var access = new Mock<IBackendLibraryAccessResolver>().Object;
        using var radio = new MusicMixService(gateway);
        var mixes = new PersonalMixService(factory, clock, tags, taste, radio, gateway, null!,
            new Mock<IDurableRuntimeSettings>().Object, policies.Object, access);
        using var index = new LyricsSearchIndex(database.StorageOptions);
        var lyrics = new LyricsSearchReader(index, factory, access, policies.Object, gateway,
            new Mock<IProviderRouter>().Object, null!, null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<LyricsSearchReader>.Instance,
            new LyricsSearchChanges(), new RuntimeSettingsChangeSignal(), null!);
        using var disk = new FileMediaApplicationCache(new FileMediaCacheOptions(Path.Combine(database.StorageOptions.DataDirectory, "cache")), clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FileMediaApplicationCache>.Instance);
        using var memory = new MemoryApplicationCache(clock);
        var cache = new HybridApplicationCache(memory, disk, clock: clock);
        var recentKey = CacheKeyBuilder.BuildProtocolMetadataKey("fixture", recent.ToString(), "Album", "recent");
        var inactiveKey = CacheKeyBuilder.BuildProtocolMetadataKey("fixture", "inactive", "Album", "inactive");
        Assert.True(disk.QueueWrite(recentKey, "{}", TimeSpan.FromHours(1), recent));
        Assert.True(disk.QueueWrite(inactiveKey, "{}", TimeSpan.FromHours(1), Guid.NewGuid()));
        await disk.FlushWritesAsync();
        var ownership = new Mock<ILibraryIndexService>(MockBehavior.Strict);
        var warmed = new List<Guid>();
        ownership.Setup(item => item.WarmOwnershipAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<CancellationToken>()))
            .Callback((ProtocolExecutionContext execution, CancellationToken _) =>
            {
                Assert.True(execution.IsReadOnly);
                Assert.True(execution.UseStoredBackendCredentials);
                warmed.Add(execution.Principal!.UserId);
            }).Returns(Task.CompletedTask);
        using var services = new ServiceCollection().AddScoped(_ => lyrics).AddSingleton(cache)
            .AddSingleton(new SavedLibraryReader(factory)).AddSingleton(ownership.Object)
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var storage = new DurableStorageState(database.StorageOptions);
        storage.Set(DurableStorageReadiness.Ready);
        using var lifetime = new Lifetime();
        var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new Logger();
        using var worker = new TasteWarmUp(taste, factory, storage, logger, sound, stats, mixes, services.GetRequiredService<IServiceScopeFactory>(),
            lifetime, null!, clock, time);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var restoringRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var warming = worker.WarmAfterStartupAsync(() => { restoringRead.TrySetResult(); return restored.Task; }, stop.Token);
        Assert.False(restoringRead.Task.IsCompleted);
        Assert.False(warming.IsCompleted);
        Assert.Empty(warmed);
        lifetime.Started.Cancel();
        await restoringRead.Task.WaitAsync(stop.Token);
        Assert.False(warming.IsCompleted);
        await stats.GetAsync(Execution(recent, clock), "30d", null, stop.Token).WaitAsync(stop.Token);
        Assert.False(warming.IsCompleted);
        await using (var db = factory.CreateDbContext()) Assert.Empty(await db.TasteProfiles.ToArrayAsync());
        restored.SetResult();
        Assert.Equal(TimeSpan.FromSeconds(1), await time.NextTimerAsync());
        Assert.Empty(warmed);
        await using (var db = factory.CreateDbContext()) Assert.Empty(await db.TasteProfiles.ToArrayAsync());
        time.Advance(TimeSpan.FromSeconds(1));
        foreach (var owner in new[] { recent, boundary })
        {
            // Search, ownership, playlists, sound, four recap periods, this calendar year, taste, recap rows, lyric search
            // and mixes.
            for (var read = 0; read < 13; read++)
            {
                Assert.Equal(TimeSpan.FromMilliseconds(100), await time.NextTimerAsync());
                if (read == 9)
                {
                    await using var db = factory.CreateDbContext();
                    Assert.Contains(await db.TasteProfiles.Select(item => item.OwnerUserId).ToArrayAsync(), item => item == owner);
                    if (owner == recent) Assert.Single(await db.TasteProfiles.ToArrayAsync());
                }
                time.Advance(TimeSpan.FromMilliseconds(100));
            }
            Assert.Equal(TimeSpan.FromMilliseconds(250), await time.NextTimerAsync());
            time.Advance(TimeSpan.FromMilliseconds(250));
        }
        await warming.WaitAsync(stop.Token);
        Assert.Empty(logger.Messages);
        Assert.Equal("{}", await memory.GetStringAsync(recentKey));
        Assert.Null(await memory.GetStringAsync(inactiveKey));
        Assert.Equal(new[] { recent, boundary }, warmed);
        await using (var db = factory.CreateDbContext())
            Assert.Equal(new[] { recent, boundary }.Order(), (await db.TasteProfiles.Select(item => item.OwnerUserId).ToArrayAsync()).Order());
        using var timing = RequestTiming.Begin();
        await stats.GetAsync(Execution(recent, clock), "7d", null, stop.Token);
        Assert.Equal("hit", timing.Snapshot("stats").Cache);
    }

    // Comparing the playlists with the library takes seconds, so it is done once, and again only for a changed library.
    [Fact]
    public async Task PlaylistsAreReadOnceAndAgainWhenTheLibraryChanges()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var clock = new Clock(new ManualTimeProvider(DateTimeOffset.Parse("2026-11-09T12:00:00Z")));
        var snapshots = new SnapshotReads();
        var factory = new Factory(new DbContextOptionsBuilder<AllstarrDbContext>(database.Options).AddInterceptors(snapshots).Options);
        var user = Guid.NewGuid();
        await using (var db = factory.CreateDbContext())
        {
            db.Users.Add(new() { Id = user, BackendType = "jellyfin", BackendInstanceId = "main", BackendPrincipalId = "listener", DisplayName = "Listener", Enabled = true });
            db.PlaylistLinks.Add(new()
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = user,
                SourceProviderId = "spotify",
                SourcePlaylistId = "songs",
                SourcePlaylistIdHash = new string('a', 64),
                TargetProtocol = "jellyfin",
                TargetBackendInstanceId = "main",
                Mode = PlaylistLinkMode.Virtual,
                Enabled = true,
                CreatedAt = clock.UtcNow,
                UpdatedAt = clock.UtcNow
            });
            await db.SaveChangesAsync();
        }
        var ready = false;
        var access = new Mock<IBackendLibraryAccessResolver>();
        access.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ready ? new(true, ["music"]) : BackendLibraryAccess.Unavailable);
        using var services = new ServiceCollection().AddSingleton(access.Object)
            .AddSingleton(new allstarr.Core.Playlists.DurablePlaylistProjectionReader(factory, access.Object))
            .BuildServiceProvider();
        using var worker = new TasteWarmUp(null!, factory, null!, new Logger(), null!, null!, null!,
            services.GetRequiredService<IServiceScopeFactory>(), null!, null!, clock, TimeProvider.System);

        // The media server isn't up yet.
        await worker.WarmPlaylistsAsync(Execution(user, clock), default);
        Assert.Equal(0, snapshots.Count);
        ready = true;
        await worker.WarmPlaylistsAsync(Execution(user, clock), default);
        await worker.WarmPlaylistsAsync(Execution(user, clock), default);
        Assert.Equal(1, snapshots.Count);

        await using (var db = factory.CreateDbContext())
        {
            db.LibraryTracks.Add(new()
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = user,
                Protocol = "jellyfin",
                BackendInstanceId = "main",
                BackendLibraryId = "music",
                BackendItemId = "song",
                Title = "Recording",
                Artist = "Artist",
                IndexedAt = clock.UtcNow,
                UpdatedAt = clock.UtcNow,
                SourceModifiedAt = clock.UtcNow
            });
            await db.SaveChangesAsync();
        }
        await worker.WarmPlaylistsAsync(Execution(user, clock), default);
        await worker.WarmPlaylistsAsync(Execution(user, clock), default);
        Assert.Equal(2, snapshots.Count);
    }

    private sealed class SnapshotReads : DbCommandInterceptor
    {
        private int count;
        public int Count => count;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("playlist_source_snapshots", StringComparison.Ordinal)) Interlocked.Increment(ref count);
            return ValueTask.FromResult(result);
        }
    }

    private static ProtocolExecutionContext Execution(Guid user, IPlatformClock clock) => new(ProtocolKind.Jellyfin, "main", user.ToString(),
        new(user, "jellyfin", "main", user.ToString(), "Listener", false), "warm-test", clock.UtcNow.AddMinutes(5), default);

    private sealed class Clock(TimeProvider time) : IPlatformClock { public DateTimeOffset UtcNow => time.GetUtcNow(); }
    private sealed class Factory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }
    private sealed class Lifetime : IHostApplicationLifetime, IDisposable
    {
        public CancellationTokenSource Started { get; } = new();
        public CancellationToken ApplicationStarted => Started.Token;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
        public void Dispose() => Started.Dispose();
    }
    private sealed class Logger : ILogger<TasteWarmUp>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
    private sealed class FirstReadGate : DbCommandInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int reads;
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }
}
