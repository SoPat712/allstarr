using allstarr.Core.Storage;

namespace allstarr.Core.Jobs;

/// <summary>
/// Work a shared public service (MusicBrainz, Last.fm) turned away because it was busy waits and asks again, without
/// spending the job's attempts or deferrals. After <see cref="LongOutage"/> it goes back to ordinary retries, so a
/// source that has really stopped answering shows up in Activity.
/// </summary>
public static class BusySourceWait
{
    /// <summary>The job's code while it waits for a busy service; activity treats it as waiting, not failing.</summary>
    public const string Code = "source_busy_waiting";
    public static readonly TimeSpan LongOutage = TimeSpan.FromDays(1);
    public static readonly TimeSpan FirstWait = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan LongestWait = TimeSpan.FromHours(1);

    /// <summary>
    /// A wait of at least what the service asked for, growing from a minute to an hour with each try, or a retry once the
    /// job has waited longer than <see cref="LongOutage"/>.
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
