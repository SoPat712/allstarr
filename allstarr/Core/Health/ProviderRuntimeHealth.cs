using System.Collections.Immutable;
using allstarr.Core.Playback;
using allstarr.Core.Providers;
using allstarr.Core.Providers.Lyrics;
using allstarr.Core.Capabilities;
using allstarr.Services.AppleMusic;
using allstarr.Core.Operations;
using allstarr.Core.Routing;

namespace allstarr.Core.Health;

public sealed class ProviderHealthOptions
{
    public const string SectionName = "ProviderHealth";
    public int FailureThreshold { get; set; } = 3;
    public int CircuitOpenSeconds { get; set; } = 60;
    public int SampleTtlSeconds { get; set; } = 300;

    public void Validate()
    {
        if (FailureThreshold is < 1 or > 100 || CircuitOpenSeconds is < 5 or > 86400 ||
            SampleTtlSeconds is < 5 or > 86400)
            throw new InvalidOperationException("Provider health policy is outside the supported bounds.");
    }
}

public interface IProviderOutcomeObserver
{
    void Observe(ProviderExecutionContext context, ProviderCapabilityKind capability,
        ProviderError? error, TimeSpan elapsed);

    void ObservePlayback(ProviderExecutionContext context, ProviderExternalResourceId track,
        ProviderAudioQuality quality, ProviderError? error, TimeSpan elapsed, ProviderMediaFormat? media = null)
    { }

    PlaybackStartObservation? GetPlaybackStart(ProviderExecutionContext context, ProviderAudioQuality quality) => null;

    void ObservePlaybackStart(ProviderExecutionContext context, ProviderAudioQuality quality, TimeSpan elapsed,
        ProviderMediaFormat? media)
    { }

    /// <summary>Whether this source and account have lately delivered the songs real plays asked them for.</summary>
    PlaybackTrust GetPlaybackTrust(ProviderExecutionContext context) => PlaybackTrust.Unproven;

    /// <summary>Whether the source is weak and none of the plays remembered of it worked, so nothing is worth waiting for.</summary>
    bool NeverDelivers(ProviderExecutionContext context) => false;

    /// <summary>
    /// Whether more than one play of the source is remembered and all of them failed, however long ago within that memory.
    /// A single failure can be a hiccup of a source that is well worth waiting for.
    /// </summary>
    bool OnlyFails(ProviderExecutionContext context) => false;

    /// <summary>The providers that lately delivered real plays with any account, to decide whom to ask first.</summary>
    IReadOnlySet<string> ProvenPlaybackProviders() => ImmutableHashSet<string>.Empty;

    /// <summary>
    /// The source had its full time and another one played the song. That pauses nothing, but it counts against it.
    /// </summary>
    void ObserveSlowPlayback(ProviderExecutionContext context, ProviderExternalResourceId track, ProviderAudioQuality quality,
        TimeSpan elapsed)
    { }

    bool IsPlaybackCoolingDown(ProviderExecutionContext context, ProviderExternalResourceId track,
        ProviderAudioQuality quality) => false;

    ProviderError? GetPlaybackCooldownFailure(ProviderExecutionContext context, ProviderExternalResourceId track,
        ProviderAudioQuality quality) => null;

    /// <summary>How long this song stays paused at this source, when a failure paused it.</summary>
    TimeSpan? GetPlaybackCooldownRemaining(ProviderExecutionContext context, ProviderExternalResourceId track,
        ProviderAudioQuality quality) => null;

    /// <summary>How long the source and account stay paused for this capability, when they are.</summary>
    TimeSpan? GetPauseRemaining(string providerId, Guid? accountId, ProviderCapabilityKind capability) => null;
}

/// <summary>What recent plays say about a source: not enough, that it usually delivers, or that it usually doesn't.</summary>
public enum PlaybackTrust { Unproven, Proven, Weak }

public sealed record PlaybackStartObservation(TimeSpan MedianStart, ProviderMediaFormat? Media)
{
    /// <summary>The start three in four of the remembered starts beat: how long to wait before racing the source.</summary>
    public TimeSpan? UpperStart { get; init; }
}

public sealed record ProviderHealthObservation(
    long? AccountRevision,
    ProviderHealthState Health,
    DateTimeOffset ObservedAt,
    long? LatencyMilliseconds,
    string? ReasonCode,
    int ConsecutiveFailures,
    DateTimeOffset? RetryAfter)
{
    public DateTimeOffset? PausedAt { get; init; }
    public bool ReauthenticationRequired { get; init; }
    public DateTimeOffset? SignInCheckedAt { get; init; }
    internal DateTimeOffset? FailureWindowStartedAt { get; init; }
    internal LyricsConfigurationId? LyricsConfiguration { get; init; }
    internal ProviderHealthState? HealthBeforeProbe { get; init; }
    internal ProviderHealthState? TryHealth { get; init; }
    internal bool IsRecordedCheck { get; init; }
    // Marked as not working by requests somebody made, not by a check.
    internal bool FailedInUse { get; init; }
    // Failures of catalog reads somebody waited for. Matching and other background work asks for far more songs than
    // listeners do, so its failures pause the source for that work only.
    internal int ListenerFailures { get; init; }
    internal bool PausedForBackgroundOnly { get; init; }
    // How many times in a row a download source paused again right after its pause ended.
    internal int OpenCount { get; init; }
}

/// <summary>Volatile observations only. Reading status never contacts a provider or writes storage.</summary>
public sealed class ProviderRuntimeHealth : IProviderOutcomeObserver, ILyricsOutcomeObserver
{
    public event Action<string, Guid?>? LyricsRecovered;
    private const int MaximumObservations = 4096;
    internal const int MaximumDownloadPauseSeconds = 15 * 60;
    // Start times outlive health samples by far: which source a song starts from should hold from one evening's
    // listening to the next, not move with whichever source happened to play in the last few minutes.
    internal static readonly TimeSpan PlaybackStartMemory = TimeSpan.FromHours(48);
    internal const int PlaybackStartSamples = 15;
    // Whether a source delivers changes within a day, so an old play counts for less: half after half a day.
    internal static readonly TimeSpan PlaybackDeliveryMemory = TimeSpan.FromHours(48);
    private static readonly TimeSpan PlaybackDeliveryHalfLife = TimeSpan.FromHours(12);
    private const int PlaybackDeliverySamples = 40;
    // An app fetching one song in pieces, or asking again for one that failed, is still one play of that song.
    private static readonly TimeSpan SamePlay = TimeSpan.FromMinutes(10);
    private const double ProvenShare = 0.6;
    private readonly object _sync = new();
    private readonly Dictionary<ProviderRuntimeStatusKey, ProviderHealthObservation> _observations = [];
    private readonly Dictionary<ProviderRuntimeStatusKey, List<ProviderCheckResult>> _recent = [];
    private readonly Dictionary<ProviderRuntimeStatusKey, List<ProviderHealthObservation>> _alertSamples = [];
    private readonly Dictionary<PlaybackItemKey, PlaybackFailureRecord> _playbackFailures = [];
    private readonly Dictionary<PlaybackSourceKey, List<PlaybackStartSample>> _playbackStarts = [];
    private readonly Dictionary<PlaybackDeliveryKey, List<PlaybackDelivery>> _playbackDeliveries = [];
    private readonly Dictionary<string, SidecarStatus> _sidecars = new(StringComparer.OrdinalIgnoreCase);
    private readonly ProviderHealthOptions _options;
    private readonly IPlatformClock _clock;
    private readonly DateTimeOffset _createdAt;
    private readonly ILogger? _logger;

    private AppleDownloadEndpointSnapshot? _appleDownloadSnapshot;
    private DateTimeOffset? _appleDownloadObservedAt;
    public AppleDownloadEndpointSnapshot? AppleDownloadSnapshot
    {
        get { lock (_sync) return _appleDownloadSnapshot; }
        set
        {
            lock (_sync)
            {
                _appleDownloadSnapshot = value;
                _appleDownloadObservedAt = _clock.UtcNow;
            }
        }
    }

    public DateTimeOffset? AppleDownloadObservedAt { get { lock (_sync) return _appleDownloadObservedAt; } }

    public ProviderRuntimeHealth(ProviderHealthOptions? options = null, IPlatformClock? clock = null,
        SidecarHealthOptions? sidecars = null, ILogger<ProviderRuntimeHealth>? logger = null)
    {
        _logger = logger;
        _options = options ?? new ProviderHealthOptions();
        _options.Validate();
        _clock = clock ?? new SystemPlatformClock();
        _createdAt = _clock.UtcNow;
        foreach (var target in sidecars?.Targets ?? [])
        {
            var absent = string.IsNullOrWhiteSpace(target.BaseUrl);
            Set(new SidecarStatus(target.Id, target.ProviderId,
                absent ? SidecarRuntimeState.NotInstalled : SidecarRuntimeState.Unknown,
                target.Required, absent ? "sidecar_not_installed" : null, null));
        }
    }

    public void Observe(ProviderExecutionContext context, ProviderCapabilityKind capability,
        ProviderError? error, TimeSpan elapsed)
    {
        if (error?.Code == LocalCapacityException.Code || error?.IsTrackScoped == true) return;
        if (error?.Kind is ProviderErrorKind.Canceled or ProviderErrorKind.NotFound or
            ProviderErrorKind.NotSupported or ProviderErrorKind.IncompatibleMedia or ProviderErrorKind.Forbidden)
            return;
        RecordCore(Key(context.ProviderId, context.Account?.AccountId, capability.ToString()),
            context.Account?.Revision, error == null, (long)Math.Max(0, elapsed.TotalMilliseconds),
            error?.Code, error?.Kind is ProviderErrorKind.Unauthorized or
                ProviderErrorKind.AccountNeedsReauthentication or ProviderErrorKind.AccountNeedsConfiguration,
            error?.RetryAfter, passive: true, loginExpired: error?.Kind is ProviderErrorKind.Unauthorized or ProviderErrorKind.AccountNeedsReauthentication);
    }

    void ILyricsOutcomeObserver.ObserveLyrics(ProviderExecutionContext context, ProviderError? error,
        TimeSpan elapsed, LyricsConfigurationId configuration)
    {
        if (error?.Code == LocalCapacityException.Code || error?.Kind is ProviderErrorKind.Canceled or
            ProviderErrorKind.NotFound or ProviderErrorKind.NotSupported or ProviderErrorKind.IncompatibleMedia or ProviderErrorKind.Forbidden) return;
        RecordCore(Key(context.ProviderId, context.Account?.AccountId, ProviderCapabilityKind.Lyrics.ToString()),
            context.Account?.Revision, error == null, (long)Math.Max(0, elapsed.TotalMilliseconds), error?.Code,
            error?.Kind is ProviderErrorKind.Unauthorized or ProviderErrorKind.AccountNeedsReauthentication or ProviderErrorKind.AccountNeedsConfiguration,
            error?.RetryAfter, passive: true, configuration, loginExpired: error?.Kind is ProviderErrorKind.Unauthorized or ProviderErrorKind.AccountNeedsReauthentication);
    }

    internal ProviderHealthObservation? GetLyrics(ProviderRuntimeStatusKey key, long? revision, LyricsConfigurationId configuration)
    {
        var current = Get(key, revision);
        return current?.LyricsConfiguration == configuration ? current : null;
    }

    public void ObservePlayback(ProviderExecutionContext context, ProviderExternalResourceId track,
        ProviderAudioQuality quality, ProviderError? error, TimeSpan elapsed, ProviderMediaFormat? media = null)
    {
        if (error?.Code == LocalCapacityException.Code) return;
        if (context.IsReadOnly || error?.Kind == ProviderErrorKind.Forbidden && !error.IsTrackScoped || error?.Kind is ProviderErrorKind.Canceled or
            ProviderErrorKind.Unauthorized or ProviderErrorKind.AccountNeedsConfiguration or ProviderErrorKind.AccountNeedsReauthentication)
            return;
        lock (_sync)
        {
            var key = PlaybackKey(context, track, quality);
            if (error == null)
            {
                _playbackFailures.Remove(key);
                ObserveStart(context, quality, elapsed, media, !RememberDelivery(context, track, true));
                RecordCore(Key(context.ProviderId, context.Account?.AccountId, ProviderCapabilityKind.Streaming.ToString()),
                    context.Account?.Revision, true, (long)Math.Max(0, elapsed.TotalMilliseconds), null, false, null, passive: true);
                return;
            }
            // A song the source doesn't have, or not for this listener, says nothing about how well it delivers the others.
            if (error.Kind is not (ProviderErrorKind.NotFound or ProviderErrorKind.Forbidden)) ObserveSlowPlayback(context, track, quality, elapsed);
            var cooldown = TimeSpan.FromSeconds(Math.Clamp(error.RetryAfter?.TotalSeconds ?? 30, 5, 300));
            if (_playbackFailures.Count >= MaximumObservations && !_playbackFailures.ContainsKey(key))
                _playbackFailures.Remove(_playbackFailures.MinBy(item => item.Value.Until).Key);
            _playbackFailures[key] = new(_clock.UtcNow.Add(cooldown), error);
            if (error.Kind == ProviderErrorKind.IncompatibleMedia)
                RecordCore(Key(context.ProviderId, context.Account?.AccountId, ProviderCapabilityKind.Streaming.ToString()),
                    context.Account?.Revision, false, (long)elapsed.TotalMilliseconds, error.Code, false, null, passive: true);
        }
    }

    public void ObservePlaybackStart(ProviderExecutionContext context, ProviderAudioQuality quality, TimeSpan elapsed,
        ProviderMediaFormat? media) => ObserveStart(context, quality, elapsed, media, repeat: false);

    private void ObserveStart(ProviderExecutionContext context, ProviderAudioQuality quality, TimeSpan elapsed,
        ProviderMediaFormat? media, bool repeat)
    {
        var at = _clock.UtcNow;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        lock (_sync)
        {
            var samples = PlaybackStarts(new(context.ProviderId, context.Account?.AccountId, context.Account?.Revision, quality));
            samples.RemoveAll(item => item.At + PlaybackStartMemory <= at);
            if (samples.Count >= PlaybackStartSamples) samples.RemoveAt(0);
            samples.Add(new(at, elapsed, media));
        }
        // The request's start record carries the sample, so a restart can learn it back from storage.
        PlaybackStartTimings.Current?.SourceStarted(new(context.ProviderId, context.Account?.AccountId,
            context.Account?.Revision, quality, at, elapsed.TotalMilliseconds, media)
        { Repeat = repeat });
    }

    public void ObserveSlowPlayback(ProviderExecutionContext context, ProviderExternalResourceId track, ProviderAudioQuality quality,
        TimeSpan elapsed)
    {
        var at = _clock.UtcNow;
        lock (_sync) if (!RememberDelivery(context, track, false)) return;
        PlaybackStartTimings.Current?.SourceStarted(new(context.ProviderId, context.Account?.AccountId, context.Account?.Revision,
            quality, at, Math.Max(0, elapsed.TotalMilliseconds), null)
        { Failed = true });
    }

    /// <summary>
    /// Only real plays count. A source's own checks ask for a song that is known to work, and a source can pass them all
    /// day while most plays from it fail.
    /// </summary>
    public PlaybackTrust GetPlaybackTrust(ProviderExecutionContext context)
    {
        lock (_sync) return TrustOf(new(context.ProviderId, context.Account?.AccountId));
    }

    public bool NeverDelivers(ProviderExecutionContext context)
    {
        var key = new PlaybackDeliveryKey(context.ProviderId, context.Account?.AccountId);
        lock (_sync)
            return TrustOf(key) == PlaybackTrust.Weak &&
                !_playbackDeliveries[key].Any(sample => sample.Delivered && _clock.UtcNow - sample.At < PlaybackDeliveryMemory);
    }

    public bool OnlyFails(ProviderExecutionContext context)
    {
        lock (_sync)
        {
            if (!_playbackDeliveries.TryGetValue(new(context.ProviderId, context.Account?.AccountId), out var samples)) return false;
            var remembered = samples.Where(sample => _clock.UtcNow - sample.At < PlaybackDeliveryMemory).ToArray();
            return remembered.Length > 1 && !remembered.Any(sample => sample.Delivered);
        }
    }

    public IReadOnlySet<string> ProvenPlaybackProviders()
    {
        lock (_sync)
            return _playbackDeliveries.Keys.Where(key => TrustOf(key) == PlaybackTrust.Proven).Select(key => key.Provider)
                .ToHashSet(StringComparer.Ordinal);
    }

    // Called with the lock held.
    private PlaybackTrust TrustOf(PlaybackDeliveryKey key)
    {
        if (!_playbackDeliveries.TryGetValue(key, out var samples)) return PlaybackTrust.Unproven;
        var now = _clock.UtcNow;
        double delivered = 0, missed = 0;
        foreach (var sample in samples)
        {
            var age = now - sample.At;
            if (age >= PlaybackDeliveryMemory) continue;
            var weight = Math.Pow(0.5, Math.Max(0, age / PlaybackDeliveryHalfLife));
            if (sample.Delivered) delivered += weight;
            else missed += weight;
        }
        // One play alone proves nothing either way.
        if (delivered > 1 && delivered >= ProvenShare * (delivered + missed)) return PlaybackTrust.Proven;
        return missed > 1 && missed > delivered ? PlaybackTrust.Weak : PlaybackTrust.Unproven;
    }

    // Whether the play counted: a song counts once for each result while it is likely still the same play.
    private bool RememberDelivery(ProviderExecutionContext context, ProviderExternalResourceId track, bool delivered)
    {
        var key = new PlaybackDeliveryKey(context.ProviderId, context.Account?.AccountId);
        var at = _clock.UtcNow;
        if (_playbackDeliveries.TryGetValue(key, out var samples) && samples.Any(item => item.Delivered == delivered &&
            item.Track == track.Value && at - item.At < SamePlay)) return false;
        RememberDelivery(key, new(at, delivered, track.Value));
        return true;
    }

    private void RememberDelivery(PlaybackDeliveryKey key, PlaybackDelivery delivery)
    {
        if (!_playbackDeliveries.TryGetValue(key, out var samples))
        {
            if (_playbackDeliveries.Count >= MaximumObservations)
                _playbackDeliveries.Remove(_playbackDeliveries.MinBy(item => item.Value[^1].At).Key);
            _playbackDeliveries[key] = samples = [];
        }
        samples.Insert(samples.FindLastIndex(item => item.At <= delivery.At) + 1, delivery);
        if (samples.Count > PlaybackDeliverySamples) samples.RemoveAt(0);
    }

    /// <summary>Learns which sources delivered real plays before this process began, each play keeping its own age.</summary>
    internal void RestorePlaybackDeliveries(IEnumerable<PlaybackSourceStart> plays)
    {
        lock (_sync)
        {
            var now = _clock.UtcNow;
            foreach (var play in plays)
                if (!play.Repeat && play.At < _createdAt && play.At + PlaybackDeliveryMemory > now && !string.IsNullOrWhiteSpace(play.Provider))
                    RememberDelivery(new(play.Provider, play.Account), new(play.At, !play.Failed));
        }
    }

    /// <summary>Learns starts recorded before this process began, each keeping its own age.</summary>
    internal int RestorePlaybackStarts(IEnumerable<PlaybackSourceStart> starts)
    {
        var restored = 0;
        lock (_sync)
        {
            var now = _clock.UtcNow;
            foreach (var start in starts)
            {
                // Anything from after this process began is already in memory; anything older than the memory is gone.
                if (start.Failed || start.At >= _createdAt || start.At + PlaybackStartMemory <= now || string.IsNullOrWhiteSpace(start.Provider) ||
                    !Enum.IsDefined(start.Quality) || !double.IsFinite(start.ElapsedMs) || start.ElapsedMs is < 0 or > 3_600_000) continue;
                var samples = PlaybackStarts(new(start.Provider, start.Account, start.Revision, start.Quality));
                var index = samples.FindLastIndex(item => item.At <= start.At) + 1;
                samples.Insert(index, new(start.At, TimeSpan.FromMilliseconds(start.ElapsedMs), start.Media));
                if (samples.Count > PlaybackStartSamples) samples.RemoveAt(0);
                restored++;
            }
        }
        return restored;
    }

    private List<PlaybackStartSample> PlaybackStarts(PlaybackSourceKey key)
    {
        if (_playbackStarts.TryGetValue(key, out var samples)) return samples;
        if (_playbackStarts.Count >= MaximumObservations)
            _playbackStarts.Remove(_playbackStarts.MinBy(item => item.Value[^1].At).Key);
        return _playbackStarts[key] = [];
    }

    public PlaybackStartObservation? GetPlaybackStart(ProviderExecutionContext context, ProviderAudioQuality quality)
    {
        lock (_sync)
        {
            var key = new PlaybackSourceKey(context.ProviderId, context.Account?.AccountId, context.Account?.Revision, quality);
            if (!_playbackStarts.TryGetValue(key, out var samples)) return null;
            samples.RemoveAll(item => item.At + PlaybackStartMemory <= _clock.UtcNow);
            if (samples.Count == 0) { _playbackStarts.Remove(key); return null; }
            var ordered = samples.OrderBy(item => item.Elapsed).ToArray();
            var median = ordered.Length % 2 == 1 ? ordered[ordered.Length / 2].Elapsed :
                TimeSpan.FromTicks((ordered[ordered.Length / 2 - 1].Elapsed.Ticks + ordered[ordered.Length / 2].Elapsed.Ticks) / 2);
            var upper = ordered[Math.Max(0, (int)Math.Ceiling(ordered.Length * 0.75) - 1)].Elapsed;
            return new(median, samples.LastOrDefault(item => item.Media != null)?.Media) { UpperStart = upper };
        }
    }

    private readonly record struct PlaybackSourceKey(string Provider, Guid? Account, long? Revision, ProviderAudioQuality Quality);
    private sealed record PlaybackStartSample(DateTimeOffset At, TimeSpan Elapsed, ProviderMediaFormat? Media);

    private readonly record struct PlaybackDeliveryKey(string Provider, Guid? Account);
    private readonly record struct PlaybackDelivery(DateTimeOffset At, bool Delivered, string? Track = null);

    private sealed record PlaybackFailureRecord(DateTimeOffset Until, ProviderError Error);

    public bool IsPlaybackCoolingDown(ProviderExecutionContext context, ProviderExternalResourceId track,
        ProviderAudioQuality quality) => GetPlaybackCooldownFailure(context, track, quality) != null;

    public ProviderError? GetPlaybackCooldownFailure(ProviderExecutionContext context, ProviderExternalResourceId track,
        ProviderAudioQuality quality)
    {
        lock (_sync)
        {
            var key = PlaybackKey(context, track, quality);
            if (!_playbackFailures.TryGetValue(key, out var failure)) return null;
            if (failure.Until > _clock.UtcNow) return failure.Error;
            _playbackFailures.Remove(key);
            return null;
        }
    }

    public TimeSpan? GetPlaybackCooldownRemaining(ProviderExecutionContext context, ProviderExternalResourceId track,
        ProviderAudioQuality quality)
    {
        lock (_sync)
        {
            if (!_playbackFailures.TryGetValue(PlaybackKey(context, track, quality), out var failure)) return null;
            var remaining = failure.Until - _clock.UtcNow;
            return remaining > TimeSpan.Zero ? remaining : null;
        }
    }

    public TimeSpan? GetPauseRemaining(string providerId, Guid? accountId, ProviderCapabilityKind capability)
    {
        if (Get(Key(providerId, accountId, capability.ToString())) is not { } current) return null;
        var remaining = current.RetryAfter - _clock.UtcNow;
        return remaining > TimeSpan.Zero ? remaining : null;
    }

    private readonly record struct PlaybackItemKey(string Provider, string? Catalog, string Track, Guid? Account,
        long? Revision, ProviderAudioQuality Quality);

    private static PlaybackItemKey PlaybackKey(ProviderExecutionContext context, ProviderExternalResourceId track,
        ProviderAudioQuality quality) => new(track.ProviderId, track.Catalog, track.Value, context.Account?.AccountId,
            context.Account?.Revision, quality);

    public void Record(ProviderRuntimeStatusKey key, long? revision, bool success, long? latency,
        string? reason, bool authenticationFailure = false, TimeSpan? retryAfter = null, bool recordAttempt = false) =>
        RecordCore(key, revision, success, latency, reason, authenticationFailure, retryAfter, passive: false, recordAttempt: recordAttempt);

    internal void RestoreCheck(ProviderRuntimeStatusKey key, long? revision, ProviderRuntimeStatus status)
    {
        if (!status.HasCheckResult || status.TestedAt is not { } at) return;
        lock (_sync)
        {
            if (_observations.TryGetValue(key, out var current) &&
                (current.AccountRevision > revision || current.AccountRevision == revision &&
                    (current.ObservedAt >= at || !current.IsRecordedCheck && status.Health == ProviderHealthState.Healthy && IsCircuitOpen(current)))) return;
            RecordCore(key, revision, status.Health == ProviderHealthState.Healthy, status.LatencyMilliseconds,
                status.ReasonCode, false, null, passive: false, observedAt: at,
                signInCheckedAt: status.SignInCheckedAt, signInExpired: status.SignInExpired);
        }
    }

    private void RecordCore(ProviderRuntimeStatusKey key, long? revision, bool success, long? latency,
        string? reason, bool authenticationFailure, TimeSpan? retryAfter, bool passive, LyricsConfigurationId? configuration = null, bool recordAttempt = false, bool loginExpired = false, DateTimeOffset? observedAt = null,
        DateTimeOffset? signInCheckedAt = null, bool signInExpired = false)
    {
        if (reason == LocalCapacityException.Code) return;
        lock (_sync)
        {
            _observations.TryGetValue(key, out var previous);
            if (previous?.AccountRevision > revision) return;
            if (configuration.HasValue && previous?.AccountRevision == revision &&
                previous?.LyricsConfiguration is { } previousConfiguration && previousConfiguration.Revision > configuration.Value.Revision) return;
            var now = observedAt ?? _clock.UtcNow;
            var neutral = ProviderRuntimeStatus.IsNeutralReason(reason);
            // A rate limit pauses the source for its wait; it says the service is busy, not that it is failing.
            var busy = !success && reason == "rate-limited";
            if (!neutral)
            {
                var comparable = previous != null && previous.AccountRevision == revision &&
                    (!configuration.HasValue || previous.LyricsConfiguration == configuration);
                var withinWindow = comparable && previous!.FailureWindowStartedAt?.AddSeconds(_options.SampleTtlSeconds) > now;
                var failures = success ? 0 : withinWindow
                    ? Math.Min(previous!.ConsecutiveFailures + 1, _options.FailureThreshold) : 1;
                var media = key.Capability is ProviderCapabilities.Streaming or ProviderCapabilities.Download;
                loginExpired |= reason is "unauthorized" or "account-needs-reauthentication" or "authentication-required" or
                    "sign_in_needed" or "apple-download-sign-in-required";
                authenticationFailure |= media && reason is ("unauthorized" or "account-needs-reauthentication" or
                    "account-needs-configuration" or "authentication-required" or "sign_in_needed");
                var opens = !success && (authenticationFailure || retryAfter.HasValue || failures >= _options.FailureThreshold);
                var cooldown = TimeSpan.FromSeconds(_options.CircuitOpenSeconds);
                // A download source that fails again as soon as its pause ends is in a real outage: each new pause
                // doubles, up to 15 minutes, so a long outage is not probed every minute by a whole batch of downloads.
                var openCount = success ? 0 : !opens ? comparable ? previous!.OpenCount : 0
                    : comparable && previous!.OpenCount > 0 && !IsCircuitOpen(previous) ? previous.OpenCount + 1
                    : comparable && previous!.OpenCount > 0 ? previous.OpenCount : 1;
                if (opens && key.Capability == ProviderCapabilities.Download && !authenticationFailure && openCount > 1)
                    cooldown = TimeSpan.FromSeconds(Math.Min(MaximumDownloadPauseSeconds,
                        _options.CircuitOpenSeconds * Math.Pow(2, Math.Min(openCount - 1, 10))));
                if (retryAfter > cooldown) cooldown = TimeSpan.FromSeconds(Math.Min(retryAfter.Value.TotalSeconds, 86400));
                // A rate limit is the service saying when it takes requests again; the source is back exactly then, not
                // after the longer pause a failing source gets. A shorter ask is honoured as given.
                if (busy && retryAfter is { } told && told > TimeSpan.Zero)
                    cooldown = TimeSpan.FromSeconds(Math.Min(told.TotalSeconds, 86400));
                var background = passive && key.Capability == ProviderCapabilities.Metadata &&
                    allstarr.Core.Capabilities.ProviderRequestPriority.IsBackground;
                var listenerFailures = success ? 0 : Math.Min((withinWindow ? previous!.ListenerFailures : 0) + (background ? 0 : 1),
                    _options.FailureThreshold);
                var pausedForListeners = comparable && IsCircuitOpen(previous!) && !previous!.PausedForBackgroundOnly;
                DateTimeOffset? pausedUntil = !opens ? null : background && pausedForListeners ? previous!.RetryAfter : now.Add(cooldown);
                // A sign-in that no longer works fails for listeners just the same.
                var backgroundOnly = opens && !pausedForListeners && key.Capability == ProviderCapabilities.Metadata && !authenticationFailure &&
                    listenerFailures < _options.FailureThreshold && (background || !retryAfter.HasValue);
                var priorHealth = comparable ? previous!.HealthBeforeProbe ?? previous.Health : ProviderHealthState.Unknown;
                if (media && !withinWindow && priorHealth == ProviderHealthState.Degraded) priorHealth = ProviderHealthState.Unknown;
                var health = success ? ProviderHealthState.Healthy : !busy && (!passive && !media || opens) ? ProviderHealthState.Degraded : priorHealth;
                MakeRoom(key);
                _observations[key] = new(revision, health,
                    now, latency, SafeReason(reason), failures, pausedUntil)
                {
                    ListenerFailures = listenerFailures,
                    PausedForBackgroundOnly = backgroundOnly,
                    IsRecordedCheck = observedAt.HasValue,
                    FailedInUse = passive && health == ProviderHealthState.Degraded,
                    TryHealth = recordAttempt ? success ? ProviderHealthState.Healthy : ProviderHealthState.Degraded : null,
                    ReauthenticationRequired = signInCheckedAt.HasValue ? signInExpired :
                        !success && (loginExpired || comparable && previous!.ReauthenticationRequired),
                    SignInCheckedAt = signInCheckedAt ?? (success || loginExpired ? now : comparable ? previous!.SignInCheckedAt : null),
                    LyricsConfiguration = configuration,
                    FailureWindowStartedAt = success ? null : withinWindow ? previous!.FailureWindowStartedAt : now,
                    PausedAt = opens ? comparable && IsCircuitOpen(previous!) ? previous!.PausedAt ?? now : now : null,
                    OpenCount = openCount
                };
                if (passive && health == ProviderHealthState.Degraded && priorHealth != ProviderHealthState.Degraded)
                    _logger?.LogInformation("{Provider}/{Capability} counts as not working after {Failures} failed requests in use ({ReasonCode})",
                        key.Provider, key.Capability, failures, SafeReason(reason) ?? "unknown");
                if (key.Capability == ProviderCapabilities.Lyrics && success && previous != null &&
                    (previous.ConsecutiveFailures > 0 || previous.HealthBeforeProbe == ProviderHealthState.Degraded || previous.Health == ProviderHealthState.Degraded))
                    LyricsRecovered?.Invoke(key.Provider, key.ProviderAccountId);
                if (!_alertSamples.TryGetValue(key, out var alertSamples)) _alertSamples[key] = alertSamples = [];
                if (alertSamples.Count >= 20) alertSamples.RemoveAt(0);
                alertSamples.Add(!success && !busy && health != ProviderHealthState.Degraded
                    ? _observations[key] with { Health = ProviderHealthState.Degraded } : _observations[key]);
            }
            if (!passive && !recordAttempt) return;
            if (!_recent.TryGetValue(key, out var recent)) _recent[key] = recent = [];
            if (recent.Count >= 20) recent.RemoveAt(0);
            recent.Add(new(key, revision, new()
            {
                Provider = key.Provider,
                Capability = key.Capability,
                IsSupported = true,
                IsEnabled = true,
                Configuration = ProviderConfigurationState.Configured,
                Health = neutral || busy ? ProviderHealthState.Unknown : success ? ProviderHealthState.Healthy : ProviderHealthState.Degraded,
                TestedAt = now,
                LatencyMilliseconds = latency,
                ReasonCode = SafeReason(reason)
            }));
        }
    }

    public IReadOnlyList<ProviderCheckResult> Recent(ProviderRuntimeStatusKey key, long? revision)
    {
        lock (_sync)
            return _recent.TryGetValue(key, out var recent)
                ? recent.Where(item => item.Revision == revision && item.Status.TestedAt >= _clock.UtcNow.AddDays(-30))
                    .Reverse().ToArray() : [];
    }

    public bool Resume(ProviderRuntimeStatusKey key, long? revision)
    {
        lock (_sync)
        {
            if (!_observations.TryGetValue(key, out var current) || current.AccountRevision != revision) return false;
            _observations[key] = current with
            {
                ConsecutiveFailures = 0,
                ListenerFailures = 0,
                PausedForBackgroundOnly = false,
                RetryAfter = null,
                PausedAt = null,
                FailureWindowStartedAt = null
            };
            foreach (var item in _playbackFailures.Keys.Where(item => key.Capability == ProviderCapabilities.Streaming &&
                Key(item.Provider, item.Account, key.Capability) == key && item.Revision == revision).ToArray())
                _playbackFailures.Remove(item);
            return true;
        }
    }

    public ProviderHealthObservation? Get(ProviderRuntimeStatusKey key, long? revision = null)
    {
        lock (_sync)
            return _observations.TryGetValue(key, out var value) && IsFresh(value) &&
                (!revision.HasValue || value.AccountRevision == revision) ? value : null;
    }

    public IReadOnlyList<ProviderHealthObservation> AlertSamples(ProviderRuntimeStatusKey key, long? revision)
    {
        lock (_sync) return _alertSamples.TryGetValue(key, out var samples)
            ? samples.Where(item => item.AccountRevision == revision).ToArray() : [];
    }

    public IReadOnlyDictionary<ProviderRuntimeStatusKey, ProviderHealthObservation> Snapshot()
    {
        lock (_sync) return new Dictionary<ProviderRuntimeStatusKey, ProviderHealthObservation>(_observations);
    }

    public ProviderHealthObservation? GetForDisplay(ProviderRuntimeStatusKey key, long? revision = null)
    {
        lock (_sync)
            return _observations.TryGetValue(key, out var value) &&
                (!revision.HasValue || value.AccountRevision == revision) ? value : null;
    }

    public ProviderRouteHealthSnapshot GetRouteStatus(string providerId, Guid? accountId, ProviderCapabilityKind capability)
    {
        if (ProviderRuntimeStatusKey.CreateAccountFree(providerId, capability.ToString()).Provider == ProviderIds.AppleMusicKit &&
            capability is ProviderCapabilityKind.Streaming or ProviderCapabilityKind.Download or ProviderCapabilityKind.Lyrics &&
            AppleDownloadSnapshot is { } apple)
        {
            if (apple.State == AppleDownloadEndpointState.NeedsAuthentication)
                return new(ProviderRouteHealthState.Unavailable, false,
                    ReasonCode: ProviderError.AppleDownloadSignInRequired().Code);
            if (apple.ReasonCode == "unsupported_api_version")
                return new(ProviderRouteHealthState.Unavailable, false,
                    ReasonCode: ProviderError.AppleDownloadGatewayUpdateRequired().Code);
        }
        var current = Get(Key(providerId, accountId, capability.ToString()));
        var open = current?.RetryAfter > _clock.UtcNow &&
            !(current.PausedForBackgroundOnly && !allstarr.Core.Capabilities.ProviderRequestPriority.IsBackground);
        // A refused sign-in stays refused until it is renewed or works again, however old the answer is.
        var refused = accountId.HasValue && GetForDisplay(Key(providerId, accountId, capability.ToString())) is
        { ReauthenticationRequired: true } last ? last.AccountRevision : null;
        return new(current?.Health == ProviderHealthState.Healthy ? ProviderRouteHealthState.Healthy :
            ProviderRouteHealthState.Unknown, open, current?.AccountRevision)
        { RefusedRevision = refused };
    }

    public bool IsCircuitOpen(ProviderHealthObservation observation) => observation.RetryAfter > _clock.UtcNow;

    public sealed record ProbeObservation(ProviderRuntimeStatusKey Key, ProviderHealthObservation Current,
        ProviderHealthObservation? Previous);

    public ProbeObservation? BeginProbe(ProviderRuntimeStatusKey key, long? revision)
    {
        lock (_sync)
        {
            _observations.TryGetValue(key, out var previous);
            if (previous?.AccountRevision > revision) return null;
            var current = new ProviderHealthObservation(revision, ProviderHealthState.Testing, _clock.UtcNow,
                null, null, previous != null && previous.AccountRevision == revision ? previous.ConsecutiveFailures : 0,
                previous != null && previous.AccountRevision == revision ? previous.RetryAfter : null)
            {
                PausedAt = previous != null && previous.AccountRevision == revision ? previous.PausedAt : null,
                ListenerFailures = previous != null && previous.AccountRevision == revision ? previous.ListenerFailures : 0,
                PausedForBackgroundOnly = previous != null && previous.AccountRevision == revision && previous.PausedForBackgroundOnly,
                ReauthenticationRequired = previous != null && previous.AccountRevision == revision && previous.ReauthenticationRequired,
                SignInCheckedAt = previous != null && previous.AccountRevision == revision ? previous.SignInCheckedAt : null,
                FailureWindowStartedAt = previous != null && previous.AccountRevision == revision ? previous.FailureWindowStartedAt : null,
                HealthBeforeProbe = previous != null && previous.AccountRevision == revision
                    ? previous.HealthBeforeProbe ?? previous.Health : ProviderHealthState.Unknown
            };
            MakeRoom(key);
            _observations[key] = current;
            return new(key, current, previous);
        }
    }

    public void CancelProbe(ProbeObservation? probe)
    {
        if (probe == null) return;
        lock (_sync)
        {
            if (!_observations.TryGetValue(probe.Key, out var current) || !ReferenceEquals(current, probe.Current)) return;
            if (probe.Previous == null) _observations.Remove(probe.Key);
            else _observations[probe.Key] = probe.Previous;
        }
    }

    public IReadOnlyList<SidecarStatus> GetAll()
    {
        lock (_sync) return _sidecars.Values.OrderBy(item => item.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public bool TryGet(string id, out SidecarStatus status)
    {
        lock (_sync) return _sidecars.TryGetValue(id, out status!);
    }

    public void Set(SidecarStatus status)
    {
        lock (_sync) _sidecars[status.Id] = status;
    }

    private bool IsFresh(ProviderHealthObservation observation) =>
        observation.ObservedAt.AddSeconds(_options.SampleTtlSeconds) > _clock.UtcNow ||
        observation.RetryAfter > _clock.UtcNow;

    private void MakeRoom(ProviderRuntimeStatusKey key)
    {
        if (_observations.Count < MaximumObservations || _observations.ContainsKey(key)) return;
        var oldest = _observations.MinBy(item => item.Value.ObservedAt).Key;
        _observations.Remove(oldest);
        _recent.Remove(oldest);
        _alertSamples.Remove(oldest);
    }

    private static ProviderRuntimeStatusKey Key(string provider, Guid? account, string capability) =>
        account.HasValue ? ProviderRuntimeStatusKey.CreateManaged(provider, capability, account.Value) :
            ProviderRuntimeStatusKey.CreateAccountFree(provider, capability);

    private static string? SafeReason(string? reason) => reason switch
    {
        null => null,
        "apple-web-token-unavailable" or "provider-contract-changed" or "capability-unavailable" or
        "account-needs-configuration" or "account-needs-reauthentication" or "unauthorized" or
        "rate-limited" or "transient-failure" or "permanent-failure" or "incompatible-media" or "probe_failed" or "timeout" or
        "sample-unavailable" or "service_unavailable" or "download-not-verified" or "probe_not_available" or
        "container-conversion-failed" or "media-tools-unavailable" or "verification-required" or
        "authentication-required" or "access-denied" or "not-found" or "metadata-not-found" or "metadata-invalid" or "playlist-not-found" or
        "playlist-empty" or "playlist-invalid" or "playlist-sample-unavailable" or "probe-limit-exceeded" or
        "blocked-by-challenge" or "lyrics-upstream-busy-or-timed-out" or "unreachable" or "sidecar_not_installed" or "sidecar_unreachable" or "sidecar_timeout" or
        "sidecar_authentication_required" or "sidecar_version_mismatch" or "sign_in_needed" or "apple-download-sign-in-required" or
        ProviderError.AccountLowerQualityCode => reason,
        _ => "probe_failed"
    };
}
