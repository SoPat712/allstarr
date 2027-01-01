using System.Net.Http.Headers;
using allstarr.Providers.Contracts;
using allstarr.Core.Protocols;
using Microsoft.Extensions.Caching.Memory;

namespace allstarr.Core.Playback;

public sealed record PlaybackActivityState(
    string DeviceId,
    string ItemId,
    long? PositionTicks,
    DateTime LastActivity,
    Guid? UserId = null,
    string? BackendUserId = null,
    string? UserName = null,
    string? Client = null,
    string? Device = null)
{
    public bool? IsPaused { get; init; }
    public DateTimeOffset? PositionUpdatedAt { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
}

public sealed record PlaybackTrackMetadata(
    string Title,
    string Artist,
    string? Album,
    string? CoverArtUrl,
    int? DurationSeconds = null,
    string? AlbumArtist = null,
    string? RecordingMusicBrainzId = null,
    int? TrackNumber = null);

public sealed record PlaybackArtwork(byte[] Content, string ContentType);

public interface IPlaybackActivitySource
{
    IReadOnlyList<PlaybackActivityState> GetActivePlaybackStates(TimeSpan maxAge);
}

public interface IPlaybackMetadataResolver
{
    Task<PlaybackTrackMetadata?> ResolveAsync(string itemId, CancellationToken cancellationToken);

    Task<PlaybackArtwork?> ResolveArtworkAsync(string itemId, CancellationToken cancellationToken);

    Task<PlaybackTrackMetadata?> ResolveAsync(string itemId, ProtocolExecutionContext context, CancellationToken cancellationToken) =>
        ResolveAsync(itemId, cancellationToken);

    Task<PlaybackArtwork?> ResolveArtworkAsync(string itemId, ProtocolExecutionContext context, CancellationToken cancellationToken) =>
        ResolveArtworkAsync(itemId, cancellationToken);
}

public interface IPlaybackDeliveryActivitySource
{
    bool WasDelivered(Guid? userId, string itemId, string deviceId);
    bool WasStreamOpened(string itemId) => false;
    bool WasInterrupted(ProtocolExecutionContext context, string? deviceId, string itemId, DateTimeOffset observedAt) => false;
    PlaybackStreamSource? StreamFor(Guid? userId, string? deviceId, string itemId) => null;
}

public sealed record PlaybackStreamSource(
    string ProviderId,
    string ExternalId,
    Guid? AccountId,
    string Protocol,
    string BackendInstanceId,
    bool Cached,
    DateTimeOffset OpenedAt,
    string SelectionReason)
{
    private readonly long? size;
    private readonly ProviderMediaFormat? media;
    internal PlaybackFileFacts? FileFacts { get; init; }
    /// <summary>The length of the file the listener was sent, when its source declared one.</summary>
    internal long? DeliveredSize => FileFacts?.DeliveredSize;
    internal bool Interrupted => FileFacts?.Failed == true;
    public long? Size { get => FileFacts != null ? FileFacts.Size : size; init => size = value; }
    public ProviderMediaFormat? Media { get => FileFacts != null ? FileFacts.Media : media; init => media = value; }
    public long? AccountRevision { get; init; }
    public ProviderAudioQuality EffectiveQuality { get; init; } = ProviderAudioQuality.Any;
    public ProviderAudioQuality SourceQuality { get; init; } = ProviderAudioQuality.Any;
    public Guid? ManagedFileId { get; init; }
    internal Guid? PlaybackRequestId { get; init; }
    public string SeekRung { get; init; } = "sequential";
    public string? RejectionReason { get; init; }
    internal object? ObservationToken { get; init; }

    public bool Matches(string protocol, string backendInstanceId) =>
        Protocol == protocol && BackendInstanceId == backendInstanceId;

    /// <summary>
    /// Whether an app asks for the whole file by the size it was told. Players on Apple devices do, right after the two
    /// bytes they learned it from, so the answer has to be that same file.
    /// </summary>
    internal bool IsAskedWhole(RangeHeaderValue? range) =>
        DeliveredSize is > 2 and var size && range?.Ranges.Single() is { From: 0, To: { } last } && last == size - 1;
}

public sealed class PlaybackDeliveryActivityStore(allstarr.Core.ClientEvents.IClientEventPublisher? events = null,
    IServiceScopeFactory? scopes = null) : IPlaybackDeliveryActivitySource, IDisposable
{
    private static readonly TimeSpan Retention = TimeSpan.FromHours(1);
    private readonly object sourceGate = new();
    private readonly Dictionary<object, SongStart> starting = [];
    private readonly Microsoft.Extensions.Caching.Memory.MemoryCache _delivered = new(
        new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions
        {
            SizeLimit = 4_096
        });

    public void MarkDelivered(Guid userId, string itemId, string? deviceId)
    {
        if (!string.IsNullOrWhiteSpace(itemId) && !string.IsNullOrWhiteSpace(deviceId))
        {
            Microsoft.Extensions.Caching.Memory.CacheExtensions.Set(
                _delivered,
                (userId, deviceId, StreamItemKey(itemId), "delivered"),
                true,
                new Microsoft.Extensions.Caching.Memory.MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = Retention,
                    Size = 1
                });
        }
    }

    public bool WasDelivered(Guid? userId, string itemId, string deviceId) =>
        userId is { } user &&
        _delivered.TryGetValue((user, deviceId, StreamItemKey(itemId), "delivered"), out _);

    /// <summary>When this listener's app first asked for a song that has not started since: an attempt it gave up on counts.</summary>
    public DateTimeOffset FirstAsked(ProtocolExecutionContext context, string itemId, ProviderAudioQuality quality, DateTimeOffset now)
    {
        if (context.Actor?.EffectiveUserId is not { } userId || string.IsNullOrWhiteSpace(StreamDeviceId(context))) return now;
        var key = (ContinuationKey(userId, context, itemId, quality), "asked");
        lock (sourceGate)
        {
            if (_delivered.TryGetValue(key, out DateTimeOffset asked) && now - asked < TimeSpan.FromMinutes(1)) return asked;
            _delivered.Set(key, now, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1), Size = 1 });
            return now;
        }
    }

    /// <summary>
    /// Notes that a song starts for this listener's app until the result is disposed, so a later part asked for
    /// meanwhile can wait for the source it gets.
    /// </summary>
    internal IDisposable? Starting(ProtocolExecutionContext context, string itemId, ProviderAudioQuality quality)
    {
        if (context.Actor?.EffectiveUserId is not { } userId || string.IsNullOrWhiteSpace(StreamDeviceId(context))) return null;
        var key = ContinuationKey(userId, context, itemId, quality);
        lock (sourceGate)
        {
            if (!starting.TryGetValue(key, out var start)) starting[key] = start = new();
            start.Attempts++;
            return new StartAttempt(() =>
            {
                lock (sourceGate)
                {
                    if (--start.Attempts > 0) return;
                    starting.Remove(key);
                }
                start.Ended.TrySetResult();
            });
        }
    }

    /// <summary>Completes once the start under way for this listener's app has its source or has failed; null when none is.</summary>
    internal Task? StartUnderway(ProtocolExecutionContext context, string itemId, ProviderAudioQuality quality)
    {
        if (context.Actor?.EffectiveUserId is not { } userId) return null;
        lock (sourceGate) return starting.GetValueOrDefault(ContinuationKey(userId, context, itemId, quality))?.Ended.Task;
    }

    private sealed class SongStart
    {
        public int Attempts;
        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class StartAttempt(Action ended) : IDisposable
    {
        private Action? ended = ended;
        public void Dispose() => Interlocked.Exchange(ref ended, null)?.Invoke();
    }

    /// <summary>
    /// Whether the asked bytes belong to the file a service already began to send this listener's app. A library copy found
    /// since is another file, so the song plays from it the next time it starts.
    /// </summary>
    internal bool ContinuesStream(ProtocolExecutionContext context, string itemId, string? rangeHeader) =>
        RangeHeaderValue.TryParse(rangeHeader, out var range) && StreamByteRanges.IsSingleByteRange(range) &&
        StreamFor(context.Actor?.EffectiveUserId, StreamDeviceId(context), itemId) is { } served &&
        served.Matches(context.Protocol.ToString().ToLowerInvariant(), context.BackendInstanceId) &&
        (range.Ranges.Single().From != 0 || served.IsAskedWhole(range));

    /// <summary>The song now plays from the library, so its later parts come from there too.</summary>
    internal void LibraryOpened(ProtocolExecutionContext context, string itemId)
    {
        if (context.Actor?.EffectiveUserId is { } userId && StreamDeviceId(context) is { Length: > 0 } deviceId)
            lock (sourceGate) _delivered.Remove((userId, deviceId, StreamItemKey(itemId)));
    }

    public bool WasStreamOpened(string itemId) => _delivered.TryGetValue((StreamItemKey(itemId), "opened"), out _);

    public void StreamOpened(ProtocolExecutionContext context, string itemId,
        ProviderAudioQuality quality, ProtocolProviderStream stream)
    {
        if (context.IsPreparation || context.Actor?.EffectiveUserId == null || stream.ServingExternalId == null) return;
        if (!context.IsOriginalDownload) _delivered.Set((StreamItemKey(itemId), "opened"), true, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = Retention,
            Size = 1
        });
        var deviceId = StreamDeviceId(context);
        if (context.Actor?.EffectiveUserId is not { } userId ||
            string.IsNullOrWhiteSpace(deviceId) || stream.ServingExternalId == null) return;
        stream.FileFacts.Size ??= stream.Response.StatusCode == System.Net.HttpStatusCode.PartialContent
            ? stream.Response.Content.Headers.ContentRange?.Length
            : stream.Response.Content.Headers.ContentLength;
        stream.FileFacts.Media ??= stream.Lease.Media;
        var source = new PlaybackStreamSource(stream.ServingProviderId, stream.ServingExternalId,
            stream.ServingAccountId, context.Protocol.ToString().ToLowerInvariant(),
            context.BackendInstanceId, stream.IsCached, DateTimeOffset.UtcNow,
            stream.SelectionReason)
        {
            FileFacts = stream.FileFacts,
            AccountRevision = stream.ServingAccountRevision,
            EffectiveQuality = quality,
            SourceQuality = stream.EffectiveQuality,
            ManagedFileId = stream.ServingManagedFileId,
            PlaybackRequestId = allstarr.Core.Playback.PlaybackStartTimings.Current?.Id,
            ObservationToken = stream.ObservationToken,
            SeekRung = stream.IsCached
                ? stream.Lease.LeaseId == "managed-progressive-cache"
                    ? stream.Lease.SupportsByteRanges ? "progressive-cache" : "sequential-cache"
                    : "byte-range"
                : stream.Response.StatusCode == System.Net.HttpStatusCode.PartialContent &&
                    stream.Response.Content.Headers.ContentRange is { HasLength: true } actual &&
                    StreamByteRanges.HasValidContentRange(actual, stream.Response.Content.Headers.ContentLength)
                        ? "byte-range" : "sequential"
        };
        var key = (userId, deviceId, StreamItemKey(itemId));
        var changed = false;
        lock (sourceGate)
        {
            var previous = _delivered.Get<PlaybackStreamSource>(key);
            // Apps fetch the rest of a song in requests of their own. They belong to the play that began it, which knows
            // the sources that couldn't play.
            if (stream.Response.Content.Headers.ContentRange?.From > 0 && previous?.PlaybackRequestId is { } began &&
                previous.Matches(source.Protocol, source.BackendInstanceId) &&
                (previous.ProviderId, previous.ExternalId) == (source.ProviderId, source.ExternalId))
                source = source with { PlaybackRequestId = began };
            if (!context.IsOriginalDownload)
            {
                changed = previous != null && previous.Matches(source.Protocol, source.BackendInstanceId) &&
                    (previous.ProviderId != source.ProviderId || previous.ExternalId != source.ExternalId ||
                     previous.AccountId != source.AccountId || previous.Cached != source.Cached || previous.ManagedFileId != source.ManagedFileId);
                Set(key, source);
                _delivered.Remove((userId, context.Protocol, context.BackendInstanceId, deviceId, StreamItemKey(itemId), "interrupted"));
            }
            Set(ContinuationKey(userId, context, itemId, quality), source);
            starting.GetValueOrDefault(ContinuationKey(userId, context, itemId, quality))?.Ended.TrySetResult();
            _delivered.Remove((ContinuationKey(userId, context, itemId, quality), "asked"));
        }
        if (changed && events != null && scopes != null)
        {
            using var scope = scopes.CreateScope();
            if (scope.ServiceProvider.GetServices<IPlaybackActivitySource>().SelectMany(activity => activity.GetActivePlaybackStates(TimeSpan.FromMinutes(5)))
                .Any(state => state.UserId == userId && state.DeviceId == deviceId && state.BackendUserId == context.VerifiedBackendPrincipalId &&
                    StreamItemKey(state.ItemId) == StreamItemKey(itemId)))
                events.Publish(userId, allstarr.Core.ClientEvents.ClientEvent.Playback(itemId), deviceId);
        }
    }

    public void SeekRungSelected(ProtocolExecutionContext context, string itemId,
        ProviderAudioQuality quality, ProtocolProviderStream stream, string rung)
    {
        if (context.IsOriginalDownload || context.IsPreparation || context.Actor?.EffectiveUserId is not { } userId ||
            string.IsNullOrWhiteSpace(StreamDeviceId(context))) return;
        var key = (userId, StreamDeviceId(context), StreamItemKey(itemId));
        var exactKey = (key, context.Protocol, context.BackendInstanceId, quality);
        lock (sourceGate)
        {
            var source = _delivered.Get<PlaybackStreamSource>(exactKey);
            if (source == null || !ReferenceEquals(source.ObservationToken, stream.ObservationToken) ||
                source.ProviderId != stream.ServingProviderId || source.ExternalId != stream.ServingExternalId ||
                source.AccountId != stream.ServingAccountId || source.AccountRevision != stream.ServingAccountRevision ||
                source.ManagedFileId != stream.ServingManagedFileId) return;
            // A duration hint must not replace proof of an available byte reader.
            if (rung != "time-seek" && source.SeekRung is ("byte-range" or "progressive-cache" or "time-seek")) return;
            var updated = source with { SeekRung = rung };
            Set(exactKey, updated);
            if (_delivered.Get<PlaybackStreamSource>(key) == source) Set(key, updated);
        }
    }

    public void StreamRejected(ProtocolExecutionContext context, string itemId, string? reason)
    {
        StreamInterrupted(context, itemId);
        if (context.IsOriginalDownload || context.IsPreparation || context.Actor?.EffectiveUserId is not { } userId ||
            string.IsNullOrWhiteSpace(StreamDeviceId(context))) return;
        var key = (userId, StreamDeviceId(context), StreamItemKey(itemId));
        lock (sourceGate)
        {
            if (_delivered.Get<PlaybackStreamSource>(key) is { } source &&
                source.Matches(context.Protocol.ToString().ToLowerInvariant(), context.BackendInstanceId))
                Set(key, source with { RejectionReason = allstarr.Core.Operations.ProblemReportText.Clean(reason) });
        }
    }

    public void StreamInterrupted(ProtocolExecutionContext context, string itemId, ProtocolProviderStream? stream = null)
    {
        if (context.IsOriginalDownload || context.IsPreparation || context.IsReadOnly || context.Actor?.EffectiveUserId is not { } userId ||
            string.IsNullOrWhiteSpace(StreamDeviceId(context))) return;
        lock (sourceGate)
        {
            if (stream != null && StreamFor(userId, StreamDeviceId(context), itemId) is { } source &&
                !ReferenceEquals(source.ObservationToken, stream.ObservationToken)) return;
            _delivered.Set((userId, context.Protocol, context.BackendInstanceId, StreamDeviceId(context), StreamItemKey(itemId), "interrupted"),
                DateTimeOffset.UtcNow, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = Retention, Size = 1 });
        }
    }

    public bool WasInterrupted(ProtocolExecutionContext context, string? deviceId, string itemId, DateTimeOffset observedAt) =>
        context.Actor?.EffectiveUserId is { } userId &&
        _delivered.TryGetValue((userId, context.Protocol, context.BackendInstanceId, deviceId, StreamItemKey(itemId), "interrupted"), out DateTimeOffset interruptedAt) &&
        interruptedAt <= observedAt;

    public PlaybackStreamSource? StreamFor(ProtocolExecutionContext context, string itemId,
        ProviderAudioQuality quality) => context.Actor?.EffectiveUserId is { } userId
        ? _delivered.Get<PlaybackStreamSource>(ContinuationKey(userId, context, itemId, quality))
        : null;

    private static object ContinuationKey(Guid userId, ProtocolExecutionContext context, string itemId, ProviderAudioQuality quality)
    {
        var key = (userId, StreamDeviceId(context), StreamItemKey(itemId));
        return context.IsOriginalDownload
            ? (key, context.Protocol, context.BackendInstanceId, quality, "original-download")
            : (key, context.Protocol, context.BackendInstanceId, quality);
    }

    public PlaybackStreamSource? StreamFor(Guid? userId, string? deviceId, string itemId) =>
        userId is { } user && !string.IsNullOrWhiteSpace(deviceId)
            ? _delivered.Get<PlaybackStreamSource>((user, deviceId, StreamItemKey(itemId)))
            : null;

    private static string? StreamDeviceId(ProtocolExecutionContext context) =>
        context.Client.DeviceId ?? (context.Protocol == ProtocolKind.Subsonic ? context.Client.ClientId : null) ??
        (context.IsOriginalDownload ? "original-download" : null);

    private static string StreamItemKey(string itemId)
    {
        var identity = ExternalPlaybackMetadataResolver.ParseTrackIdentity(itemId);
        if (identity == null) return itemId;
        var provider = identity.Value.Provider.ToLowerInvariant();
        if (provider == ProviderIds.AppleMusicLegacy) provider = ProviderIds.AppleDownload;
        return $"ext-{provider}-song-{identity.Value.ExternalId}";
    }

    private void Set(object key, PlaybackStreamSource source) =>
        _delivered.Set(key, source, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = Retention,
            Size = 1
        });

    public void Dispose() => _delivered.Dispose();
}
