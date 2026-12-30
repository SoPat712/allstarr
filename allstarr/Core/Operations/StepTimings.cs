using System.Diagnostics;

namespace allstarr.Core.Operations;

/// <summary>How long each named step of some work took, for one log line.</summary>
internal sealed class StepTimings
{
    private readonly List<(string Step, int Milliseconds)> _steps = [];
    private long _last = Stopwatch.GetTimestamp();

    public int TotalMilliseconds => _steps.Sum(item => item.Milliseconds);

    public void Mark(string step)
    {
        var now = Stopwatch.GetTimestamp();
        _steps.Add((step, (int)Stopwatch.GetElapsedTime(_last, now).TotalMilliseconds));
        _last = now;
    }

    public override string ToString() => string.Join(", ", _steps.Select(item => $"{item.Step} {item.Milliseconds} ms"));
}
