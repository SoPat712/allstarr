using allstarr.Core.Caching;
using allstarr.Core.Operations;
using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using allstarr.Providers.Contracts;
using allstarr.Core.Identity;
using allstarr.Core.Downloads;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Models.Lyrics;
using allstarr.Models.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace allstarr.Core.ClientApi;

public sealed record LyricsSearchChange(Guid LibraryTrackId, Guid UserId = default, Guid RecordingId = default);
public sealed record LyricsSongChange(Guid UserId, string ItemId);

public sealed class LyricsSearchChanges(TimeProvider? timeProvider = null) : IApplicationCacheWriteObserver
{
    private const int MostWaiting = 100_000, MostWatched = 500_000;
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Channel<LyricsSearchChange> _changes = Channel.CreateBounded<LyricsSearchChange>(new BoundedChannelOptions(256)
    { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    // When each is due to be read again.
    private readonly ConcurrentDictionary<(Guid User, Guid Recording), long> _recordings = new();
    private readonly ConcurrentDictionary<(Guid User, string Item), long> _songs = new();
    private readonly object _watchGate = new();
    // Hashes of the cache keys: with a few hundred thousand of them the keys themselves would take hundreds of megabytes.
    private readonly Dictionary<long, (Guid User, string Item)[]> _watched = [];
    private int _watchBindings;
    private long _version;
    private int _refreshAll;

    public long Version => Interlocked.Read(ref _version);
    public ChannelReader<LyricsSearchChange> Reader => _changes.Reader;

    public void LibraryChanged(Guid id)
    {
        Interlocked.Increment(ref _version);
        _changes.Writer.TryWrite(new(id));
    }

    public void RecordingChanged(Guid user, Guid recording) => Changed(_recordings, (user, recording));
    public void SongChanged(Guid user, string item) => Changed(_songs, (user, item));
    public void RetryRecording(Guid user, Guid recording) => Retry(_recordings, (user, recording));
    public void RetrySong(Guid user, string item) => Retry(_songs, (user, item));

    public IReadOnlyList<LyricsSearchChange> TakeRecordings() =>
        Take(_recordings).Select(due => new LyricsSearchChange(default, due.User, due.Recording)).ToArray();

    public IReadOnlyList<LyricsSongChange> TakeSongs() => Take(_songs).Select(due => new LyricsSongChange(due.User, due.Item)).ToArray();

    public bool TakeRefreshAll() => Interlocked.Exchange(ref _refreshAll, 0) != 0;

    private void Changed<T>(ConcurrentDictionary<T, long> waiting, T key) where T : notnull
    {
        Interlocked.Increment(ref _version);
        if (waiting.Count < MostWaiting) waiting[key] = _clock.GetUtcNow().UtcTicks;
        else Interlocked.Exchange(ref _refreshAll, 1);
        _changes.Writer.TryWrite(new(default));
    }

    private void Retry<T>(ConcurrentDictionary<T, long> waiting, T key) where T : notnull
    {
        var due = _clock.GetUtcNow().AddMinutes(1).UtcTicks;
        if (waiting.Count < MostWaiting) waiting.AddOrUpdate(key, due, (_, previous) => Math.Min(previous, due));
        else Interlocked.Exchange(ref _refreshAll, 1);
    }

    private List<T> Take<T>(ConcurrentDictionary<T, long> waiting) where T : notnull
    {
        var taken = new List<T>();
        var now = _clock.GetUtcNow().UtcTicks;
        foreach (var entry in waiting.Where(entry => entry.Value <= now).Take(32))
            if (waiting.TryRemove(entry.Key, out _)) taken.Add(entry.Key);
        return taken;
    }

    public void WatchCacheKey(string key, Guid user, string item)
    {
        var hash = WatchHash(key);
        lock (_watchGate)
        {
            var targets = _watched.GetValueOrDefault(hash) ?? [];
            // A song past the limit is still read again by the regular sweep.
            if (_watchBindings >= MostWatched || targets.Contains((user, item))) return;
            _watched[hash] = [.. targets, (user, item)];
            _watchBindings++;
        }
    }

    public void Written(string key)
    {
        var hash = WatchHash(key);
        (Guid User, string Item)[] targets;
        lock (_watchGate) targets = _watched.GetValueOrDefault(hash) ?? [];
        foreach (var target in targets) SongChanged(target.User, target.Item);
    }

    private static long WatchHash(string key) => BinaryPrimitives.ReadInt64LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}

public sealed class LibraryLyricsIndexer(IDbContextFactory<AllstarrDbContext> factory, LyricsSearchIndex index,
    LyricsSearchChanges changes, IHttpClientFactory clients, IOptions<JellyfinSettings> settings,
    IEffectiveProviderPolicyResolver policies, IApplicationCache cache, IDurableRuntimeSettings runtime,
    ITrackIdentityService identities, IKeptLyricsReader kept, IProviderRouter router, ILibraryIndexService library, IProtocolProviderGateway gateway, IConfiguration configuration, DurableStorageState storage, ILogger<LibraryLyricsIndexer> logger,
    LyricsRefreshStore? refreshStore = null) : BackgroundService
{
    public static readonly TimeSpan Pace = TimeSpan.FromMilliseconds(250);

    // Stored lyrics change without a notice reaching the index now and then, so every song is read again after this long.
    internal static readonly TimeSpan ReadAgainAfter = TimeSpan.FromDays(7);
    // A sweep with much to read stops here and the next one goes on, starting with what is new by then.
    private static readonly TimeSpan SweepFor = TimeSpan.FromMinutes(15);
    // Each sweep looks at every song, and lyrics that are saved or changed announce themselves, so it can wait a while.
    private static readonly TimeSpan SweepEvery = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan GoOnAfter = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SourcesFor = TimeSpan.FromSeconds(30);

    private sealed record ListenerSources(DateTimeOffset At, IReadOnlyList<ProviderAccountRecord> Accounts,
        IReadOnlyList<ProviderAccountRecord> Selected, EffectiveProviderPolicySnapshot Policy, string Endpoint);

    private readonly ConcurrentDictionary<Guid, ListenerSources> _sources = new();
    private long _readAllAfter;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nextSweep = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (storage.GetSnapshot().Readiness == DurableStorageReadiness.Ready &&
                    !string.Equals(configuration["Backend:Type"], "Subsonic", StringComparison.OrdinalIgnoreCase))
                {
                    if (DateTimeOffset.UtcNow >= nextSweep)
                    {
                        var finished = await SweepAsync(stoppingToken);
                        nextSweep = DateTimeOffset.UtcNow + (finished ? SweepEvery : GoOnAfter);
                    }
                    await DrainAsync(stoppingToken);
                }
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                logger.LogWarning("Library lyrics indexing was deferred ({ErrorType})", ExceptionOrigin.Describe(exception));
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
        }
    }

    private async Task DrainRecordingsAsync(CancellationToken token)
    {
        foreach (var change in changes.TakeRecordings())
            if (!await SafelyAsync(() => RefreshRecordingAsync(change.UserId, change.RecordingId, token), token))
                changes.RetryRecording(change.UserId, change.RecordingId);
        foreach (var change in changes.TakeSongs())
            if (!await SafelyAsync(() => RefreshSongAsync(change.UserId, change.ItemId, token), token))
                changes.RetrySong(change.UserId, change.ItemId);
    }

    private async Task<bool> SafelyAsync(Func<Task> action, CancellationToken token)
    {
        try { await action(); return true; }
        catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
        {
            logger.LogWarning("Library lyrics entry was deferred ({ErrorType})", ExceptionOrigin.Describe(exception));
            return false;
        }
    }

    /// <summary>
    /// Reads the songs that are new, changed or last read more than <see cref="ReadAgainAfter"/> ago: the library's, then those
    /// known from services. What was read is remembered, so a restart goes on from there. False when it stopped with songs left.
    /// </summary>
    public async Task<bool> SweepAsync(CancellationToken token)
    {
        if (changes.TakeRefreshAll()) _readAllAfter = DateTimeOffset.UtcNow.UtcTicks;
        var readAfter = Math.Max(_readAllAfter, (DateTimeOffset.UtcNow - ReadAgainAfter).UtcTicks);
        var known = new HashSet<Guid>();
        await SweepLibraryAsync(readAfter, known, token);
        var finished = await SweepServiceSongsAsync(readAfter, known, token);
        await index.KeepStampsAsync(known, token);
        return finished;
    }

    private async Task SweepLibraryAsync(long readAfter, HashSet<Guid> known, CancellationToken token)
    {
        var stamps = await index.StampsAsync(token);
        for (var offset = 0; ; offset += 128)
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var page = await db.LibraryTracks.AsNoTracking().Where(track => track.Protocol == "jellyfin")
                .OrderBy(track => track.Id).Skip(offset).Take(128).ToArrayAsync(token);
            foreach (var track in page)
            {
                known.Add(track.Id);
                if (!stamps.TryGetValue(track.Id, out var stamp) || stamp.Revision != LibraryRevision(track) || stamp.ReadAt < readAfter)
                    await SafelyAsync(() => ProcessAsync(track.Id, token, storedOnly: true), token);
            }
            await DrainAsync(token);
            if (page.Length < 128) return;
        }
    }

    // A song has an entry for each service and page that showed it, hundreds for some; it is read once for all of them.
    // Songs never read come first, the newest of them leading, then the ones read longest ago.
    private async Task<bool> SweepServiceSongsAsync(long readAfter, HashSet<Guid> known, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var songs = await db.ExternalMetadataSnapshots.AsNoTracking()
            .Where(snapshot => snapshot.Protocol == "jellyfin" && (snapshot.ResourceKind == "track" || snapshot.ResourceKind == "playback-metadata"))
            .Join(db.ProviderTrackIdentities, snapshot => snapshot.ProviderTrackIdentityId, link => (Guid?)link.Id,
                (snapshot, link) => new { snapshot.OwnerUserId, link.CanonicalRecordingId, snapshot.RetrievedAt })
            .GroupBy(song => new { song.OwnerUserId, song.CanonicalRecordingId })
            .Select(group => new { group.Key.OwnerUserId, group.Key.CanonicalRecordingId, RetrievedAt = group.Max(song => song.RetrievedAt) })
            .ToArrayAsync(token);
        var stamps = await index.StampsAsync(token);
        var due = new List<(Guid Owner, Guid Recording, Guid Stamp, long Revision, long ReadAt)>();
        foreach (var song in songs)
        {
            if (song.CanonicalRecordingId == Guid.Empty) continue;
            var id = LyricsSearchIndex.StampId(song.OwnerUserId, song.CanonicalRecordingId);
            known.Add(id);
            var stamp = stamps.GetValueOrDefault(id);
            if (stamp.Revision != song.RetrievedAt.UtcTicks || stamp.ReadAt < readAfter)
                due.Add((song.OwnerUserId, song.CanonicalRecordingId, id, song.RetrievedAt.UtcTicks, stamp.ReadAt));
        }
        var started = Stopwatch.GetTimestamp();
        var read = 0;
        foreach (var song in due.OrderBy(song => song.ReadAt).ThenByDescending(song => song.Revision))
        {
            if (Stopwatch.GetElapsedTime(started) > SweepFor) break;
            if (await SafelyAsync(() => RefreshRecordingAsync(song.Owner, song.Recording, token, sweeping: true), token))
                await index.MarkLibraryAsync(song.Stamp, song.Revision, token);
            // New changes don't wait for a long sweep.
            if (++read % 32 == 0) await DrainAsync(token);
        }
        if (due.Count > 0) logger.LogDebug("Lyrics search read {Read} of {Due} songs from services", read, due.Count);
        return read == due.Count;
    }

    private async Task DrainAsync(CancellationToken token)
    {
        for (var pending = 0; pending < 128 && changes.Reader.TryRead(out var change); pending++)
            if (change.LibraryTrackId != Guid.Empty) await SafelyAsync(() => ProcessAsync(change.LibraryTrackId, token), token);
        await DrainRecordingsAsync(token);
    }

    public async Task ProcessAsync(Guid id, CancellationToken token, bool storedOnly = false)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var track = await db.LibraryTracks.AsNoTracking().SingleOrDefaultAsync(track => track.Id == id && track.Protocol == "jellyfin", token);
        if (track == null) return;
        var current = await index.LibraryIsCurrentAsync(id, LibraryRevision(track), token);
        if (current && !storedOnly) return;
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(user => user.Id == track.OwnerUserId && user.Enabled, token);
        if (user == null || string.IsNullOrWhiteSpace(settings.Value.Url) || string.IsNullOrWhiteSpace(settings.Value.ApiKey)) return;
        var context = Context(user, token);
        var song = new Song
        {
            Id = track.BackendItemId,
            IsLocal = true,
            Title = track.Title,
            Artist = track.AlbumArtist ?? "",
            Artists = string.IsNullOrWhiteSpace(track.AlbumArtist) ? [] : [track.AlbumArtist],
            Album = track.Album ?? "",
            CanonicalRecordingId = track.CanonicalRecordingId,
            Duration = track.DurationMilliseconds is { } duration ? (int)(duration / 1000) : null,
            ProviderIds = JsonSerializer.Deserialize<Dictionary<string, string>>(track.ProviderIdsJson) ?? new()
        };
        song.SpotifyId = song.ProviderIds.GetValueOrDefault("spotify");
        await Task.Delay(Pace, token);
        if (current)
        {
            await ReadStoredAsync(context, song, track.CanonicalRecordingId, token, sweeping: true);
            await index.MarkLibraryAsync(id, LibraryRevision(track), token);
            return;
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(settings.Value.Url.TrimEnd('/') + "/"),
            $"Audio/{Uri.EscapeDataString(track.BackendItemId)}/Lyrics?UserId={Uri.EscapeDataString(user.BackendPrincipalId)}"));
        request.Headers.TryAddWithoutValidation("Authorization", AuthHeaderHelper.CreateAuthHeader(settings.Value.ApiKey));
        using var client = clients.CreateClient(JellyfinLibraryCatalogScanner.HttpClientName);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        HttpResponseMessage response;
        try { response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return; }
        using var lyricsResponse = response;
        if (response.StatusCode != System.Net.HttpStatusCode.NotFound && !response.IsSuccessStatusCode) return;
        RichLyrics? rich = null;
        if (response.IsSuccessStatusCode)
        {
            if (response.Content.Headers.ContentLength > 2 * 1024 * 1024) return;
            await response.Content.LoadIntoBufferAsync(2 * 1024 * 1024, timeout.Token);
            using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
            rich = RichLyricsMapper.Map(BackendLyrics.ParseJellyfin(body.RootElement));
        }
        await index.RemoveLibrarySourceAsync(context.BackendInstanceId, song.Id, token);
        if (rich != null) await index.StoreAsync(context, song, track.CanonicalRecordingId, rich, sharedLibrary: true);
        await ReadStoredAsync(context, song, track.CanonicalRecordingId, token, sweeping: storedOnly);
        await index.MarkLibraryAsync(id, LibraryRevision(track), token);
    }

    private async Task RefreshRecordingAsync(Guid owner, Guid recording, CancellationToken token, bool sweeping = false)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(user => user.Id == owner && user.Enabled && user.BackendType == "jellyfin", token);
        if (user == null) return;
        var context = Context(user, token);
        var songs = await identities.GetStoredSongsAsync(context.RequireActor(), recording.ToString("D"), token);
        if (songs.Count == 0 && await gateway.GetStoredSongAsync(context, "allstarr", recording.ToString("D")) is { } retained) songs = [retained];
        foreach (var song in songs.Take(50))
        {
            await Task.Delay(Pace, token);
            await ReadStoredAsync(context, song, recording, token, sweeping);
        }
        var native = (await index.SnapshotAsync(context)).Where(document => document.RecordingId == recording && document.Song.IsLocal)
            .DistinctBy(document => document.ItemId).Take(50).ToArray();
        foreach (var document in native) await ReadStoredAsync(context, document.Song, recording, token, sweeping);
    }

    private async Task RefreshSongAsync(Guid owner, string itemId, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(user => user.Id == owner && user.Enabled && user.BackendType == "jellyfin", token);
        if (user == null) return;
        var context = Context(user, token);
        var document = (await index.SnapshotAsync(context)).Where(document => document.ItemId == itemId)
            .OrderByDescending(document => document.Owner == owner).ThenByDescending(document => document.UpdatedAt).FirstOrDefault();
        Song? song = document?.Song;
        Guid? recording = document?.RecordingId;
        await Task.Delay(Pace, token);
        if (song == null && !itemId.StartsWith("ext-", StringComparison.Ordinal))
        {
            var native = await library.FindByBackendItemAsync(context, itemId, token);
            if (native != null)
            {
                recording = native.CanonicalRecordingId;
                song = new Song
                {
                    Id = native.BackendItemId,
                    IsLocal = true,
                    Title = native.Title,
                    Artist = native.AlbumArtist ?? "",
                    Artists = string.IsNullOrWhiteSpace(native.AlbumArtist) ? [] : [native.AlbumArtist],
                    Album = native.Album ?? "",
                    CanonicalRecordingId = recording,
                    SpotifyId = native.ProviderTrackIds.GetValueOrDefault("spotify"),
                    Duration = native.DurationMilliseconds is { } duration ? (int)(duration / 1000) : null,
                    ProviderIds = native.ProviderTrackIds.ToDictionary(pair => pair.Key, pair => pair.Value)
                };
            }
        }
        song ??= (await identities.GetStoredSongsAsync(context.RequireActor(), itemId, token))
            .FirstOrDefault(candidate => LyricsSearchIndex.ItemKey(candidate) == itemId);
        // Nothing to index yet, and nothing to retry: once its details are stored with a recording, the regular sweep reads it.
        if (song == null)
        {
            logger.LogDebug("Lyrics search skipped a song with no stored details");
            return;
        }
        await ReadStoredAsync(context, song, recording ?? song.CanonicalRecordingId, token);
    }

    // Who a listener's lyrics come from: their accounts, their settings and the account each service would use. A sweep keeps the
    // answer for a while; an account replaced in between is caught when the lyrics are stored.
    private async Task<ListenerSources> SourcesAsync(ProtocolExecutionContext context, bool sweeping, CancellationToken token)
    {
        var owner = context.Principal!.UserId;
        if (sweeping && _sources.TryGetValue(owner, out var recent) && DateTimeOffset.UtcNow - recent.At < SourcesFor) return recent;
        await using var db = await factory.CreateDbContextAsync(token);
        var accounts = await db.ProviderAccounts.AsNoTracking().Where(account => account.Enabled &&
            (account.OwnerUserId == null || account.OwnerUserId == owner) &&
            (account.SecretReferenceId == null || db.SecretReferences.Any(secret => secret.Id == account.SecretReferenceId && secret.RevokedAt == null))).ToArrayAsync(token);
        var policy = await policies.ResolveForUserAsync(owner, token);
        var endpoint = (await runtime.GetAsync("LyricsPlus:BaseUrl", token)).NormalizedValue;
        var selected = new List<ProviderAccountRecord>();
        foreach (var provider in accounts.Select(account => account.ProviderId).Distinct(StringComparer.Ordinal))
        {
            var plan = await router.PlanAsync<IProviderLyricsCapability>(LyricsSearchIndex.SourceRequest(context, provider));
            if (plan.Candidates.FirstOrDefault()?.Context.Account is { } account)
                selected.AddRange(accounts.Where(candidate => candidate.Id == account.AccountId));
        }
        return _sources[owner] = new(DateTimeOffset.UtcNow, accounts, selected, policy, endpoint);
    }

    private async Task ReadStoredAsync(ProtocolExecutionContext context, Song song, Guid? recording, CancellationToken token, bool sweeping = false)
    {
        var owner = context.Principal!.UserId;
        var (_, accounts, selectedAccounts, policy, endpoint) = await SourcesAsync(context, sweeping, token);
        // The kept choice asks for the listener's settings each time it is read or written; they are at hand here.
        context = new(context.Protocol, context.BackendInstanceId, context.VerifiedBackendPrincipalId, context.Principal, context.CorrelationId,
            context.Deadline, context.CancellationToken)
        { Policy = policy };
        await using var db = await factory.CreateDbContextAsync(token);
        var accountIds = accounts.Select(account => account.Id).ToArray();
        var links = await db.ProviderTrackIdentities.AsNoTracking().Where(link => link.CanonicalRecordingId == recording &&
            (link.ProviderAccountId == null || accountIds.Contains(link.ProviderAccountId.Value))).ToArrayAsync(token);
        var stored = new List<RichLyrics>();
        var itemId = LyricsSearchIndex.ItemKey(song);
        var observedCache = new ObservedLyricsCache(cache, key =>
        {
            if (itemId != null) changes.WatchCacheKey(key, owner, itemId);
        });
        var recordingDuration = await db.CanonicalRecordings.AsNoTracking().Where(item => item.Id == recording)
            .Select(item => item.DurationMilliseconds).SingleOrDefaultAsync(token);
        var automatic = recording.HasValue && refreshStore != null ? await refreshStore.RetainedAsync(context, recording.Value) : null;
        var storedInfo = new List<LyricsInfo>();
        await StoredItemLyrics.ReadAsync(observedCache, song, recording, null, null, policy, endpoint, context, selectedAccounts, links, token,
            stored.Add, recordingDuration, automatic, storedInfo.Add);
        var originalTimingRequired = false;
        if (song.IsLocal && policy.IsAutomatic("backend") && await index.ReadBackendAsync(context, song) is { } backend)
        {
            if (LyricsRefreshStore.FromIndexedLines(backend, song) is { } baseline) storedInfo.Add(baseline);
            else originalTimingRequired = true;
        }
        if (policy.IsEnabled("kept"))
        {
            var keptIdentities = song.IsLocal ? song.ProviderIds.Select(pair => new KeptLyricsIdentity(pair.Key, pair.Value)).ToArray() :
                song.ExternalProvider is { } provider && song.ExternalId is { } external ? new[] { new KeptLyricsIdentity(provider, external) } : [];
            if (keptIdentities.Length > 0 || song.CanonicalRecordingId.HasValue)
            {
                var keptInfo = await kept.ReadAsync(context, song, keptIdentities);
                if (RichLyricsMapper.Map(keptInfo) is { } retained)
                {
                    stored.Add(retained);
                    storedInfo.Add(keptInfo!);
                }
            }
        }
        foreach (var rich in stored)
        {
            var account = selectedAccounts.FirstOrDefault(account => account.ProviderId == LyricsVersions.ProviderId(rich.Source.Id));
            await index.StoreAsync(context, song, recording, rich,
                expectedProvenance: LyricsSearchIndex.AccountProvenance(account?.Id, account?.Revision));
        }
        if (recording.HasValue && refreshStore != null && !originalTimingRequired)
        {
            var observedSong = MusicLyrics.ForLookup(song);
            observedSong.CanonicalRecordingId = recording;
            var info = ProtocolLyricsResolver.Assess(storedInfo.Where(info => info.Source != null && policy.IsAutomatic(LyricsVersions.ProviderId(info.Source)))
                .Select(info => new ProtocolLyricsCandidate(info.Source!, info)), song, recordingDuration).MaxBy(item => item.Assessment)?.Lyrics;
            if (info != null)
            {
                var account = selectedAccounts.FirstOrDefault(account => account.ProviderId == LyricsVersions.ProviderId(info.Source!));
                info.CacheProvenance = LyricsSearchIndex.AccountProvenance(account?.Id, account?.Revision);
            }
            await refreshStore.ObserveAsync(context, observedSong, info, recordingDuration);
        }
        automatic = recording.HasValue && refreshStore != null ? await refreshStore.RetainedAsync(context, recording.Value) : null;
        if (RichLyricsMapper.Map(automatic) is { } selectedAutomatic)
            await index.StoreAsync(context, song, recording, selectedAutomatic, expectedProvenance: automatic?.CacheProvenance);
        await index.ReconcileStoredAsync(context, song, stored.Select(rich => rich.Source.Id).ToHashSet(StringComparer.Ordinal), observedCache.UnavailableSources);
    }

    private static long LibraryRevision(LibraryTrackRecord track) => BinaryPrimitives.ReadInt64LittleEndian(
        SHA256.HashData(Encoding.UTF8.GetBytes(LibraryIndexService.TrackFingerprint(track))));

    private static ProtocolExecutionContext Context(UserRecord user, CancellationToken token) => new(ProtocolKind.Jellyfin,
        user.BackendInstanceId, user.BackendPrincipalId, new AllstarrPrincipal(user.Id, user.BackendType, user.BackendInstanceId,
            user.BackendPrincipalId, user.DisplayName, user.IsAdmin), "library-lyrics", DateTimeOffset.UtcNow.AddMinutes(5), token);
}
