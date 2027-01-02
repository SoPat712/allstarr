namespace allstarr.Core.Artwork;

/// <summary>
/// Decodes and converts pictures on at most half of the processor's cores. Apps ask for covers without a sign-in, in any
/// size and by the page, and music that is playing must not wait for them.
/// </summary>
internal static class PictureWork
{
    private static readonly SemaphoreSlim Places = new(Math.Max(1, Environment.ProcessorCount / 2));

    public static async Task<T> RunAsync<T>(Func<T> work, CancellationToken token)
    {
        await Places.WaitAsync(token);
        try { return work(); }
        finally { Places.Release(); }
    }
}
