using System.Diagnostics;
using Jint;

namespace allstarr.Providers.Extensions;

internal sealed class ExtensionInvocationBudget : IDisposable
{
    private static readonly AsyncLocal<ExtensionInvocationBudget?> Ambient = new();
    private readonly ExtensionInvocationBudget? prior = Ambient.Value;
    private readonly CancellationTokenSource cancellation;
    private readonly TimeProvider clock;
    private readonly long started;
    private readonly CancellationTokenSource timeout;
    private readonly TimeSpan duration;
    private readonly DateTimeOffset? resolutionDeadline;
    private readonly object phaseGate = new();
    private bool transferring;
    private readonly HashSet<string> failedFetches = new(StringComparer.Ordinal);
    private DateTimeOffset? refusedUntil;

    public static ExtensionInvocationBudget? Current => Ambient.Value;
    public CancellationToken Token => cancellation.Token;
    /// <summary>Whoever asked doesn't need the answer any more, while the call still had time.</summary>
    public bool StoppedByCaller => cancellation.IsCancellationRequested && !timeout.IsCancellationRequested;
    /// <summary>A request failed and wasn't answered when it was tried again.</summary>
    public bool FetchFailed => failedFetches.Count > 0;
    /// <summary>What is left of the pause the service's last answer asked for; null when that answer wasn't a refusal.</summary>
    public TimeSpan? Refusal => refusedUntil is { } until
        ? until - clock.GetUtcNow() is var left && left > TimeSpan.FromSeconds(1) ? left : TimeSpan.FromSeconds(1) : null;
    public bool IsDownload { get; }
    public bool IsHealthProbe { get; }
    private long FullRemainingMilliseconds => Math.Max(0, (long)(duration - clock.GetElapsedTime(started)).TotalMilliseconds);
    public long ResolutionRemainingMilliseconds => resolutionDeadline is { } deadline
        ? Math.Min(FullRemainingMilliseconds, Math.Max(0, (long)(deadline - clock.GetUtcNow()).TotalMilliseconds))
        : FullRemainingMilliseconds;
    public long RemainingMilliseconds
    {
        get { lock (phaseGate) return transferring ? FullRemainingMilliseconds : ResolutionRemainingMilliseconds; }
    }

    public ExtensionInvocationBudget(TimeSpan duration, CancellationToken token, TimeProvider clock, bool isDownload = false,
        DateTimeOffset? resolutionDeadline = null, bool isHealthProbe = false)
    {
        IsDownload = isDownload;
        IsHealthProbe = isHealthProbe;
        this.duration = duration;
        this.clock = clock;
        this.resolutionDeadline = resolutionDeadline;
        started = clock.GetTimestamp();
        timeout = new CancellationTokenSource(resolutionDeadline.HasValue
            ? TimeSpan.FromMilliseconds(ResolutionRemainingMilliseconds) : duration, clock);
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        Ambient.Value = this;
    }

    public Task DelayAsync(int milliseconds) => Task.Delay(TimeSpan.FromMilliseconds(milliseconds), clock, Token);

    public void RecordFetchFailure(string request) => failedFetches.Add(request);

    public void RecordFetch(string request) => failedFetches.Remove(request);

    public void RecordRefusal(TimeSpan wait) => refusedUntil = clock.GetUtcNow() + wait;

    public void RecordAnswer() => refusedUntil = null;

    /// <summary>Ends a call that would only sleep: the service asked for a pause that outlasts it.</summary>
    public void ThrowIfRefusedForTheRest()
    {
        if (Refusal is { } wait && wait.TotalMilliseconds > RemainingMilliseconds) throw new ExtensionRateLimitedException(wait);
    }

    public void Check()
    {
        if (RemainingMilliseconds <= 0) cancellation.Cancel();
        cancellation.Token.ThrowIfCancellationRequested();
    }

    public void AcceptMediaResponse(HttpResponseMessage response, string target)
    {
        if (!IsDownload || resolutionDeadline == null || !response.IsSuccessStatusCode) return;
        var mime = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        var audioTarget = Path.GetExtension(target).ToLowerInvariant() is
            ".audio" or ".flac" or ".mp3" or ".m4a" or ".aac" or ".ogg" or ".opus" or ".wav";
        if (mime?.StartsWith("audio/", StringComparison.Ordinal) != true &&
            !(audioTarget && mime is null or "application/octet-stream" or "application/ogg" or "video/mp2t" or "video/mp4")) return;
        lock (phaseGate)
        {
            Check();
            if (transferring) return;
            timeout.CancelAfter(TimeSpan.FromMilliseconds(FullRemainingMilliseconds));
            cancellation.Token.ThrowIfCancellationRequested();
            transferring = true;
        }
    }

    public void Dispose()
    {
        Ambient.Value = prior;
        cancellation.Dispose();
        timeout.Dispose();
    }

    internal sealed class ExecutionConstraint : Constraint
    {
        private readonly Stopwatch fallback = Stopwatch.StartNew();
        public override void Reset() => fallback.Restart();
        public override void Check()
        {
            if (Current is { } budget) budget.Check();
            else if (fallback.Elapsed > TimeSpan.FromSeconds(12)) throw new TimeoutException("Extension invocation timed out.");
        }
    }
}
