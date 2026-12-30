using allstarr.Providers.ListenBrainz;
using allstarr.Core.Providers.AppleMusicKit;
using System.Collections.Concurrent;
using allstarr.Models.Settings;
using allstarr.Core.Capabilities;
using Microsoft.Extensions.Options;
using allstarr.Core.Health;
using allstarr.Core.Operations;
using allstarr.Services.AppleMusic;

namespace allstarr.Core.Providers;

public sealed record ProviderRuntimeEvidenceSnapshot(
    bool CircuitOpen,
    DateTimeOffset? AutomaticRetryAt,
    int? FailureCount,
    string? AutomaticPauseReasonCode,
    DateTimeOffset? AutomaticPausedAt = null)
{
    public static ProviderRuntimeEvidenceSnapshot Empty { get; } = new(false, null, null, null);
}

// SignInProven: at least one capability that needs the account passed, so the credential itself was accepted.
public sealed record ProviderConnectionTestResult(bool Healthy, IReadOnlyList<ProviderRuntimeStatus> Statuses, bool SignInProven = false);

/// <summary>
/// Current status for built-in providers. Reads are side-effect free. Explicit
/// probes and normal activity share account, revision and capability observations.
/// The latest evidence remains visible after volatile routing samples expire.
/// </summary>
public class ProviderStatusManager
{
    private readonly ConcurrentDictionary<ProviderRuntimeStatusKey,
        (long? Revision, ProviderRuntimeStatus Status)> _recordedChecks = new();

    // The built-in Tidal source is frozen for 3.0 (TidalProviderRegistration.Offered): while it is, it isn't a known provider.
    private static readonly (string Provider, string Capability, ProviderAccountRequirement AccountRequirement)[] KnownCapabilities =
        AllKnownCapabilities().Where(item => item.Provider != "tidal" || Tidal.TidalProviderRegistration.Offered).ToArray();

    // Unlike KnownCapabilities this keeps a frozen source, whose stored accounts still report their status.
    private static readonly HashSet<(string Provider, string Capability)> BuiltInCapabilities =
        AllKnownCapabilities().Select(item => (item.Provider, item.Capability)).ToHashSet();

    private static (string Provider, string Capability, ProviderAccountRequirement AccountRequirement)[] AllKnownCapabilities() =>
    [
        ("spotify", ProviderCapabilities.Playlist, ProviderAccountRequirement.Required),
        ("spotify", ProviderCapabilities.Lyrics, ProviderAccountRequirement.Required),
        (ProviderIds.AppleMusicKit, ProviderCapabilities.Metadata, ProviderAccountRequirement.Optional),
        (ProviderIds.AppleMusicKit, ProviderCapabilities.Playlist, ProviderAccountRequirement.Optional),
        (ProviderIds.AppleMusicKit, ProviderCapabilities.Streaming, ProviderAccountRequirement.Required),
        (ProviderIds.AppleMusicKit, ProviderCapabilities.Download, ProviderAccountRequirement.Required),
        (ProviderIds.AppleMusicKit, ProviderCapabilities.Lyrics, ProviderAccountRequirement.Required),
        ("deezer", ProviderCapabilities.Metadata, ProviderAccountRequirement.None),
        ("deezer", ProviderCapabilities.Streaming, ProviderAccountRequirement.Required),
        ("deezer", ProviderCapabilities.Download, ProviderAccountRequirement.Required),
        ("deezer", ProviderCapabilities.Playlist, ProviderAccountRequirement.Required),
        ("qobuz", ProviderCapabilities.Metadata, ProviderAccountRequirement.Required),
        ("qobuz", ProviderCapabilities.Streaming, ProviderAccountRequirement.Required),
        ("qobuz", ProviderCapabilities.Download, ProviderAccountRequirement.Required),
        ("qobuz", ProviderCapabilities.Playlist, ProviderAccountRequirement.Required),
        ("tidal", ProviderCapabilities.Metadata, ProviderAccountRequirement.Required),
        ("tidal", ProviderCapabilities.Streaming, ProviderAccountRequirement.Required),
        ("amll", ProviderCapabilities.Lyrics, ProviderAccountRequirement.None),
        ("zarzlrc", ProviderCapabilities.Lyrics, ProviderAccountRequirement.None),
        ("paxsenix", ProviderCapabilities.Lyrics, ProviderAccountRequirement.None),
        ("neteaselyrics", ProviderCapabilities.Lyrics, ProviderAccountRequirement.None),
        ("qqlyrics", ProviderCapabilities.Lyrics, ProviderAccountRequirement.None),
        ("kugoulyrics", ProviderCapabilities.Lyrics, ProviderAccountRequirement.None),
        ("lrcmux", ProviderCapabilities.Lyrics, ProviderAccountRequirement.None),
        ("lrcred", ProviderCapabilities.Lyrics, ProviderAccountRequirement.None),
        ("unison", ProviderCapabilities.Lyrics, ProviderAccountRequirement.None),
        ("genius", ProviderCapabilities.Lyrics, ProviderAccountRequirement.None),
        ("lrclib", ProviderCapabilities.Lyrics, ProviderAccountRequirement.None),
        ("lyricsplus", ProviderCapabilities.Lyrics, ProviderAccountRequirement.None),
        ("musixmatch", ProviderCapabilities.Lyrics, ProviderAccountRequirement.Optional),
        ("spicylyrics", ProviderCapabilities.Lyrics, ProviderAccountRequirement.Required),
        ("lastfm", ProviderCapabilities.Scrobbling, ProviderAccountRequirement.Required),
        ("listenbrainz", ProviderCapabilities.Scrobbling, ProviderAccountRequirement.Required),
        ("listenbrainz", ProviderCapabilities.Playlist, ProviderAccountRequirement.Optional),
        ("multi-scrobbler", ProviderCapabilities.Scrobbling, ProviderAccountRequirement.Required),
        ("koito", ProviderCapabilities.Scrobbling, ProviderAccountRequirement.Required)
    ];

    private readonly IConfiguration _configuration;
    private readonly ILogger<ProviderStatusManager> _logger;
    private readonly SpotifyApiSettings _spotifySettings;
    private readonly AppleDownloadSettings _appleMusicSettings;
    private readonly DeezerSettings _deezerSettings;
    private readonly ProviderRuntimeHealth _health;
    private readonly IServiceProvider? _services;
    private readonly IPlatformClock _clock;
    private readonly ProviderCapabilityProbes _probes;
    private AppleDownloadEndpointSnapshot? AppleDownloadSnapshot => _health.AppleDownloadSnapshot;

    public ProviderStatusManager(
        IConfiguration configuration,
        IHttpClientFactory httpClientFactory,
        ILogger<ProviderStatusManager> logger,
        IOptions<SpotifyApiSettings> spotifySettings,
        IOptions<AppleDownloadSettings> appleMusicSettings,
        IOptions<DeezerSettings> deezerSettings,
        IOptions<QobuzSettings> qobuzSettings,
        ProviderRuntimeHealth? health = null,
        IAppleDownloadEndpointDiscovery? appleDownloadDiscovery = null,
        IServiceProvider? services = null,
        IPlatformClock? clock = null)
    {
        _configuration = configuration;
        _logger = logger;
        _spotifySettings = spotifySettings.Value;
        _appleMusicSettings = appleMusicSettings.Value;
        _deezerSettings = deezerSettings.Value;
        _services = services;
        _clock = clock ?? new SystemPlatformClock();
        _health = health ?? new ProviderRuntimeHealth(clock: _clock);
        _probes = new(configuration, httpClientFactory, logger, _spotifySettings, _deezerSettings, qobuzSettings.Value,
            _health, appleDownloadDiscovery, services, _clock);
    }

    private bool IsKnownBuiltInProvider(string providerId) =>
        KnownCapabilities.Any(capability => string.Equals(capability.Provider, providerId, StringComparison.OrdinalIgnoreCase));

    public bool IsKnownProvider(string providerId) =>
        IsKnownBuiltInProvider(Normalize(providerId)) ||
        ProviderRegistry?.TryGet(Normalize(providerId), out _) == true;

    public IReadOnlyList<ProviderAccountRequirement> GetAccountRequirements(string providerId) =>
        RuntimeCapabilities()
            .Where(item => string.Equals(item.Provider, Normalize(providerId), StringComparison.OrdinalIgnoreCase))
            .Select(item => item.AccountRequirement)
            .ToList();

    /// <summary>
    /// Returns only capabilities whose typed contract permits execution without
    /// a provider account. Account-bound status is available through the managed APIs.
    /// </summary>
    public IReadOnlyList<ProviderRuntimeStatus> GetAllAccountFreeStatuses() =>
        RuntimeCapabilities()
            .Where(item => item.AccountRequirement != ProviderAccountRequirement.Required)
            .Select(item => GetAccountFreeStatus(item.Provider, item.Capability))
            .ToList();

    public IReadOnlyList<ProviderRuntimeStatus> GetAppleDownloadEndpointStatuses() =>
        new[] { ProviderCapabilities.Streaming, ProviderCapabilities.Download, ProviderCapabilities.Lyrics }
            .Select(capability => ProviderRuntimeStatusKey.CreateAccountFree(ProviderIds.AppleMusicKit, capability))
            .Select(key => GetStatusCore(key, BuildBaselineStatus(key)))
            .ToList();

    /// <summary>
    /// Returns the capabilities for one managed provider account. Credential
    /// configuration is evaluated from that account's decrypted, in-memory view;
    /// it never falls back to another account's deployment-global credential.
    /// </summary>
    public IReadOnlyList<ProviderRuntimeStatus> GetAllManagedStatuses(
        string provider,
        Guid providerAccountId,
        IReadOnlyDictionary<string, string> accountSecrets,
        long? accountRevision = null)
    {
        var normalizedProvider = Normalize(provider);
        return RuntimeCapabilities()
            .Where(item => item.Provider == normalizedProvider)
            .Select(item => GetManagedStatus(
                item.Provider,
                item.Capability,
                providerAccountId,
                accountSecrets, accountRevision))
            .ToList();
    }

    public ProviderRuntimeStatus GetManagedStatus(
        string provider,
        string capability,
        Guid providerAccountId,
        IReadOnlyDictionary<string, string> accountSecrets,
        long? accountRevision = null)
    {
        var key = ProviderRuntimeStatusKey.CreateManaged(
            provider,
            capability,
            providerAccountId);
        var baseline = ApplyManagedAccountConfiguration(
            BuildBaselineStatus(key),
            accountSecrets);
        return WithSignInStatus(key, accountRevision, GetStatusCore(key, baseline, accountRevision));
    }

    /// <summary>
    /// Returns a truthful snapshot without starting a probe or inventing a timestamp.
    /// </summary>
    public ProviderRuntimeStatus GetAccountFreeStatus(
        string provider,
        string capability)
    {
        RequireAccountFreeCapability(provider, capability);
        var key = ProviderRuntimeStatusKey.CreateAccountFree(provider, capability);
        return GetStatusCore(key, BuildBaselineStatus(key));
    }

    public ProviderRuntimeEvidenceSnapshot GetCurrentRuntimeEvidence(
        ProviderRuntimeStatusKey key,
        long? accountRevision,
        ProviderRuntimeStatus currentStatus)
    {
        if (!currentStatus.IsSupported || !currentStatus.IsEnabled ||
            currentStatus.Configuration == ProviderConfigurationState.NeedsConfiguration)
            return ProviderRuntimeEvidenceSnapshot.Empty;

        var observation = _health.Get(key, accountRevision);
        // A pause that holds back only background work leaves the service in use for everybody who asks it something.
        if (observation == null || observation.PausedForBackgroundOnly || !_health.IsCircuitOpen(observation))
            return ProviderRuntimeEvidenceSnapshot.Empty;

        return new(
            true,
            observation.RetryAfter,
            observation.ConsecutiveFailures,
            observation.ReasonCode ?? "circuit_open",
            observation.PausedAt);
    }

    public IReadOnlyList<ProviderCheckResult> RecentAttempts(ProviderRuntimeStatusKey key, long? revision) =>
        _health.Recent(key, revision);

    public bool ResumeAutomaticUse(ProviderRuntimeStatusKey key, long? revision) => _health.Resume(key, revision);

    public ProviderRuntimeStatus RestoreCheckResult(ProviderRuntimeStatusKey key, long? revision, ProviderRuntimeStatus status, bool recordMediaEvidence = true)
    {
        if (!IsCapabilitySupported(key.Provider, key.Capability)) return status;
        if (ProviderRuntimeStatus.IsNeutralReason(status.ReasonCode))
            status = status with { Health = ProviderHealthState.Unknown, CircuitOpen = false };
        if (status.Health == ProviderHealthState.Healthy && status.SignInExpired)
            status = status with { SignInExpired = false, SignInCheckedAt = status.TestedAt };
        _recordedChecks.AddOrUpdate(key, (revision, status), (_, previous) =>
            previous.Revision > revision || previous.Status.TestedAt > status.TestedAt ? previous : (revision, status));
        if (recordMediaEvidence || key.Capability is not (ProviderCapabilities.Streaming or ProviderCapabilities.Download))
            _health.RestoreCheck(key, revision, status);
        return WithSignInStatus(key, revision, status);
    }

    public bool CanProveAccountAuthentication(ProviderRuntimeStatusKey key) =>
        IsCapabilitySupported(key.Provider, key.Capability) && (!CanRunWithoutAccount(key.Provider, key.Capability) ||
            key.ProviderAccountId.HasValue && (key.Provider == ProviderIds.AppleMusicKit && key.Capability == ProviderCapabilities.Playlist ||
                ProviderRegistry?.TryGet(key.Provider, out var descriptor) == true && descriptor!.UsesSignedSession));

    public (bool SignInExpired, DateTimeOffset? SignInCheckedAt) GetAccountSignInStatus(string provider, Guid accountId, long revision)
    {
        var latest = _health.Snapshot().Where(item => item.Key.Provider == Normalize(provider) &&
                item.Key.ProviderAccountId == accountId && item.Value.AccountRevision == revision &&
                CanProveAccountAuthentication(item.Key) && item.Value.SignInCheckedAt.HasValue)
            .OrderByDescending(item => item.Value.SignInCheckedAt).ThenByDescending(item => item.Value.ReauthenticationRequired)
            .Select(item => item.Value).FirstOrDefault();
        return (latest?.ReauthenticationRequired ?? false, latest?.SignInCheckedAt);
    }

    private ProviderRuntimeStatus WithSignInStatus(ProviderRuntimeStatusKey key, long? revision, ProviderRuntimeStatus status)
    {
        var observation = CanProveAccountAuthentication(key) ? _health.GetForDisplay(key, revision) : null;
        return status with { SignInExpired = observation?.ReauthenticationRequired ?? false, SignInCheckedAt = observation?.SignInCheckedAt };
    }

    public bool IsAlertObservationEnabled(ProviderRuntimeStatusKey key) =>
        IsCapabilitySupported(key.Provider, key.Capability) && BuildBaselineStatus(key).IsEnabled;

    public bool CanTestCapability(string provider, string capability) =>
        HasProbe(Normalize(provider), Normalize(capability));

    public bool CanTestAccountFreeCapability(string provider, string capability) =>
        CanRunWithoutAccount(provider, capability) && CanTestCapability(provider, capability);

    internal ProviderCheckResult? RecordDownloadVerification(ProviderCtsDiagnosticResult measurement, long? revision)
    {
        if (!measurement.Succeeded || !measurement.DownloadVerified || measurement.SampleBytes <= 0 ||
            !IsCapabilitySupported(measurement.ProviderId, ProviderCapabilities.Download)) return null;
        var key = measurement.ProviderAccountId is { } accountId
            ? ProviderRuntimeStatusKey.CreateManaged(measurement.ProviderId, ProviderCapabilities.Download, accountId)
            : ProviderRuntimeStatusKey.CreateAccountFree(measurement.ProviderId, ProviderCapabilities.Download);
        _health.Record(key, revision, true, (long?)measurement.ClickToStreamMilliseconds, null);
        var result = BuildBaselineStatus(key) with
        {
            Health = ProviderHealthState.Healthy,
            TestedAt = _health.GetForDisplay(key, revision)?.ObservedAt ?? _clock.UtcNow,
            LatencyMilliseconds = (long?)measurement.ClickToStreamMilliseconds,
            ReasonCode = null,
            VerificationMeasurementId = measurement.MeasurementId,
            VerificationMethod = "streaming-download"
        };
        RestoreCheckResult(key, revision, result, recordMediaEvidence: false);
        return new(key, revision, result);
    }

    internal ProviderCheckResult? RecordStreamingMeasurement(ProviderCtsDiagnosticResult measurement, long? revision)
    {
        if (!IsCapabilitySupported(measurement.ProviderId, ProviderCapabilities.Streaming)) return null;
        var key = measurement.ProviderAccountId is { } accountId
            ? ProviderRuntimeStatusKey.CreateManaged(measurement.ProviderId, ProviderCapabilities.Streaming, accountId)
            : ProviderRuntimeStatusKey.CreateAccountFree(measurement.ProviderId, ProviderCapabilities.Streaming);
        var measured = measurement.ReasonCode == "account-needs-reauthentication" ||
            !ProviderRuntimeStatus.IsNeutralReason(measurement.ReasonCode) &&
            measurement.Stage is not ("capability" or "account-resolution" or "concurrency");
        if (measured) _health.Record(key, revision, measurement.Succeeded, (long?)measurement.ClickToStreamMilliseconds, measurement.ReasonCode);
        var result = BuildBaselineStatus(key) with
        {
            Health = !measured ? ProviderHealthState.Unknown : measurement.Succeeded ? ProviderHealthState.Healthy : ProviderHealthState.Degraded,
            TestedAt = _health.GetForDisplay(key, revision)?.ObservedAt ?? _clock.UtcNow,
            LatencyMilliseconds = (long?)measurement.ClickToStreamMilliseconds,
            ReasonCode = measurement.ReasonCode
        };
        result = RestoreCheckResult(key, revision, result, recordMediaEvidence: false);
        return new(key, revision, result, measurement.SeekRung);
    }

    internal ProviderHealthState GetLatestCapabilityHealth(ProviderExecutionContext context, ProviderCapabilityKind capability)
    {
        var key = context.Account is { } account
            ? ProviderRuntimeStatusKey.CreateManaged(context.ProviderId, capability.ToString(), account.AccountId)
            : ProviderRuntimeStatusKey.CreateAccountFree(context.ProviderId, capability.ToString());
        return GetStatusCore(key, new()
        {
            Provider = key.Provider,
            Capability = key.Capability,
            IsSupported = true,
            IsEnabled = true,
            Configuration = ProviderConfigurationState.Configured,
            Health = ProviderHealthState.Unknown
        }, context.Account?.Revision, includeTryResult: false, routing: true).Health;
    }

    // Routing (playback start) waits for sustained failures before it avoids a streaming or download source, so one
    // failed check does not push a reliable source down the order. The displayed status shows that check as it is: a
    // source whose newest check failed is not "working" on Sources or Home until a later check or a real play passes.
    private ProviderRuntimeStatus GetStatusCore(
        ProviderRuntimeStatusKey key,
        ProviderRuntimeStatus baseline,
        long? accountRevision = null,
        bool includeTryResult = true,
        bool routing = false)
    {
        if (key.Provider == ProviderIds.AppleMusicKit &&
            key.Capability is ProviderCapabilities.Streaming or ProviderCapabilities.Download or ProviderCapabilities.Lyrics &&
            AppleDownloadSnapshot is { } apple && apple.State != AppleDownloadEndpointState.Available)
            return baseline with
            {
                Health = ProviderHealthState.Degraded,
                ReasonCode = apple.State == AppleDownloadEndpointState.NeedsAuthentication
                    ? ProviderError.AppleDownloadSignInRequired().Code : apple.ReasonCode == "unsupported_api_version"
                        ? ProviderError.AppleDownloadGatewayUpdateRequired().Code : apple.ReasonCode,
                TestedAt = _health.AppleDownloadObservedAt
            };
        if (key.Provider == ProviderIds.AppleMusicKit &&
            key.Capability is ProviderCapabilities.Streaming or ProviderCapabilities.Download or ProviderCapabilities.Lyrics &&
            baseline.ReasonCode == "provider_account_required")
            return baseline with { ReasonCode = ProviderError.AppleDownloadSignInRequired().Code };
        if (key.Provider == AppleMusicClient.ProviderId &&
            key.Capability is ProviderCapabilities.Metadata or ProviderCapabilities.Playlist &&
            _services?.GetService<AppleWebTokenProvider>() is { FailureCode: not null } tokens)
            return baseline with { Health = ProviderHealthState.Degraded, ReasonCode = tokens.FailureCode, TestedAt = tokens.ObservedAt };
        if (!baseline.IsSupported) return baseline;
        // Display the newest evidence, with explicit checks winning completed ties; routing TTL cannot revive older checks.
        var observation = _health.GetForDisplay(key, accountRevision);
        // Requests that failed in use describe the service while they are fresh. After that the last check stands again,
        // as it does for routing; a sign-in that ran out stays until somebody renews it.
        if (observation is { FailedInUse: true, ReauthenticationRequired: false } &&
            key.Capability is not (ProviderCapabilities.Streaming or ProviderCapabilities.Download) &&
            _health.Get(key, accountRevision) == null)
            observation = null;
        var tryHealth = includeTryResult ? observation?.TryHealth : null;
        var runtime = GetCurrentRuntimeEvidence(key, accountRevision, baseline);
        if (_recordedChecks.TryGetValue(key, out var recorded) && recorded.Revision == accountRevision &&
            (observation == null || recorded.Status.TestedAt > observation.ObservedAt ||
                observation.Health != ProviderHealthState.Testing && recorded.Status.TestedAt == observation.ObservedAt))
        {
            var health = recorded.Status.TestedAt == observation?.ObservedAt && tryHealth.HasValue ? tryHealth.Value :
                !routing && recorded.Status.Health == ProviderHealthState.Degraded ? ProviderHealthState.Degraded :
                CurrentMediaHealth(key, observation, recorded.Status.Health);
            return baseline with
            {
                Health = health,
                TestedAt = recorded.Status.TestedAt,
                LatencyMilliseconds = recorded.Status.LatencyMilliseconds,
                VerificationMeasurementId = recorded.Status.VerificationMeasurementId,
                VerificationMethod = recorded.Status.VerificationMethod,
                CircuitOpen = runtime.CircuitOpen,
                RetryAt = RateLimitRetryAt(runtime),
                ReasonCode = BaselineReasonTakesPrecedence(baseline) ? baseline.ReasonCode :
                    health == ProviderHealthState.Healthy &&
                        key.Capability is ProviderCapabilities.Streaming or ProviderCapabilities.Download ? null : recorded.Status.ReasonCode
            };
        }
        if (observation == null) return baseline with { CircuitOpen = runtime.CircuitOpen };
        var observedHealth = tryHealth ?? CurrentMediaHealth(key, observation, observation.Health);
        return baseline with
        {
            Health = observedHealth,
            TestedAt = observation.Health == ProviderHealthState.Testing ? null : observation.ObservedAt,
            LatencyMilliseconds = observation.LatencyMilliseconds,
            CircuitOpen = runtime.CircuitOpen,
            RetryAt = RateLimitRetryAt(runtime),
            ReasonCode = BaselineReasonTakesPrecedence(baseline) ? baseline.ReasonCode :
                runtime.CircuitOpen && !observation.ReauthenticationRequired && !tryHealth.HasValue ? "circuit_open" : observedHealth == ProviderHealthState.Healthy &&
                    key.Capability is ProviderCapabilities.Streaming or ProviderCapabilities.Download ? null : observation.ReasonCode
        };
    }

    // A rate limit pauses the capability until the wait Allstarr took from the service (capped where the source's
    // adapter caps it); the pause's end is when Allstarr uses it again.
    private static DateTimeOffset? RateLimitRetryAt(ProviderRuntimeEvidenceSnapshot runtime) =>
        runtime is { CircuitOpen: true, AutomaticPauseReasonCode: "rate-limited" } ? runtime.AutomaticRetryAt : null;

    internal ProviderHealthState GetCurrentCheckHealth(ProviderCheckResult result) =>
        CurrentMediaHealth(result.Key, _health.GetForDisplay(result.Key, result.Revision), result.Status.Health);

    private ProviderHealthState CurrentMediaHealth(ProviderRuntimeStatusKey key, ProviderHealthObservation? observation,
        ProviderHealthState fallback)
    {
        if (key.Capability is not (ProviderCapabilities.Streaming or ProviderCapabilities.Download) ||
            fallback is ProviderHealthState.Testing or ProviderHealthState.Unknown) return fallback;
        if (observation == null) return fallback == ProviderHealthState.Degraded ? ProviderHealthState.Unknown : fallback;
        // A failed check remains in history, but only sustained, fresh failures describe a current outage.
        if (observation.Health == ProviderHealthState.Degraded && _health.Get(key, observation.AccountRevision) == null)
            return ProviderHealthState.Unknown;
        return observation.Health;
    }

    /// <summary>
    /// Explicitly probes one capability/account key. Status is observable as Testing
    /// while the request is in flight.
    /// </summary>
    public async Task<ProviderRuntimeStatus> TestAccountFreeProviderCapabilityAsync(
        string provider,
        string capability,
        CancellationToken cancellationToken = default)
    {
        RequireAccountFreeCapability(provider, capability);
        return await TestProviderCapabilityCoreAsync(
            provider,
            capability,
            providerAccountId: null,
            accountSecrets: null,
            cancellationToken, null);
    }

    public async Task<ProviderRuntimeStatus> TestManagedProviderCapabilityAsync(
        string provider,
        string capability,
        Guid providerAccountId,
        IReadOnlyDictionary<string, string> accountSecrets,
        CancellationToken cancellationToken = default,
        long? accountRevision = null) =>
        await TestProviderCapabilityCoreAsync(
            provider,
            capability,
            providerAccountId,
            accountSecrets,
            cancellationToken, accountRevision);

    private async Task<ProviderRuntimeStatus> TestProviderCapabilityCoreAsync(
        string provider,
        string capability,
        Guid? providerAccountId,
        IReadOnlyDictionary<string, string>? accountSecrets,
        CancellationToken cancellationToken,
        long? accountRevision)
    {
        var key = providerAccountId.HasValue
            ? ProviderRuntimeStatusKey.CreateManaged(provider, capability, providerAccountId.Value)
            : ProviderRuntimeStatusKey.CreateAccountFree(provider, capability);
        var baseline = BuildBaselineStatus(key);
        if (accountSecrets != null)
        {
            baseline = ApplyManagedAccountConfiguration(baseline, accountSecrets);
        }

        if (!baseline.IsSupported ||
            !baseline.IsEnabled ||
            baseline.Configuration == ProviderConfigurationState.NeedsConfiguration)
        {
            return baseline;
        }

        if (!HasProbe(key.Provider, key.Capability))
        {
            return baseline with { ReasonCode = "probe_not_available" };
        }

        var probeObservation = _health.BeginProbe(key, accountRevision);

        _logger.LogDebug(
            "Testing provider capability {Provider}/{Capability}",
            key.Provider,
            key.Capability);

        var startedAt = _clock.UtcNow;
        try
        {
            TryGetExtensionCapability(key.Provider, key.Capability, out var extensionCapability);
            var probe = await _probes.RunAsync(
                key.Provider,
                key.Capability,
                extensionCapability,
                providerAccountId,
                accountSecrets,
                cancellationToken);
            if (key.Capability == ProviderCapabilities.Download && probe.Success)
                probe = new(false, await DownloadsStoppedAsync(key, accountRevision, cancellationToken)
                    ? ProviderError.AccountLowerQualityCode : "download-not-verified", probe.MeasuresLatency);
            if (probe.IsNeutral || ProviderRuntimeStatus.IsNeutralReason(probe.ReasonCode))
            {
                _health.CancelProbe(probeObservation);
                var previous = GetStatusCore(key, baseline, accountRevision);
                if (previous.VerificationMeasurementId.HasValue && previous.Health == ProviderHealthState.Healthy)
                    return previous;
                var neutral = baseline with { ReasonCode = probe.ReasonCode, TestedAt = _clock.UtcNow };
                RestoreCheckResult(key, accountRevision, neutral);
                return neutral;
            }
            if (key.Provider == ProviderIds.AppleMusicKit)
            {
                baseline = BuildBaselineStatus(key);
                if (accountSecrets != null) baseline = ApplyManagedAccountConfiguration(baseline, accountSecrets);
            }
            var failureReason = key.Provider == ProviderIds.AppleMusicKit &&
                key.Capability is ProviderCapabilities.Streaming or ProviderCapabilities.Download or ProviderCapabilities.Lyrics &&
                AppleDownloadSnapshot != null
                ? AppleDownloadSnapshot.Capability(key.Capability).ReasonCode ?? AppleDownloadSnapshot.ReasonCode
                : "probe_failed";
            var latencyMilliseconds = probe.MeasuresLatency
                ? (long?)Math.Max(0, (_clock.UtcNow - startedAt).TotalMilliseconds)
                : null;
            var result = baseline with
            {
                Health = probe.Success ? ProviderHealthState.Healthy : ProviderHealthState.Degraded,
                TestedAt = _clock.UtcNow,
                LatencyMilliseconds = latencyMilliseconds,
                ReasonCode = probe.Success ? null : probe.ReasonCode ?? failureReason
            };

            // A rate limit carries the service's wait, so the check pauses the capability like real use does.
            _health.Record(key, accountRevision, probe.Success, latencyMilliseconds, result.ReasonCode,
                retryAfter: probe.Success ? null : probe.RetryAfter);
            result = result with { RetryAt = RateLimitRetryAt(GetCurrentRuntimeEvidence(key, accountRevision, result)) };
            if (_recordedChecks.ContainsKey(key)) RestoreCheckResult(key, accountRevision, result);
            _logger.LogInformation(
                "Provider capability probe result: {Provider}/{Capability} => {Health} ({ReasonCode})",
                key.Provider,
                key.Capability,
                result.Health,
                result.ReasonCode ?? "none");
            return WithSignInStatus(key, accountRevision, result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _health.CancelProbe(probeObservation);
            throw;
        }
        catch (Exception ex)
        {
            var result = baseline with
            {
                Health = ProviderHealthState.Degraded,
                TestedAt = _clock.UtcNow,
                LatencyMilliseconds = (long)Math.Max(0, (_clock.UtcNow - startedAt).TotalMilliseconds),
                ReasonCode = ex is OperationCanceledException ? "timeout" : "unreachable"
            };
            _health.Record(key, accountRevision, false, result.LatencyMilliseconds, result.ReasonCode);
            if (_recordedChecks.ContainsKey(key)) RestoreCheckResult(key, accountRevision, result);

            // Keep provider response bodies, URLs, and credentials out of status logs.
            _logger.LogWarning(
                "Provider capability probe failed: {Provider}/{Capability} ({ExceptionType})",
                key.Provider,
                key.Capability,
                ex.GetType().Name);
            return WithSignInStatus(key, accountRevision, result);
        }
    }

    /// <summary>
    /// Checks every capability of one account and returns each one's status (skipped ones as their untested baseline),
    /// so callers can explain a failure.
    /// </summary>
    public async Task<ProviderConnectionTestResult> TestManagedProviderConnectionDetailsAsync(
        string provider,
        Guid providerAccountId,
        IReadOnlyDictionary<string, string> accountSecrets,
        CancellationToken cancellationToken = default,
        long? accountRevision = null)
    {
        var normalized = Normalize(provider);
        var capabilities = RuntimeCapabilities()
            .Where(item => item.Provider == normalized && HasProbe(item.Provider, item.Capability))
            .Select(item => item.Capability)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (capabilities.Length == 0)
        {
            return new(false, []);
        }

        // Capabilities are checked side by side under one time limit, so a slow or stuck one can't hold up the answer
        // for the others; it is reported as timed out.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(ConnectionCheckBudget);
        var statuses = await Task.WhenAll(capabilities.Select(capability => TestWithinBudgetAsync(
            normalized, capability, providerAccountId, accountSecrets, accountRevision, cancellationToken, budget.Token)));
        cancellationToken.ThrowIfCancellationRequested();

        var attempted = false;
        var healthy = true;
        var signInProven = false;
        foreach (var result in statuses)
        {
            attempted |= result.HasCheckResult;
            healthy &= result.Health != ProviderHealthState.Degraded;
            signInProven |= result.Health == ProviderHealthState.Healthy &&
                CanProveAccountAuthentication(ProviderRuntimeStatusKey.CreateManaged(normalized, result.Capability, providerAccountId));
        }

        return new(attempted && healthy, statuses, signInProven);
    }

    /// <summary>How long one source or account check may take in all; its capabilities are probed in parallel.</summary>
    internal TimeSpan ConnectionCheckBudget { get; set; } = TimeSpan.FromSeconds(30);

    private async Task<ProviderRuntimeStatus> TestWithinBudgetAsync(string provider, string capability, Guid providerAccountId,
        IReadOnlyDictionary<string, string> accountSecrets, long? accountRevision, CancellationToken caller, CancellationToken budget)
    {
        var baseline = GetManagedStatus(provider, capability, providerAccountId, accountSecrets, accountRevision);
        if (!baseline.IsSupported || !baseline.IsEnabled ||
            baseline.Configuration == ProviderConfigurationState.NeedsConfiguration)
            return baseline;
        var startedAt = _clock.UtcNow;
        // Start the probe off this thread so a probe that blocks before its first await still runs beside the others.
        var probe = Task.Run(() => TestManagedProviderCapabilityAsync(
            provider, capability, providerAccountId, accountSecrets, budget, accountRevision), CancellationToken.None);
        try
        {
            return await probe.WaitAsync(budget);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested && budget.IsCancellationRequested)
        {
            // The probe may still finish later and record its own result; nothing waits for it.
            _ = probe.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            var key = ProviderRuntimeStatusKey.CreateManaged(provider, capability, providerAccountId);
            var latency = (long)Math.Max(0, (_clock.UtcNow - startedAt).TotalMilliseconds);
            var result = baseline with
            {
                Health = ProviderHealthState.Degraded,
                TestedAt = _clock.UtcNow,
                LatencyMilliseconds = latency,
                ReasonCode = "timeout",
                CircuitOpen = false
            };
            _health.Record(key, accountRevision, false, latency, result.ReasonCode);
            if (_recordedChecks.ContainsKey(key)) RestoreCheckResult(key, accountRevision, result);
            _logger.LogWarning("Provider capability probe timed out: {Provider}/{Capability}", key.Provider, key.Capability);
            return WithSignInStatus(key, accountRevision, result);
        }
    }

    private ProviderRuntimeStatus BuildBaselineStatus(ProviderRuntimeStatusKey key)
    {
        var isSupported = IsCapabilitySupported(key.Provider, key.Capability);
        var isEnabled = isSupported && !GetDisabledProviders().Contains(key.Provider);
        var (configuration, reasonCode) = GetConfigurationState(key);

        if (!isSupported)
        {
            configuration = ProviderConfigurationState.NeedsConfiguration;
            reasonCode = "unsupported_capability";
        }
        else if (!isEnabled)
        {
            reasonCode = "disabled";
        }

        return new ProviderRuntimeStatus
        {
            Provider = key.Provider,
            Capability = key.Capability,
            IsSupported = isSupported,
            IsEnabled = isEnabled,
            Configuration = configuration,
            Health = ProviderHealthState.Unknown,
            TestedAt = null,
            LatencyMilliseconds = null,
            ReasonCode = reasonCode
        };
    }

    private (ProviderConfigurationState State, string? ReasonCode) GetConfigurationState(
        ProviderRuntimeStatusKey key)
    {
        var provider = key.Provider;
        var capability = key.Capability;
        if (TryGetExtensionCapability(provider, capability, out var extensionCapability))
        {
            return extensionCapability!.AccountRequirement == ProviderAccountRequirement.Required &&
                   !key.ProviderAccountId.HasValue
                ? (ProviderConfigurationState.NeedsConfiguration, "provider_account_required")
                : (key.ProviderAccountId.HasValue
                    ? ProviderConfigurationState.Configured
                    : ProviderConfigurationState.NotRequired, null);
        }

        return (provider, capability) switch
        {
            ("listenbrainz", ProviderCapabilities.Playlist) =>
                (ProviderConfigurationState.NotRequired, null),
            (ProviderIds.AppleMusicKit, ProviderCapabilities.Metadata or ProviderCapabilities.Playlist) =>
                (ProviderConfigurationState.NotRequired, null),
            (ProviderIds.AppleMusicKit, ProviderCapabilities.Streaming or ProviderCapabilities.Download or ProviderCapabilities.Lyrics) =>
                ProviderAccountSecretValues.IsConfigured(_appleMusicSettings.BaseUrl)
                    ? (ProviderConfigurationState.Configured, null)
                    : (ProviderConfigurationState.NeedsConfiguration, "missing_sidecar_url"),

            ("deezer", ProviderCapabilities.Metadata) =>
                (ProviderConfigurationState.NotRequired, null),
            ("deezer", ProviderCapabilities.Playlist or ProviderCapabilities.Streaming or ProviderCapabilities.Download) =>
                ProviderAccountSecretValues.IsConfigured(_deezerSettings.Arl)
                    ? (ProviderConfigurationState.Configured, null)
                    : (ProviderConfigurationState.NeedsConfiguration, "missing_deezer_arl"),

            ("qobuz", ProviderCapabilities.Metadata or ProviderCapabilities.Playlist or ProviderCapabilities.Streaming or ProviderCapabilities.Download) =>
                (ProviderConfigurationState.NeedsConfiguration, "missing_qobuz_account"),

            ("tidal", ProviderCapabilities.Metadata or ProviderCapabilities.Streaming) =>
                (ProviderConfigurationState.NeedsConfiguration, "missing_tidal_account"),

            ("spotify", ProviderCapabilities.Playlist or ProviderCapabilities.Lyrics) =>
                ProviderAccountSecretValues.IsConfigured(_spotifySettings.SessionCookie)
                    ? (ProviderConfigurationState.Configured, null)
                    : (ProviderConfigurationState.NeedsConfiguration, "missing_spotify_session"),

            ("lrcred" or "amll" or "zarzlrc" or "paxsenix" or "neteaselyrics" or "qqlyrics" or "kugoulyrics" or "lrcmux" or "unison" or "genius" or "lrclib" or "lyricsplus" or "musixmatch", ProviderCapabilities.Lyrics) =>
                (ProviderConfigurationState.NotRequired, null),

            _ => (ProviderConfigurationState.NeedsConfiguration, "unsupported_capability")
        };
    }

    private bool CanRunWithoutAccount(string provider, string capability)
    {
        var normalizedProvider = Normalize(provider);
        var normalizedCapability = Normalize(capability);
        return RuntimeCapabilities().Any(item =>
            item.Provider == normalizedProvider &&
            item.Capability == normalizedCapability &&
            item.AccountRequirement != ProviderAccountRequirement.Required);
    }

    private void RequireAccountFreeCapability(string provider, string capability)
    {
        if (!CanRunWithoutAccount(provider, capability))
        {
            throw new InvalidOperationException(
                $"Provider capability '{Normalize(provider)}/{Normalize(capability)}' requires an explicit provider account.");
        }
    }

    private ProviderRuntimeStatus ApplyManagedAccountConfiguration(
        ProviderRuntimeStatus baseline,
        IReadOnlyDictionary<string, string> secrets)
    {
        if (ProviderRegistry?.TryGet(baseline.Provider, out var descriptor) == true &&
            descriptor!.Origin == ProviderOrigin.Extension)
        {
            var required = descriptor.Settings
                .Where(setting => setting.Required && setting.DefaultJson == null)
                .Select(setting => ProviderAccountSecretValues.Name(setting.Key))
                .ToArray();
            var extensionConfigured = required.All(secrets.ContainsKey);
            return extensionConfigured
                ? baseline with { Configuration = ProviderConfigurationState.Configured, ReasonCode = null }
                : baseline with
                {
                    Configuration = ProviderConfigurationState.NeedsConfiguration,
                    ReasonCode = "missing_provider_account_secret"
                };
        }

        bool? configured = (baseline.Provider, baseline.Capability) switch
        {
            ("musixmatch", ProviderCapabilities.Lyrics) => ProviderAccountSecretValues.IsConfigured(ProviderAccountSecretValues.Find(secrets, "usertoken")),
            ("spicylyrics", ProviderCapabilities.Lyrics) => ProviderAccountSecretValues.IsConfigured(ProviderAccountSecretValues.Find(secrets, "apikey")),
            (ProviderIds.AppleMusicKit, _) => ProviderAccountSecretValues.IsConfigured(ProviderAccountSecretValues.Find(secrets, "musicusertoken", "mediausertoken")) &&
                (baseline.Capability is ProviderCapabilities.Metadata or ProviderCapabilities.Playlist || ProviderAccountSecretValues.IsConfigured(_appleMusicSettings.BaseUrl)),
            ("spotify", ProviderCapabilities.Playlist or ProviderCapabilities.Lyrics) =>
                ProviderAccountSecretValues.IsConfigured(ProviderAccountSecretValues.Find(secrets, "sessioncookie", "spdc", "cookie")),
            ("deezer", ProviderCapabilities.Playlist or ProviderCapabilities.Streaming or ProviderCapabilities.Download) =>
                ProviderAccountSecretValues.IsConfigured(ProviderAccountSecretValues.Find(secrets, "arl")),
            ("qobuz", ProviderCapabilities.Metadata or ProviderCapabilities.Playlist or ProviderCapabilities.Streaming or ProviderCapabilities.Download) =>
                ProviderAccountSecretValues.IsConfigured(ProviderAccountSecretValues.Find(secrets, "userauthtoken", "token")) &&
                ProviderAccountSecretValues.IsConfigured(ProviderAccountSecretValues.Find(secrets, "userid")),
            ("tidal", ProviderCapabilities.Metadata or ProviderCapabilities.Streaming) =>
                ProviderAccountSecretValues.IsConfigured(ProviderAccountSecretValues.Find(secrets, "refreshtoken")),
            ("lastfm", ProviderCapabilities.Scrobbling) =>
                ProviderAccountSecretValues.IsConfigured(ProviderAccountSecretValues.Find(secrets, "apikey")) &&
                ProviderAccountSecretValues.IsConfigured(ProviderAccountSecretValues.Find(secrets, "sharedsecret")) &&
                ProviderAccountSecretValues.IsConfigured(ProviderAccountSecretValues.Find(secrets, "sessionkey")),
            ("listenbrainz", ProviderCapabilities.Playlist) =>
                ProviderAccountSecretValues.IsConfigured(ProviderAccountSecretValues.Find(secrets, "token")) && HasListeningEndpoint(baseline.Provider, secrets),
            ("listenbrainz" or "multi-scrobbler" or "koito", ProviderCapabilities.Scrobbling) =>
                ProviderAccountSecretValues.IsConfigured(ProviderAccountSecretValues.Find(secrets, "token", "usertoken")) && HasListeningEndpoint(baseline.Provider, secrets),
            _ => null
        };

        if (!configured.HasValue)
        {
            return baseline;
        }

        return configured.Value
            ? baseline with
            {
                Configuration = ProviderConfigurationState.Configured,
                ReasonCode = null
            }
            : baseline with
            {
                Configuration = ProviderConfigurationState.NeedsConfiguration,
                ReasonCode = "missing_provider_account_secret"
            };
    }

    public void RecordTryResult(string provider, string capability, Guid? accountId, long? revision,
        bool succeeded, long elapsedMilliseconds, string? reasonCode)
    {
        if (!IsCapabilitySupported(Normalize(provider), Normalize(capability))) return;
        reasonCode = NormalizeTryReason(reasonCode);
        var neutral = ProviderRuntimeStatus.IsNeutralReason(reasonCode);
        if (!succeeded && reasonCode is "not-found" or "incompatible-media" or "not-supported" or
            "canceled" or "busy" or "temporary-storage-full" or "invalid-input" or "needs-artist") return;
        var key = accountId.HasValue ? ProviderRuntimeStatusKey.CreateManaged(provider, capability, accountId.Value) :
            ProviderRuntimeStatusKey.CreateAccountFree(provider, capability);
        _health.Record(key, revision, succeeded, elapsedMilliseconds, reasonCode, recordAttempt: true);
        if (!neutral && _recordedChecks.ContainsKey(key))
            RestoreCheckResult(key, revision, BuildBaselineStatus(key) with
            {
                Health = succeeded ? ProviderHealthState.Healthy : ProviderHealthState.Degraded,
                TestedAt = _health.GetForDisplay(key, revision)?.ObservedAt ?? _clock.UtcNow,
                LatencyMilliseconds = elapsedMilliseconds,
                ReasonCode = reasonCode
            }, recordMediaEvidence: false);
    }

    private static string? NormalizeTryReason(string? reason) =>
        new string((reason ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray()) switch
        {
            "" => null,
            "notfound" or "noresults" => "not-found",
            "incompatiblemedia" => "incompatible-media",
            "notsupported" => "not-supported",
            "canceled" or "cancelled" => "canceled",
            "busy" => "busy",
            "temporarystoragefull" => "temporary-storage-full",
            "invalidinput" => "invalid-input",
            "needsartist" => "needs-artist",
            "transientfailure" => "transient-failure",
            "permanentfailure" => "permanent-failure",
            "timeout" => "timeout",
            "blockedbychallenge" => "blocked-by-challenge",
            "lyricsupstreambusyortimedout" => "lyrics-upstream-busy-or-timed-out",
            "unauthorized" or "providerunauthorized" => "unauthorized",
            "accountneedsreauthentication" => "account-needs-reauthentication",
            "accountneedsconfiguration" => "account-needs-configuration",
            "ratelimited" => "rate-limited",
            "providercontractchanged" => "provider-contract-changed",
            "browsercheckrequired" => allstarr.Core.Capabilities.ProviderError.BrowserCheckRequiredCode,
            "capabilityunavailable" => "capability-unavailable",
            "applewebtokenunavailable" => "apple-web-token-unavailable",
            "unreachable" => "unreachable",
            "downloadnotverified" => "download-not-verified",
            "probenotavailable" => "probe_not_available",
            "sampleunavailable" => "sample-unavailable",
            "playlistsampleunavailable" => "playlist-sample-unavailable",
            "probelimitexceeded" => "probe-limit-exceeded",
            "serviceunavailable" => "service_unavailable",
            _ => "probe_failed"
        };

    private bool IsCapabilitySupported(string provider, string capability)
    {
        if (TryGetExtensionCapability(provider, capability, out var extensionCapability))
            return extensionCapability!.HasUsableImplementation;
        if (!BuiltInCapabilities.Contains((provider, capability))) return false;
        return provider != ProviderIds.AppleMusicKit ||
            capability is not (ProviderCapabilities.Streaming or ProviderCapabilities.Download or ProviderCapabilities.Lyrics) ||
            AppleDownloadSnapshot?.Capability(capability).State != AppleDownloadCapabilityState.Unsupported;
    }

    private bool HasProbe(string provider, string capability)
    {
        if (TryGetExtensionCapability(provider, capability, out var extensionCapability))
        {
            if (!extensionCapability!.HasUsableImplementation) return false;
            var descriptor = ProviderRegistry!.GetRequired(provider);
            var kind = extensionCapability.Capability;
            if (descriptor.HealthProbe && descriptor.Capabilities.Any(item => item.Capability == ProviderCapabilityKind.Health &&
                item.Hooks.Contains("probe" + kind))) return true;
            return kind switch
            {
                ProviderCapabilityKind.Metadata => extensionCapability.Hooks.Contains("searchTracks"),
                ProviderCapabilityKind.Playlist => extensionCapability.Hooks.Contains("getUserPlaylists"),
                ProviderCapabilityKind.Streaming => extensionCapability.Hooks.Contains("getStreamLease"),
                ProviderCapabilityKind.Download => extensionCapability.Hooks.Contains("checkAvailability"),
                ProviderCapabilityKind.Lyrics => extensionCapability.Hooks.Contains("fetchLyrics"),
                _ => false
            };
        }
        return BuiltInCapabilities.Contains((provider, capability)) &&
            (provider, capability) is not ("listenbrainz", ProviderCapabilities.Playlist);
    }

    private IReadOnlyList<(string Provider, string Capability, ProviderAccountRequirement AccountRequirement)> RuntimeCapabilities()
    {
        var extensions = ProviderRegistry?.Providers
            .Where(provider => provider.Origin == ProviderOrigin.Extension || provider.HealthProbe)
            .SelectMany(provider => provider.Capabilities
                .Where(capability => capability.Capability != ProviderCapabilityKind.Health)
                .Select(capability => (
                    Provider: provider.Id,
                    Capability: capability.Capability.ToString().ToLowerInvariant(),
                    AccountRequirement: capability.AccountRequirement))) ?? [];
        return KnownCapabilities
            .Concat(extensions)
            .DistinctBy(item => (item.Provider, item.Capability))
            .ToArray();
    }

    private bool TryGetExtensionCapability(
        string provider,
        string capability,
        out ProviderCapabilityDescriptor? descriptor)
    {
        descriptor = null;
        if (ProviderRegistry?.TryGet(provider, out var providerDescriptor) != true ||
            providerDescriptor!.Origin != ProviderOrigin.Extension && !providerDescriptor.HealthProbe ||
            !Enum.TryParse<ProviderCapabilityKind>(capability, true, out var kind))
            return false;
        descriptor = providerDescriptor.Capabilities.SingleOrDefault(item => item.Capability == kind);
        return descriptor != null;
    }

    private IProviderRegistry? ProviderRegistry =>
        _services?.GetService<IProviderRegistry>();

    private static bool HasListeningEndpoint(string provider, IReadOnlyDictionary<string, string>? secrets)
    {
        try { ListenBrainzServiceEndpoint.FromSecret(secrets, provider); return true; }
        catch (InvalidOperationException) { return false; }
    }

    // Downloads from an account that delivers less than it is set to are refused, whatever its sign-in says.
    private async Task<bool> DownloadsStoppedAsync(ProviderRuntimeStatusKey key, long? revision, CancellationToken cancellationToken) =>
        _services?.GetService<allstarr.Core.Downloads.IProviderDownloadGuards>() is { } guards &&
        await guards.FindAsync(key.Provider, key.ProviderAccountId, revision, cancellationToken) != null;

    private HashSet<string> GetDisabledProviders() =>
        (_configuration["MULTI_PROVIDER_DISABLED_PROVIDERS"] ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Normalize)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static bool BaselineReasonTakesPrecedence(ProviderRuntimeStatus baseline) =>
        !baseline.IsSupported ||
        !baseline.IsEnabled ||
        baseline.Configuration == ProviderConfigurationState.NeedsConfiguration;

    private static string Normalize(string value) => ProviderIds.Canonical(value);
}
