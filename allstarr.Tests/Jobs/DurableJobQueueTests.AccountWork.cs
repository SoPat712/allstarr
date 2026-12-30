using System.Text.Json;
using allstarr.Core.Jobs;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed partial class DurableJobQueueTests
{
    private const string AccountWorkType = "mixes.prepare-service-feeds";

    private DurableJobEnqueueRequest<AccountWorkPayload> AccountWork(ProviderAccountRecord account, string key, int offset,
        DateTimeOffset? availableAt = null) =>
        new(AccountWorkType, key, new(account.Id, offset), _userId, Priority: -1000, AvailableAt: availableAt,
            ProviderAccountId: account.Id, Capability: "playlist");

    private sealed record AccountWorkPayload(Guid AccountId, int Offset);

    [Fact]
    public async Task OneWaitingPerAccount_LaterRequestsJoinTheWaitingJobInsteadOfQueuingCopies()
    {
        var account = await AddProviderAccount("lastfm", _userId);
        var other = await AddProviderAccount("spotify", _userId);
        var nextPass = await _queue.EnqueueOneWaitingPerAccountAsync(AccountWork(account, "pass-2", 0, _clock.UtcNow.AddHours(6)));
        Assert.True(nextPass.Created);

        // Mix views and a fresh schedule tick for the same account, all after the waiting job was queued.
        _clock.Advance(TimeSpan.FromMinutes(1));
        var view = await _queue.EnqueueOneWaitingPerAccountAsync(AccountWork(account, "view", 0, _clock.UtcNow.AddMinutes(-1)));
        var tick = await _queue.EnqueueOneWaitingPerAccountAsync(AccountWork(account, "tick", 0, _clock.UtcNow.AddMinutes(-1)));
        Assert.Equal((nextPass.JobId, false), (view.JobId, view.Created));
        Assert.Equal((nextPass.JobId, false), (tick.JobId, tick.Created));

        // Another account keeps its own job.
        Assert.True((await _queue.EnqueueOneWaitingPerAccountAsync(AccountWork(other, "other-pass-2", 0, _clock.UtcNow.AddHours(6)))).Created);

        await using var db = await _factory.CreateDbContextAsync();
        var waiting = await db.Jobs.SingleAsync(item => item.ProviderAccountId == account.Id);
        Assert.Equal(_clock.UtcNow.AddMinutes(-1).AddHours(6), waiting.AvailableAt);
        Assert.Equal(2, await db.Jobs.CountAsync());
    }

    [Fact]
    public async Task OneWaitingPerAccount_WorkThatFellDueAfterTheWaitingJobMovesItUp()
    {
        var account = await AddProviderAccount("spotify", _userId);
        var nextPass = await _queue.EnqueueOneWaitingPerAccountAsync(AccountWork(account, "pass-2", 0, _clock.UtcNow.AddHours(6)));
        _clock.Advance(TimeSpan.FromMinutes(5));

        // The service's playlists changed after the pass was planned, so their preparation runs now.
        var changed = await _queue.EnqueueOneWaitingPerAccountAsync(AccountWork(account, "changed", 3, _clock.UtcNow));

        Assert.Equal((nextPass.JobId, false), (changed.JobId, changed.Created));
        var claim = await _queue.ClaimNextAsync("worker-a", [AccountWorkType]);
        Assert.NotNull(claim);
        Assert.Equal(nextPass.JobId, claim.JobId);
        Assert.Equal(3, claim.Payload.Deserialize<AccountWorkPayload>()!.Offset);
        await _queue.CompleteAsync(claim, DurableJobCompletion.Success());
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(DurableJobState.Succeeded, (await db.Jobs.SingleAsync()).State);
    }

    [Fact]
    public async Task OneWaitingPerAccount_ARunningJobKeepsOneJobWaitingBehindIt()
    {
        var account = await AddProviderAccount("spotify", _userId);
        var first = await _queue.EnqueueOneWaitingPerAccountAsync(AccountWork(account, "batch-0", 0));
        var running = await _queue.ClaimNextAsync("worker-a", [AccountWorkType]);
        Assert.Equal(first.JobId, running!.JobId);

        // The running batch queues its next batch and the next pass; a view arrives meanwhile.
        var next = await _queue.EnqueueOneWaitingPerAccountAsync(AccountWork(account, "batch-3", 3));
        var pass = await _queue.EnqueueOneWaitingPerAccountAsync(AccountWork(account, "pass-2", 0, _clock.UtcNow.AddHours(6)));
        var view = await _queue.EnqueueOneWaitingPerAccountAsync(AccountWork(account, "view", 0, _clock.UtcNow));
        Assert.True(next.Created);
        Assert.Equal(next.JobId, pass.JobId);
        Assert.Equal(next.JobId, view.JobId);
        // A key that was already used returns its job, even once it finished.
        await _queue.CompleteAsync(running, DurableJobCompletion.Success());
        var reused = await _queue.EnqueueOneWaitingPerAccountAsync(AccountWork(account, "batch-0", 0, _clock.UtcNow.AddHours(1)));
        Assert.Equal((first.JobId, false), (reused.JobId, reused.Created));

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(2, await db.Jobs.CountAsync());
        Assert.Equal(DurableJobState.Succeeded, (await db.Jobs.SingleAsync(item => item.Id == first.JobId)).State);
        var waiting = await db.Jobs.SingleAsync(item => item.Id == next.JobId);
        Assert.Equal(DurableJobState.Pending, waiting.State);
        Assert.Equal(3, JsonSerializer.Deserialize<AccountWorkPayload>(waiting.PayloadJson)!.Offset);
    }

    [Fact]
    public async Task OneWaitingPerAccount_ConcurrentRequestsLeaveOneWaitingJob()
    {
        var account = await AddProviderAccount("spotify", _userId);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(index =>
            _queue.EnqueueOneWaitingPerAccountAsync(AccountWork(account, "request-" + index, 0))));
        Assert.Single(results, result => result.Created);
        Assert.Single(results.Select(result => result.JobId).Distinct());
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Single(await db.Jobs.ToArrayAsync());
    }
}
