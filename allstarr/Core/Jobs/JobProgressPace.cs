namespace allstarr.Core.Jobs;

// A job that counts reports after every song, and each report is a row of its own: a playlist of a thousand songs wrote
// a thousand. Somebody watching sees one count a second. A new stage, the last of a count and everything that isn't a
// count go through at once.
internal sealed class JobProgressPace(TimeProvider time, Func<DurableJobProgressUpdate, CancellationToken, Task<bool>> report)
{
    private static readonly TimeSpan Between = TimeSpan.FromSeconds(1);
    private readonly Lock gate = new();
    private string? stage;
    private long reportedAt;
    private bool running = true;

    public async Task<bool> ReportAsync(DurableJobProgressUpdate update, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            // Only a count nobody would miss is left out. The answer says whether the job still runs, so it stays the last one given.
            if (stage == update.Stage && update.Completed is > 0 && update.Completed < update.Total && update.DeferralReason == null &&
                time.GetElapsedTime(reportedAt) < Between) return running;
            stage = update.Stage;
            reportedAt = time.GetTimestamp();
        }
        var still = await report(update, cancellationToken);
        lock (gate) running = still;
        return still;
    }
}
