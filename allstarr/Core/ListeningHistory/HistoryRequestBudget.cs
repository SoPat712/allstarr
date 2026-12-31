using allstarr.Core.Operations;
using System.Net;

namespace allstarr.Core.ListeningHistory;

internal sealed class HistoryRequestBudget : IDisposable
{
    private static readonly AsyncLocal<HistoryRequestBudget?> Ambient = new();
    private static readonly RequestRate SharedRate = new(TimeProvider.System, TimeSpan.FromSeconds(1));
    private readonly HistoryRequestBudget? previous = Ambient.Value;
    internal static HistoryRequestBudget? Current => Ambient.Value;
    internal RequestRate Rate { get; }
    private readonly CancellationTokenSource finished = new();
    internal CancellationToken Token { get; }
    private int calls;
    public int Calls => Volatile.Read(ref calls);

    public HistoryRequestBudget(RequestRate? rate = null)
    {
        Rate = rate ?? SharedRate;
        Token = finished.Token;
        Ambient.Value = this;
    }

    internal void Count() => Interlocked.Increment(ref calls);
    public void Dispose()
    {
        Ambient.Value = previous;
        finished.Cancel();
        finished.Dispose();
    }
}

internal sealed class HistoryRequestBudgetHandler : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var budget = HistoryRequestBudget.Current;
        if (budget == null) return await base.SendAsync(request, token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, budget.Token);
        token = cancellation.Token;
        var host = request.RequestUri!.Host;
        await budget.Rate.AcquireAsync(host, token);
        budget.Count();
        var response = await base.SendAsync(request, token);
        if (response.StatusCode == HttpStatusCode.TooManyRequests || response.Headers.RetryAfter != null)
        {
            var delay = RetryAfterHeader.Read(response, budget.Rate.UtcNow) ?? TimeSpan.FromMinutes(1);
            await budget.Rate.BackoffAsync(host, delay > TimeSpan.Zero ? delay : TimeSpan.FromSeconds(1), token);
        }
        return response;
    }
}
