using allstarr.Core.Favorites;
using allstarr.Core.Identity;
using allstarr.Core.Jobs;
using allstarr.Core.Storage;
using allstarr.Core.Protocols;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed partial class FavoriteActionPipelineTests
{
    [Fact]
    public async Task AKeepWaitingItsTurnStaysPendingWithItsTimeAndSpendsNoAttempt()
    {
        var pipeline = new FavoriteActionPipeline(_factory, _jobs, _clock);
        var context = new ProtocolExecutionContext(ProtocolKind.Jellyfin, "jellyfin-main", "backend-user",
            new AllstarrPrincipal(_userId, "jellyfin", "jellyfin-main", "backend-user", "Favorite user", false),
            "keep-turn", _clock.UtcNow.AddMinutes(5), default);
        await pipeline.RecordAsync(new(context, "ext-fixture-song-track-1", FavoriteOperation.Favorite, "turn-v1"));
        var turn = _clock.UtcNow.AddMinutes(20);
        var calls = new List<string>();
        var handler = new FavoriteActionJobHandler(_factory, [new RecordingExecutor("download", calls,
            () => FavoriteActionExecutionResult.Waiting(FavoriteDownloadActionExecutor.WaitingTurnCode, "Waiting its turn on Qobuz.", turn, true))], _clock);

        var claim = (await _jobs.ClaimNextAsync("keep-turn", [FavoriteActionPipeline.JobType]))!;
        var completion = await handler.ExecuteAsync(new DurableJobExecutionContext(claim, EmptyServices.Instance), default);
        await _jobs.CompleteAsync(claim, completion);

        Assert.Equal(turn, completion.WaitingUntil);
        Assert.False(completion.CountsDeferral);
        await using var db = await _factory.CreateDbContextAsync();
        var action = await db.Set<FavoriteActionRecord>().SingleAsync(item => item.ActionType == "download");
        Assert.Equal(FavoriteActionState.Pending, action.State);
        Assert.Equal(turn, action.WaitingUntil);
        Assert.Equal("Waiting its turn on Qobuz.", action.LastErrorMessage);
        var job = await db.Jobs.SingleAsync(item => item.Id == claim.JobId);
        Assert.Equal((DurableJobState.RetryScheduled, 0, turn), (job.State, job.FailureCount, job.AvailableAt));
    }
}
