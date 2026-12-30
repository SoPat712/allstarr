namespace allstarr.Core.Operations;

public sealed record RecentLogLine(DateTimeOffset Timestamp, LogLevel Level, string Category, string? Template, string Line);

/// <summary>The last redacted log lines, kept in memory only, for the support bundle.</summary>
public sealed class RecentLogLines(int lineCapacity = 1000, int problemCapacity = 2000)
{
    public static RecentLogLines Shared { get; } = new();

    private readonly object _sync = new();
    private readonly Queue<RecentLogLine> _lines = new();
    // Warnings and errors are kept longer than ordinary lines so a burst of request logging cannot hide them.
    private readonly Queue<RecentLogLine> _problems = new();

    public void Add(RecentLogLine line)
    {
        lock (_sync)
        {
            Enqueue(_lines, line, lineCapacity);
            if (line.Level >= LogLevel.Warning)
                Enqueue(_problems, line with { Line = "" }, problemCapacity);
        }
    }

    public IReadOnlyList<RecentLogLine> Lines(int maximum)
    {
        lock (_sync) return _lines.Skip(Math.Max(0, _lines.Count - maximum)).ToArray();
    }

    public IReadOnlyList<RecentLogLine> Problems()
    {
        lock (_sync) return _problems.ToArray();
    }

    private static void Enqueue(Queue<RecentLogLine> queue, RecentLogLine line, int capacity)
    {
        queue.Enqueue(line);
        while (queue.Count > capacity) queue.Dequeue();
    }
}
