using System.Globalization;
using allstarr.Core.Capabilities;
using allstarr.Core.Playback;

namespace allstarr.Core.ClientApiV2;

/// <summary>
/// What a media-server play tried, as apps read it: from the playback status, and in the body of a stream that no
/// source could serve. Each source carries its stable id, the name apps show and a fixed outcome word, never a
/// service's own text.
/// </summary>
public static class V2PlaybackAttempts
{
    public const string Played = "played";
    public const string Failed = "failed";

    public static IReadOnlyList<V2PlaybackAttempt>? Project(IReadOnlyList<PlaybackSourceAttempt>? attempts, IProviderRegistry? registry) =>
        attempts is not { Count: > 0 } ? null : attempts.Select(attempt => new V2PlaybackAttempt(attempt.Provider,
            registry != null && registry.TryGet(attempt.Provider, out var descriptor) && descriptor != null ? descriptor.DisplayName : attempt.Provider,
            attempt.Outcome, attempt.RetryAfterSeconds, attempt.At)).ToArray();

    /// <summary>
    /// The body for a media-server stream answered with <paramref name="status"/>. A server error on a play gets the
    /// play's status object with the error added, the X-Allstarr-Playback-Request id to read it again, and Retry-After
    /// set to the soonest wait when every source tried said when (or <paramref name="fallbackRetryAfter"/>).
    /// Anything else keeps the plain error body.
    /// </summary>
    public static object ErrorBody(HttpContext http, int status, string error, string? code = null, int? fallbackRetryAfter = null)
    {
        if (status < 500 || PlaybackStartTimings.Current is not { Enabled: true } timing)
            return code == null ? new { error } : new { error, code };
        var clock = http.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        var attempts = timing.Attempts;
        var retry = PlaybackAttemptOutcome.SoonestRetry(attempts, clock.GetUtcNow());
        var id = timing.Id.ToString("N");
        http.Response.Headers["X-Allstarr-Playback-Request"] = id;
        if ((retry is { } soonest ? Math.Max(1, soonest) : fallbackRetryAfter) is { } wait)
            http.Response.Headers.RetryAfter = wait.ToString(CultureInfo.InvariantCulture);
        return new V2PlaybackStatus(id, null, null)
        {
            Outcome = Failed,
            RetryAfterSeconds = retry,
            Attempts = Project(attempts, http.RequestServices.GetService<IProviderRegistry>()) ?? [],
            Error = error,
            Code = code
        };
    }
}
