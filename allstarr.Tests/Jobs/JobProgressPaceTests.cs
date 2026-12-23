using allstarr.Core.Jobs;

namespace allstarr.Tests;

public sealed class JobProgressPaceTests
{
    [Fact]
    public async Task CountsAreReportedOnceASecondAndEverythingElseAtOnce()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var reported = new List<string>();
        var running = true;
        var pace = new JobProgressPace(clock, (update, _) =>
        {
            reported.Add($"{update.Stage} {update.Completed}");
            return Task.FromResult(running);
        });
        Task<bool> Report(string stage, int? completed = null, int? total = 900, string? waiting = null) =>
            pace.ReportAsync(new(stage, "Working", completed, total, DeferralReason: waiting), default);

        await Report("match");
        for (var song = 1; song <= 300; song++) Assert.True(await Report("match", song));
        clock.Advance(TimeSpan.FromSeconds(1));
        for (var song = 301; song <= 600; song++) await Report("match", song);
        await Report("match", 601, waiting: "The source is busy");
        await Report("save", 1);
        await Report("match", 900);
        Assert.Equal(["match ", "match 301", "match 601", "save 1", "match 900"], reported);

        // A stopped job hears so with the next report, and a count that is left out says the same.
        running = false;
        Assert.False(await Report("save"));
        Assert.False(await Report("save", 2));
        Assert.Equal(["save "], reported.Skip(5));
    }
}
