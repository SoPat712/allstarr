namespace allstarr.Providers.Contracts;

/// <summary>
/// Whether somebody waits for the requests made in the calling flow, so a source that spaces its requests lets those go
/// first. It counts only for what an app or the dashboard asked for, and until that is answered.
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

    /// <summary>Keeps work started outside the request's own flow waited for, as long as the request is.</summary>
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
