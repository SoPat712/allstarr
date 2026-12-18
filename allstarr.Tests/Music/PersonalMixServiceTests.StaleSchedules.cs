using System.Text.Json;
using allstarr.Core.Jobs;
using allstarr.Core.Music;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace allstarr.Tests;

public sealed partial class PersonalMixServiceTests
{
    [Fact]
    public async Task Schedules_FromBeforeAListenersMediaServerIdChanged_StopAndTheirRunsDoNotRetry()
    {
        await service.ListAsync(owner, "America/New_York");
        await service.EnsureSchedulesAsync(default);
        Guid[] before;
        await using (var db = factory.CreateDbContext())
        {
            before = await db.JobSchedules.Where(item => item.OwnerUserId == owner).Select(item => item.Id).ToArrayAsync();
            (await db.Users.SingleAsync(item => item.Id == owner)).BackendInstanceId = "rebuilt";
            await db.SaveChangesAsync();
        }
        var mixes = await service.ListAsync(owner, "America/New_York");
        await service.EnsureSchedulesAsync(default);

        await using (var db = factory.CreateDbContext())
        {
            var schedules = await db.JobSchedules.Where(item => item.OwnerUserId == owner).ToArrayAsync();
            Assert.Equal(13, before.Length);
            Assert.All(schedules.Where(item => before.Contains(item.Id)), item => Assert.False(item.Enabled));
            var enabled = schedules.Where(item => item.Enabled).ToArray();
            Assert.Equal(13, enabled.Length);
            Assert.All(enabled, item => Assert.Contains(mixes, mix => mix.Id == JsonSerializer.Deserialize<Guid>(item.PayloadTemplateJson!)));
        }

        // A run already queued by an old schedule ends at once instead of failing five times.
        var stale = Guid.NewGuid();
        var jobs = new DurableJobQueue(factory, new(), new(new()), clock);
        await jobs.EnqueueAsync(new DurableJobEnqueueRequest<Guid>(PersonalMixService.JobType, "schedule:stale", stale, owner));
        var claim = await jobs.ClaimNextAsync("mix-worker", [PersonalMixService.JobType]);
        Assert.NotNull(claim);
        using var services = new ServiceCollection().BuildServiceProvider();
        var completion = await new PersonalMixJobHandler(service).ExecuteAsync(new(claim, services), default);
        Assert.Equal(DurableJobCompletionKind.Failed, completion.Kind);
        Assert.Equal("mix-not-found", completion.ErrorCode);
    }
}
