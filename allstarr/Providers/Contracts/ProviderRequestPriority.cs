namespace allstarr.Core.Capabilities;

/// <summary>
/// Whether somebody waits for the requests made in the calling flow. A source that spaces its requests lets the ones a
/// listener waits for go ahead of background work, which could otherwise keep its queue full for minutes. Only what an app
/// or the dashboard asked for counts, and only until it is answered: everything else is background work without saying so.
/// </summary>
public static class ProviderRequestPriority
{
    private static readonly AsyncLocal<Waiting?> Listener = new();

    public static bool IsBackground => Listener.Value is not { Over: false };

    /// <summary>Marks what the calling flow asks for as waited for, until disposed.</summary>
    public static IDisposable SomebodyWaits()
    {
        var waiting = new Waiting(Listener.Value);
        Listener.Value = waiting;
        return waiting;
    }

    /// <summary>Marks what the calling flow asks for as background work, until disposed.</summary>
    public static IDisposable BackgroundWork()
    {
        var pause = new Waiting(Listener.Value) { Over = true };
        Listener.Value = pause;
        return pause;
    }

    /// <summary>
    /// Work that is started apart from the request it is for, with none of its flow, stays waited for as long as that
    /// request is.
    /// </summary>
    public static Func<Task<T>> StillWaitedFor<T>(Func<Task<T>> work)
    {
        var waiting = Listener.Value;
        return () =>
        {
            Listener.Value = waiting;
            return work();
        };
    }

    private sealed class Waiting(Waiting? before) : IDisposable
    {
        private volatile bool over;

        public bool Over { get => over; init => over = value; }

        public void Dispose()
        {
            over = true;
            Listener.Value = before;
        }
    }
}
