using allstarr.Models.Settings;

namespace allstarr.Core.Protocols;

/// <summary>
/// When an app's search box, waiting on one whole answer, gets it. Once the library has answered, music services get
/// <see cref="CacheSettings.SearchAppWait"/>. That is enough when the library alone fills the page or a service has
/// answered with what was typed by then. Results that are something else get <see cref="CacheSettings.SearchAppFitWait"/>
/// for another service to do better. With none at all the search waits for the first automatic service with results, at
/// most <see cref="CacheSettings.SearchAppColdWait"/> from its start, and gives the others the same short wait to join, so
/// a cold first search still finds what the listener doesn't own. Manual-only sources never hold the answer.
/// </summary>
internal sealed class AppSearchAnswer
{
    private readonly TaskCompletionSource serviceAnswered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource serviceFits = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource servicesDone = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private AppSearchAnswer(Task<bool> libraryFillsPage, TimeSpan wait, TimeProvider clock, CancellationToken cancellationToken)
    {
        Ready = WaitAsync(libraryFillsPage, wait, clock, cancellationToken);
    }

    /// <summary>Ends when the search answers with what has arrived; whatever comes later fills the cache.</summary>
    public Task Ready { get; }

    /// <param name="libraryFillsPage">Ends when the library has answered: true when its rows alone fill the page.</param>
    public static AppSearchAnswer Start(Task<bool> libraryFillsPage, TimeSpan wait, TimeProvider clock,
        CancellationToken cancellationToken) => new(libraryFillsPage, wait, clock, cancellationToken);

    /// <summary>An automatic music service answered with results.</summary>
    /// <param name="fits">Whether what was typed is among them.</param>
    public void ServiceAnswered(bool fits)
    {
        if (fits) serviceFits.TrySetResult();
        serviceAnswered.TrySetResult();
    }

    /// <summary>Every music service has answered or given up, so there is nothing more to wait for.</summary>
    public void ServicesDone() => servicesDone.TrySetResult();

    private async Task WaitAsync(Task<bool> libraryFillsPage, TimeSpan wait, TimeProvider clock, CancellationToken cancellationToken)
    {
        try
        {
            var coldLimit = Task.Delay(CacheSettings.SearchAppColdWait, clock, cancellationToken);
            var fills = await libraryFillsPage;
            await Task.WhenAny(Task.Delay(wait, clock, cancellationToken), servicesDone.Task);
            if (fills || servicesDone.Task.IsCompleted) return;
            if (!serviceAnswered.Task.IsCompleted)
            {
                var first = await Task.WhenAny(serviceAnswered.Task, servicesDone.Task, coldLimit);
                if (first != serviceAnswered.Task) return;
                await Task.WhenAny(Task.Delay(wait, clock, cancellationToken), servicesDone.Task, coldLimit);
            }
            await Task.WhenAny(serviceFits.Task, servicesDone.Task, coldLimit,
                Task.Delay(CacheSettings.SearchAppFitWait, clock, cancellationToken));
        }
        catch (Exception)
        {
            // A cancelled or failed library search ends the wait; the search reports its own failure.
        }
    }
}
