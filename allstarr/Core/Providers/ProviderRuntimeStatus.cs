using allstarr.Providers.Contracts;

namespace allstarr.Core.Providers;

public enum ProviderConfigurationState
{
    NotRequired,
    NeedsConfiguration,
    Configured
}

public enum ProviderHealthState
{
    Unknown,
    Testing,
    Healthy,
    Degraded
}

public static class ProviderCapabilities
{
    public const string Metadata = "metadata";
    public const string Streaming = "streaming";
    public const string Download = "download";
    public const string Playlist = "playlist";
    public const string Lyrics = "lyrics";
    public const string Intelligence = "intelligence";
    public const string Scrobbling = "scrobbling";
}

public readonly record struct ProviderRuntimeStatusKey(
    string Provider,
    string Capability,
    Guid? ProviderAccountId)
{
    public static ProviderRuntimeStatusKey CreateAccountFree(
        string provider,
        string capability) => new(
            Normalize(provider),
            Normalize(capability),
            null);

    public static ProviderRuntimeStatusKey CreateManaged(
        string provider,
        string capability,
        Guid providerAccountId) => new(
            Normalize(provider),
            Normalize(capability),
            providerAccountId == Guid.Empty
                ? throw new ArgumentException("Provider account ID cannot be empty.", nameof(providerAccountId))
                : providerAccountId);

    private static string Normalize(string value) => ProviderIds.Canonical(value);
}

public sealed record ProviderRuntimeStatus
{
    public required string Provider { get; init; }

    public required string Capability { get; init; }

    public required bool IsSupported { get; init; }

    public required bool IsEnabled { get; init; }

    public required ProviderConfigurationState Configuration { get; init; }

    public required ProviderHealthState Health { get; init; }

    public DateTimeOffset? TestedAt { get; init; }

    public long? LatencyMilliseconds { get; init; }

    public string? ReasonCode { get; init; }

    public bool SignInExpired { get; init; }

    public DateTimeOffset? SignInCheckedAt { get; init; }

    public Guid? VerificationMeasurementId { get; init; }

    public string? VerificationMethod { get; init; }

    public static bool IsNeutralReason(string? reason) => reason is "local-capacity-unavailable" or "probe_not_available" or "download-not-verified" or "sample-unavailable" or
        "not-found" or "not_found" or "NotFound" or "metadata-not-found" or "playlist-not-found" or "playlist-empty" or
        "playlist-sample-unavailable" or "probe-limit-exceeded" or "http-404" or "http-410" or "incompatible-media" or "IncompatibleMedia" or
        ProviderCheckSignIn.ConnectionNotUsed or
        allstarr.Providers.Contracts.ProviderError.LastFmProRequiredCode ||
        reason?.Contains("has no song to test with", StringComparison.Ordinal) == true ||
        reason?.StartsWith("No verified catalog recordings", StringComparison.Ordinal) == true ||
        reason?.StartsWith("The provider could not resolve any of the sampled catalog recordings", StringComparison.Ordinal) == true;

    public bool HasCheckResult => IsSupported && IsEnabled && !IsNeutralReason(ReasonCode) &&
        Health is ProviderHealthState.Healthy or ProviderHealthState.Degraded;

    public bool CircuitOpen { get; init; }

    /// <summary>
    /// When the service rate-limited this capability: the time Allstarr uses it again, from the pause it is in. Never
    /// stored with a check result, since the pause lives only in memory.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTimeOffset? RetryAt { get; init; }

    // Readiness requires evidence; best-effort routing below also permits untested capabilities.
    public bool IsReady =>
        IsSupported &&
        IsEnabled &&
        Configuration != ProviderConfigurationState.NeedsConfiguration &&
        Health == ProviderHealthState.Healthy;

    public bool CanAttempt =>
        IsSupported &&
        IsEnabled &&
        Configuration != ProviderConfigurationState.NeedsConfiguration &&
        !CircuitOpen;
}
