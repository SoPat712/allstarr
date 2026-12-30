using allstarr.Providers.Contracts;

namespace allstarr.Core.Playback;

/// <summary>
/// What one source did for a play that it did not serve: why it could not, or that it was skipped while paused. Only the
/// source id, a fixed outcome word and the wait the source asked for are kept: never a service's own text or addresses.
/// </summary>
public sealed record PlaybackSourceAttempt(string Provider, string Outcome, int? RetryAfterSeconds, DateTimeOffset At)
{
    public const int MaximumPerRequest = 16;

    /// <summary>How long the source took to answer this play, when it was asked (not for a source skipped while paused).</summary>
    public double? ElapsedMs { get; init; }

    /// <summary>When the source said it takes requests again, if it said.</summary>
    public DateTimeOffset? RetryAt => RetryAfterSeconds is { } seconds ? At.AddSeconds(seconds) : null;
}

public static class PlaybackAttemptOutcome
{
    public const string RateLimited = "rate-limited";
    public const string Blocked = "blocked";
    public const string NotFound = "not-found";
    public const string TimedOut = "timed-out";
    public const string Unavailable = "unavailable";
    /// <summary>The source sent a file that can't be played. Asking again gives the same one.</summary>
    public const string Unplayable = "unplayable";
    public const string Paused = "paused";
    /// <summary>The source served the start of the song and then stopped part way through.</summary>
    public const string Interrupted = "interrupted";

    /// <summary>
    /// The outcome word for a source's failure, or null when the failure says nothing about the source: the listener left,
    /// the server was at capacity, or the app can't take the format.
    /// </summary>
    public static string? Of(ProviderError error, bool timedOut = false)
    {
        if (error.Kind == ProviderErrorKind.Canceled || error.Code is LocalCapacityException.Code or "audio-profile-unavailable" or
            "stream-range-unavailable") return null;
        if (timedOut) return TimedOut;
        return error.Kind switch
        {
            ProviderErrorKind.RateLimited => RateLimited,
            ProviderErrorKind.NotFound => NotFound,
            ProviderErrorKind.IncompatibleMedia => Unplayable,
            ProviderErrorKind.Unauthorized or ProviderErrorKind.Forbidden or ProviderErrorKind.AccountNeedsReauthentication => Blocked,
            _ when error.Code is "blocked-by-challenge" or "verification-required" => Blocked,
            _ => Unavailable
        };
    }

    /// <summary>The wait a failure carries, in whole seconds, when waiting can help (never for a song a source lacks).</summary>
    public static int? RetryAfterSeconds(ProviderError error) =>
        error.Kind == ProviderErrorKind.NotFound ? null : Seconds(error.RetryAfter);

    public static int? Seconds(TimeSpan? wait) => wait is { } value && value > TimeSpan.Zero
        ? (int)Math.Min(int.MaxValue, Math.Ceiling(value.TotalSeconds)) : null;

    /// <summary>
    /// Seconds from <paramref name="now"/> until the soonest source that asked for a wait takes requests again, when every
    /// source tried asked for one; null when there were no attempts or any of them gave no wait.
    /// </summary>
    public static int? SoonestRetry(IReadOnlyList<PlaybackSourceAttempt>? attempts, DateTimeOffset now)
    {
        if (attempts is not { Count: > 0 } || attempts.Any(attempt => attempt.RetryAt == null)) return null;
        var soonest = attempts.Min(attempt => attempt.RetryAt!.Value);
        return soonest <= now ? 0 : (int)Math.Ceiling((soonest - now).TotalSeconds);
    }
}
