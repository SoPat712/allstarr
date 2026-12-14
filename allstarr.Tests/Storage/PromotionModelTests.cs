namespace allstarr.Tests;

// Random action lists against one album addition (see PromotionModel); each regression below is the shortest list
// found that broke one of the addition's rules.
public sealed class PromotionModelTests
{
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
}
