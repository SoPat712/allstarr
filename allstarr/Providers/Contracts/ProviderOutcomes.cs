namespace allstarr.Providers.Contracts;

public enum ProviderErrorKind
{
    NotFound,
    NotSupported,
    CapabilityUnavailable,
    AccountNeedsConfiguration,
    AccountNeedsReauthentication,
    Unauthorized,
    Forbidden,
    RateLimited,
    IncompatibleMedia,
    TransientFailure,
    PermanentFailure,
    Canceled
}

/// <summary>
/// A provider failure classification whose code and message are chosen entirely by the host.
/// Provider-authored bodies or diagnostic text have no field in this outcome.
/// </summary>
public sealed record ProviderError
{
    public ProviderError(
        ProviderErrorKind kind,
        TimeSpan? retryAfter = null)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        if (retryAfter < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(retryAfter));
        }

        if (kind == ProviderErrorKind.RateLimited && retryAfter == null)
        {
            throw new ArgumentException("Rate-limited outcomes require retry timing.", nameof(retryAfter));
        }

        Kind = kind;
        Code = CodeFor(kind);
        SafeMessage = MessageFor(kind);
        RetryAfter = retryAfter;
    }

    public ProviderErrorKind Kind { get; }

    public string Code { get; }

    public bool IsTrackScoped => Code == "track-unavailable";

    public static ProviderError TrackUnavailable(ProviderErrorKind kind = ProviderErrorKind.NotFound) =>
        new(kind, "track-unavailable", "This track is unavailable from this source.", TimeSpan.FromSeconds(30));

    public string SafeMessage { get; }

    public TimeSpan? RetryAfter { get; }

    public static ProviderError LastFmNotConnected() => new(ProviderErrorKind.AccountNeedsConfiguration,
        "lastfm-not-connected", "Connect your own Last.fm account to read these tracks.");

    public static ProviderError LastFmApiKeyRequired() => new(ProviderErrorKind.AccountNeedsConfiguration,
        "lastfm-api-key-required", "Needs Last.fm API key.");

    public static ProviderError LastFmPrivateProfile() => new(ProviderErrorKind.Forbidden,
        "lastfm-private-profile", "Your Last.fm profile does not allow these tracks to be read.");

    public const string LastFmProRequiredCode = "lastfm-pro-required";

    public static ProviderError LastFmProRequired() => new(ProviderErrorKind.Forbidden, LastFmProRequiredCode,
        "Since 1 December 2026 Last.fm answers reads only for API keys whose owner has Last.fm Pro. " +
        "Scrobbling is not affected; similar songs and tags come from the other sources until then.");

    public static ProviderError AppleDownloadGatewayUpdateRequired() => new(
        ProviderErrorKind.CapabilityUnavailable,
        "apple-download-gateway-update-required",
        "Apple download gateway needs an update.");

    public static ProviderError AppleDownloadSignInRequired() => new(
        ProviderErrorKind.AccountNeedsReauthentication,
        "apple-download-sign-in-required",
        "Apple download needs sign-in.");

    public static ProviderError AppleWebTokenUnavailable() => new(
        ProviderErrorKind.CapabilityUnavailable,
        "apple-web-token-unavailable",
        "Apple's web-player token could not be fetched. Retry the Apple account test later.");

    public static ProviderError LocalCapacity() => new(ProviderErrorKind.CapabilityUnavailable,
        "local-capacity-unavailable", "Allstarr is at capacity. Try again shortly.", TimeSpan.FromSeconds(5));

    public static ProviderError ServiceUnavailable() => new(
        ProviderErrorKind.TransientFailure,
        "service_unavailable",
        "The service's download server is unavailable.");

    public static ProviderError DownloadContainerConversionFailed() => new(
        ProviderErrorKind.IncompatibleMedia,
        "container-conversion-failed",
        "The downloaded audio could not be copied to its native container.");

    public static ProviderError DownloadMediaToolsUnavailable() => new(
        ProviderErrorKind.CapabilityUnavailable,
        "media-tools-unavailable",
        "Download processing requires ffmpeg and ffprobe on the server.");

    public const string VerificationRequiredCode = "verification-required";

    // The source's sign-in (its signed session) has to be verified again before it plays or downloads any song, so the
    // source is paused, not the song. The sign-in helper usually verifies it within a minute and its check then ends the
    // pause; without the helper it waits for an administrator, and the source is asked again after this wait.
    internal static readonly TimeSpan VerificationRetryAfter = TimeSpan.FromMinutes(5);

    public static ProviderError DownloadVerificationRequired() => new(
        ProviderErrorKind.CapabilityUnavailable,
        VerificationRequiredCode,
        "The download service requires verification.",
        VerificationRetryAfter);

    public static ProviderError BlockedByChallenge() => new(
        ProviderErrorKind.CapabilityUnavailable,
        "blocked-by-challenge",
        "This source is behind a Cloudflare check. Add a FlareSolverr or Byparr address under Settings → Advanced → Challenge solver URL to use it.");

    public static ProviderError LyricsUpstreamBusyOrTimedOut() => new(
        ProviderErrorKind.TransientFailure,
        "lyrics-upstream-busy-or-timed-out",
        "The lyrics upstream is busy or timed out. Try another lyrics source.");

    public static ProviderError LyricsArtistRequired() => new(
        ProviderErrorKind.PermanentFailure,
        "needs_artist",
        "This source needs the artist too");

    // A paid account that dropped to a free tier or a lower plan: downloads from it stop instead of saving worse files.
    public const string AccountPreviewsOnlyCode = "account-previews-only";
    public const string AccountLowerQualityCode = "account-lower-quality";

    public static ProviderError AccountPreviewsOnly() => new(ProviderErrorKind.Forbidden, AccountPreviewsOnlyCode,
        "The service now sends only short previews for this account; its subscription may have ended.");

    public static ProviderError AccountLowerQuality() => new(ProviderErrorKind.Forbidden, AccountLowerQualityCode,
        "The service now sends this account lower quality than it is set to; its subscription may have changed.");

    public bool IsAccountDowngrade => Code is AccountPreviewsOnlyCode or AccountLowerQualityCode;

    // A song whose sources are all off, missing an account or unwell for this listener: nothing refuses them the song.
    public static ProviderError NoPlayableSource() => new(ProviderErrorKind.CapabilityUnavailable,
        "no-playable-source", "No source can play this song right now.");

    public static ProviderError AudioProfileUnavailable() => new(ProviderErrorKind.NotSupported,
        "audio-profile-unavailable", "No source can satisfy this audio profile.");

    public static ProviderError StreamRangeUnavailable() => new(
        ProviderErrorKind.NotSupported,
        "stream-range-unavailable",
        "The requested byte range is outside the available audio file.");

    public const string StreamFileChangedCode = "stream-file-changed";

    // The rest of a song can only come from the file its start came from. When that source is gone and every other has a
    // different file, the app has to start the song again.
    public static ProviderError StreamFileChanged(TimeSpan retryAfter) => new(
        ProviderErrorKind.TransientFailure,
        StreamFileChangedCode,
        "The rest of this file is no longer available. Start the song again.",
        retryAfter);

    public static ProviderError CompatibilityContractChanged() => new(
        ProviderErrorKind.CapabilityUnavailable,
        "provider-contract-changed",
        "The provider API compatibility contract changed. Update Allstarr before retrying this source.");

    public const string BrowserCheckRequiredCode = "browser-check-required";

    // A source that needs no account but asks for a check in a web browser. Only the sign-in helper can pass it, so asking
    // the source again changes nothing and there is no sign-in to repair.
    public static ProviderError BrowserCheckRequired() => new(
        ProviderErrorKind.CapabilityUnavailable,
        BrowserCheckRequiredCode,
        "This source asks for a check in a web browser before it plays songs. Allstarr's sign-in helper does that when it's running, so try again in a few minutes.");

    /// <summary>The same failure, saying when to ask again.</summary>
    internal ProviderError RetryingAfter(TimeSpan wait) => new(Kind, Code, SafeMessage, wait < TimeSpan.Zero ? TimeSpan.Zero : wait);

    /// <summary>The source changed in a way only an Allstarr update or the source itself can fix.</summary>
    public bool IsSourceContractProblem => Code is "provider-contract-changed" or BrowserCheckRequiredCode;

    private ProviderError(
        ProviderErrorKind kind,
        string code,
        string safeMessage,
        TimeSpan? retryAfter = null)
    {
        Kind = kind;
        Code = code;
        SafeMessage = safeMessage;
        RetryAfter = retryAfter;
    }

    private static string CodeFor(ProviderErrorKind kind) => kind switch
    {
        ProviderErrorKind.NotFound => "not-found",
        ProviderErrorKind.NotSupported => "not-supported",
        ProviderErrorKind.CapabilityUnavailable => "capability-unavailable",
        ProviderErrorKind.AccountNeedsConfiguration => "account-needs-configuration",
        ProviderErrorKind.AccountNeedsReauthentication => "account-needs-reauthentication",
        ProviderErrorKind.Unauthorized => "unauthorized",
        ProviderErrorKind.Forbidden => "forbidden",
        ProviderErrorKind.RateLimited => "rate-limited",
        ProviderErrorKind.IncompatibleMedia => "incompatible-media",
        ProviderErrorKind.TransientFailure => "transient-failure",
        ProviderErrorKind.PermanentFailure => "permanent-failure",
        ProviderErrorKind.Canceled => "canceled",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static string MessageFor(ProviderErrorKind kind) => kind switch
    {
        ProviderErrorKind.NotFound => "The requested provider resource was not found.",
        ProviderErrorKind.NotSupported => "The provider does not support this operation.",
        ProviderErrorKind.CapabilityUnavailable => "The provider capability is currently unavailable.",
        ProviderErrorKind.AccountNeedsConfiguration => "The selected provider account needs configuration.",
        ProviderErrorKind.AccountNeedsReauthentication => "This account's sign-in has ended. Sign in again under Sources → Accounts.",
        ProviderErrorKind.Unauthorized => "The provider rejected the selected account credentials.",
        ProviderErrorKind.Forbidden => "The service refused this request.",
        ProviderErrorKind.RateLimited => "The provider rate limit was reached.",
        ProviderErrorKind.IncompatibleMedia => "The provider media is incompatible with the request policy.",
        ProviderErrorKind.TransientFailure => "The provider operation failed temporarily.",
        ProviderErrorKind.PermanentFailure => "The provider operation failed permanently.",
        ProviderErrorKind.Canceled => "The provider operation was canceled.",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}

public sealed record ProviderOutcome<T>
{
    private ProviderOutcome(T? value, ProviderError? error)
    {
        Value = value;
        Error = error;
    }

    public bool IsSuccess => Error == null;

    public T? Value { get; }

    public ProviderError? Error { get; }

    public static ProviderOutcome<T> Success(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new ProviderOutcome<T>(value, null);
    }

    public static ProviderOutcome<T> Failure(ProviderError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new ProviderOutcome<T>(default, error);
    }

    public T RequireValue() => IsSuccess
        ? Value!
        : throw new InvalidOperationException(
            $"Provider outcome is not successful ({Error!.Kind}:{Error.Code}).");
}

public readonly record struct ProviderUnit
{
    public static ProviderUnit Value { get; } = new();
}

public sealed class ProviderTrackUnavailableException(System.Net.HttpStatusCode status)
    : HttpRequestException("This track is unavailable from this source.", null, status);

/// <summary>A service answered that the account no longer gets what it pays for; carries the host's own error.</summary>
public sealed class ProviderAccountDowngradedException(ProviderError error)
    : HttpRequestException(error.SafeMessage, null, System.Net.HttpStatusCode.PaymentRequired)
{
    public ProviderError Error { get; } = error;
}
