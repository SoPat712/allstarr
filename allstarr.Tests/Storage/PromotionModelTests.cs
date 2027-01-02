using System.Collections.Concurrent;
using System.Diagnostics;
using Xunit.Abstractions;

namespace allstarr.Tests;

// Random action lists against one album addition: start, worker passes and downloads, services that answer, fail, wait
// or time out, cancel, resume, review, profile changes, restarts and crashes part way, and the clock moving on. Every
// list is seeded, so a failure prints the actions to paste into a fixed regression below.
public sealed class PromotionModelTests(ITestOutputHelper output)
{
    [Fact]
    public async Task RandomActionListsKeepTheAdditionsRules()
    {
        var count = int.TryParse(Environment.GetEnvironmentVariable("ALLSTARR_PROMOTION_MODEL_RUNS"), out var runs) ? runs : 240;
        var first = int.TryParse(Environment.GetEnvironmentVariable("ALLSTARR_PROMOTION_MODEL_SEED"), out var seed) ? seed : 20261213;
        var tools = PromotionModelGenerator.MediaToolsAvailable;
        var failures = new ConcurrentBag<string>();
        var watch = Stopwatch.StartNew();
        await Parallel.ForEachAsync(Enumerable.Range(first, count),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8) },
            async (current, _) =>
            {
                if (failures.Count >= 3) return;
                var (config, steps) = PromotionModelGenerator.Generate(current, tools);
                if (await PromotionModel.RunAsync(config, steps) is { } failure) failures.Add($"Seed {current}: {failure}");
            });
        var summary = $"{count} action lists from seed {first} in {watch.Elapsed.TotalSeconds:0.0} s (media tools: {tools})\n" +
            string.Join("\n", PromotionModelWorld.Timings.OrderByDescending(item => item.Value.Milliseconds)
                .Select(item => $"  {item.Key}: {item.Value.Count} in {item.Value.Milliseconds} ms"));
        output.WriteLine(summary);
        if (Environment.GetEnvironmentVariable("ALLSTARR_PROMOTION_MODEL_TIMINGS") is { Length: > 0 } path) await File.WriteAllTextAsync(path, summary);
        Assert.True(failures.IsEmpty, string.Join("\n\n", failures));
    }

    [Fact]
    public Task AnAdditionGoesOnTheMomentItsDownloadEnds() =>
        PromotionModel.ReplayAsync(new(1, false, false, SourceMode.Succeed, SourceMode.Succeed),
            [new(Op.Start), new(Op.Pass), new(Op.Download), new(Op.Pass)], "Placed");

    // Fixed regressions from the random lists, each the shortest list found that broke a rule.

    // A song's turn on a paced account came while its download had not started yet; the pass then asked to run again at
    // once, and kept running back to back ahead of the download it was waiting for.
    [Fact]
    public Task Regression_APassWhoseSongsTurnHasComeWaitsForTheDownloadInsteadOfRunningAgainAtOnce() =>
        PromotionModel.ReplayAsync(new(3, false, false, SourceMode.Succeed, SourceMode.Succeed),
            [new(Op.Start), new(Op.Download), new(Op.Source, 1), new(Op.Pass), new(Op.Source, 0, 2), new(Op.Source, 1, 2), new(Op.Download),
                new(Op.Advance, 1), new(Op.Source, 1), new(Op.Restart), new(Op.Pass), new(Op.Download), new(Op.Settle, 0, 1)]);

    [Fact]
    public Task Regression_AResumedAdditionWaitingForTurnsFinishes() =>
        PromotionModel.ReplayAsync(new(5, false, false, SourceMode.Succeed, SourceMode.Succeed),
            [new(Op.Start), new(Op.Pass), new(Op.Download), new(Op.Cancel), new(Op.Resume), new(Op.Drain), new(Op.Advance, 2), new(Op.Pass),
                new(Op.Settle, 1, 1)]);

    // A skip queued a new pass but left the one it replaced waiting for the other songs' turns; a cancel then stopped only
    // the new pass, and the cancelled addition still had a pass queued.
    [Fact]
    public Task Regression_ACancelAfterASkipLeavesNoPassQueued() =>
        PromotionModel.ReplayAsync(new(3, false, false, SourceMode.Succeed, SourceMode.Succeed),
            [new(Op.Start), new(Op.Pass), new(Op.Source, 0, 1), new(Op.Source, 1, 1), new(Op.Download), new(Op.Source, 0), new(Op.Source, 1),
                new(Op.Download), new(Op.Download), new(Op.Advance, 1), new(Op.Pass), new(Op.Skip), new(Op.Cancel), new(Op.Settle, 1, 1)]);

    // The host stops just after a song's file reaches the library and before it is recorded; the next pass takes it
    // over from its placement journal instead of writing a numbered copy.
    [Fact]
    public Task Regression_ACrashJustAfterAFileMovesIntoTheLibraryIsTakenOverByTheNextPass() =>
        PromotionModel.ReplayAsync(new(2, false, false, SourceMode.Fail, SourceMode.Succeed),
            [new(Op.Start), new(Op.Pass), new(Op.Source), new(Op.Drain), new(Op.TryNext), new(Op.Advance, 5), new(Op.Pass), new(Op.Download),
                new(Op.TryNext), new(Op.Advance, 3), new(Op.Restart), new(Op.Restart), new(Op.ReplayGain), new(Op.CrashPass, 0, 5), new(Op.Settle, 1, 1)]);

    // The same stop followed by a cancel: no pass came again, so the file stayed in the library unrecorded while its song
    // said it was never added, and adding the album again would have written "Song 1 (2).wav" beside it.
    [Fact]
    public Task Regression_ACancelAfterACutShortMoveKeepsTheFileAsPlaced() =>
        PromotionModel.ReplayAsync(new(2, false, false, SourceMode.Fail, SourceMode.Succeed),
            [new(Op.Start), new(Op.Pass), new(Op.Source), new(Op.Drain), new(Op.TryNext), new(Op.Advance, 5), new(Op.Pass), new(Op.Download),
                new(Op.TryNext), new(Op.Advance, 3), new(Op.Restart), new(Op.Restart), new(Op.ReplayGain), new(Op.CrashPass, 0, 5), new(Op.Cancel),
                new(Op.Settle, 1, 1)]);

    // Downloaded files stayed on disk for good. They go a week after the work ended, and only when no song waits for them.
    [Fact]
    public Task APlacedAdditionsDownloadsAreRemoved() =>
        PromotionModel.ReplayAsync(new(3, false, false, SourceMode.Succeed, SourceMode.Succeed),
            [new(Op.Start), new(Op.Settle, 1, 1), new(Op.WeekPasses)], "Placed");

    [Fact]
    public Task ADownloadStaysWhileItsAdditionWaitsForTheOthers() =>
        PromotionModel.ReplayAsync(new(3, false, false, SourceMode.Succeed, SourceMode.Succeed),
            [new(Op.Start), new(Op.Pass), new(Op.Download), new(Op.WeekPasses), new(Op.Settle, 1, 1), new(Op.WeekPasses)], "Placed");

    [Fact]
    public Task AnAdditionResumedAfterItsDownloadWasRemovedDownloadsAgain() =>
        PromotionModel.ReplayAsync(new(3, false, false, SourceMode.Succeed, SourceMode.Succeed),
            [new(Op.Start), new(Op.Pass), new(Op.Download), new(Op.Cancel), new(Op.WeekPasses), new(Op.Resume), new(Op.Settle, 1, 1)], "Placed");

    [Fact]
    public Task AFailedAdditionsPrivateCopiesAreRemovedAndItCanStillBeResumed() =>
        PromotionModel.ReplayAsync(new(3, false, false, SourceMode.Succeed, SourceMode.Succeed),
            [new(Op.Start), new(Op.Pass), new(Op.Download), new(Op.Pass), new(Op.Fail), new(Op.WeekPasses), new(Op.Resume), new(Op.Settle, 1, 1)], "Placed");
}
