using System.Threading.Channels;
using allstarr.Core.Operations;

namespace allstarr.Core.Providers;

public interface IProviderCheckRunner
{
    Task RestoreAsync(CancellationToken token);
    Task<bool> SweepAsync(CancellationToken token, string? providerId = null, Guid? accountId = null);
}

public interface IProviderCheckRequests
{
    void Request(string providerId, Guid? accountId = null);
}

// Signing in or changing an account asks for that source to be checked now instead of at the next sweep.
public sealed class ProviderCheckRequests : IProviderCheckRequests
{
    private readonly Channel<(string ProviderId, Guid? AccountId)> requests = Channel.CreateBounded<(string, Guid?)>(
        new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    public void Request(string providerId, Guid? accountId = null)
    {
        if (!string.IsNullOrWhiteSpace(providerId)) requests.Writer.TryWrite((providerId.Trim().ToLowerInvariant(), accountId));
    }

    internal IAsyncEnumerable<(string ProviderId, Guid? AccountId)> ReadAllAsync(CancellationToken token) => requests.Reader.ReadAllAsync(token);
}

public sealed class ProviderCheckService(
    IProviderCheckRunner runner,
    ProviderCheckRequests requests,
    BackgroundTaskActivity activity,
    IConfiguration configuration,
    TimeProvider time,
    ILogger<ProviderCheckService> logger) : BackgroundService
{
    private readonly TimeSpan interval = TimeSpan.FromHours(Math.Clamp(configuration.GetValue("ProviderChecks:IntervalHours", 6d), 1, 168));
    private readonly TimeSpan initialDelay = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("ProviderChecks:InitialDelaySeconds", 120d), 0, 3600));

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // The earlier results only save a wait. Without them, or without a database when the disk is full, Allstarr still
        // has to start: music apps reach the media server through it.
        try { await runner.RestoreAsync(cancellationToken); }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            logger.LogWarning("Earlier provider check results could not be read ({ErrorType}); the next check replaces them", exception.GetType().Name);
        }
        activity.Register("provider-checks", "Provider checks", interval, initialDelay: initialDelay);
        await base.StartAsync(cancellationToken);
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(RunScheduleAsync(stoppingToken), RunRequestsAsync(stoppingToken));

    private async Task RunRequestsAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var (providerId, accountId) in requests.ReadAllAsync(stoppingToken))
            {
                try { await runner.SweepAsync(stoppingToken, providerId, accountId); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception) { logger.LogWarning("Requested provider check for {Provider} could not complete", providerId); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task RunScheduleAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(initialDelay, time, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                activity.Started("provider-checks");
                var success = false;
                try
                {
                    await runner.SweepAsync(stoppingToken);
                    success = true;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception) { logger.LogWarning("Provider checks could not complete; they will resume at the next interval"); }
                await activity.CompletedAsync("provider-checks", success, stoppingToken);
                await Task.Delay(interval, time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
