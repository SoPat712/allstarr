using allstarr.Core.Storage;

namespace allstarr.Core.Jobs;

/// <summary>
/// Background work that a shared public service (MusicBrainz, Last.fm) turned away because it was busy or could not
/// be reached waits and asks again later, instead of failing.
/// </summary>
/// <remarks>
/// MusicBrainz is shared by everyone, allows about one request a second from each address and answers 503 when it is
/// overloaded, so a busy answer is ordinary, above all while a new install looks up its whole library. Such a wait
/// spends neither the job's attempts nor its deferrals, and activity shows it as waiting, not as a problem.
/// <para>
/// Outages of these services usually pass within minutes, or a few hours for maintenance. Only when a job has been
/// waiting for <see cref="LongOutage"/> (a day) does it go back to ordinary retries, which spend attempts and show in
/// activity: long enough that a busy evening or a maintenance window never reaches anyone, short enough that a source
/// that has really stopped answering (a blocked address, a wrong mirror) is visible the next day.
/// </para>
/// </remarks>
public static class BusySourceWait
{
    /// <summary>The job's code while it waits for a busy service; activity treats it as waiting, not failing.</summary>
    public const string Code = "source_busy_waiting";
    public static readonly TimeSpan LongOutage = TimeSpan.FromDays(1);
    public static readonly TimeSpan FirstWait = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan LongestWait = TimeSpan.FromHours(1);

    /// <summary>
    /// The completion for a job the named service turned away: a wait of at least what the service asked for, growing
    /// from a minute to an hour with each try, or a retry once the job has been waiting longer than a day.
    /// </summary>
    public static DurableJobCompletion Complete(DurableJobClaim claim, DateTimeOffset now, string source, string code,
        string message, TimeSpan? retryAfter)
    {
        var wait = Backoff(claim.AttemptNumber);
        if (retryAfter > wait) wait = retryAfter.Value;
        if (now - (claim.FirstStartedAt ?? now) >= LongOutage)
            return DurableJobCompletion.Retry(code,
                $"{source} has been busy or unreachable for more than a day. Allstarr will try again later.", wait);
        return DurableJobCompletion.WaitUntil(Code, message, now + wait);
    }

    /// <summary>A job that is waiting for a busy service, which is no one's problem yet.</summary>
    public static bool IsWaiting(DurableJobRecord job) =>
        job.State == DurableJobState.RetryScheduled &&
        string.Equals(job.LastAttemptOutcome, "deferred", StringComparison.OrdinalIgnoreCase) &&
        job.LastErrorCode == Code;

    private static TimeSpan Backoff(int attempt)
    {
        var doublings = Math.Clamp(attempt - 1, 0, 10);
        var wait = FirstWait * Math.Pow(2, doublings);
        return wait > LongestWait ? LongestWait : wait;
    }
}
