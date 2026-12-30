using System.Text.Json;
using allstarr.Core.Caching;
using allstarr.Core.Downloads;
using allstarr.Core.Enrichment;
using allstarr.Core.Operations;
using allstarr.Core.Storage;
using allstarr.Models.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace allstarr.Tests;

public sealed class FinishedDownloadCleanupTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly DateTimeOffset LongAgo = Now - ProviderDownloadArtifactResolver.FinishedWorkspaceAge - TimeSpan.FromMinutes(1);
    private ProviderDownloadArtifactBindingTests.BindingFixture fixture = null!;
    private VerifiedProviderDownloadArtifact artifact = null!;
    private string folder = "";

    public async Task InitializeAsync()
    {
        fixture = await ProviderDownloadArtifactBindingTests.BindingFixture.CreateAsync(accountBound: false);
        var (workspace, output) = await fixture.WriteArtifactAsync();
        artifact = await fixture.Resolver.ResolveAsync(workspace.Reference, output);
        folder = Path.GetDirectoryName(artifact.SourcePath)!;
    }

    public async Task DisposeAsync() => await fixture.DisposeAsync();

    [Theory]
    [InlineData(DurableJobState.Succeeded)]
    [InlineData(DurableJobState.Failed)]
    [InlineData(DurableJobState.Cancelled)]
    public async Task AFinishedDownloadLosesItsFileAndKeepsItsRecord(DurableJobState state)
    {
        await EndAsync(state, LongAgo);

        var result = await fixture.Resolver.DeleteFinishedWorkspacesAsync(Now);

        Assert.Equal(new ProviderDownloadCleanup(1, artifact.Length, 0, null), result);
        Assert.False(Directory.Exists(folder));
        await using var db = fixture.Open();
        var row = await db.ProviderDownloadArtifacts.SingleAsync();
        Assert.Equal((artifact.ContentSha256, (DateTimeOffset?)null), (row.ContentSha256, row.SupersededAt));
        // Whoever still asks for it is told there is none, instead of failing on the missing file.
        Assert.Null(await fixture.FreshResolver().FindByJobAsync(fixture.JobId, fixture.ProviderId));
        Assert.Equal(default, await fixture.Resolver.DeleteFinishedWorkspacesAsync(Now));
    }

    [Theory]
    [InlineData(DurableJobState.Pending)]
    [InlineData(DurableJobState.RetryScheduled)]
    [InlineData(DurableJobState.Running)]
    [InlineData(DurableJobState.Succeeded)]
    public async Task ADownloadStillUnderWayOrFinishedLatelyStays(DurableJobState state)
    {
        await EndAsync(state, state == DurableJobState.Succeeded ? LongAgo.AddHours(1) : null);

        await AssertKeptAsync();
    }

    [Fact]
    public async Task AQueuedQualityCheckKeepsItsFileUntilItEnds()
    {
        await EndAsync(DurableJobState.Succeeded, LongAgo);
        var check = DatabaseLineageConstraintTests.Job(Guid.CreateVersion7(), fixture.UserId, "check", Now);
        check.Type = AudioQualityCheckJobHandler.Type;
        check.PayloadJson = JsonSerializer.Serialize(new AudioQualityCheckPayload(artifact.Id));
        await using var db = fixture.Open();
        db.Jobs.Add(check);
        await db.SaveChangesAsync();

        await AssertKeptAsync();

        check.State = DurableJobState.Succeeded;
        check.CompletedAt = Now;
        await db.SaveChangesAsync();
        Assert.Equal(1, (await fixture.Resolver.DeleteFinishedWorkspacesAsync(Now)).Removed);
    }

    [Theory]
    [InlineData("Queued", "Queued", DurableJobState.RetryScheduled, true)]
    [InlineData("Running", "Queued", DurableJobState.Running, true)]
    [InlineData("Needs review", "Needs review", DurableJobState.Succeeded, true)]
    // The song is in the library; only the rest of its album waits.
    [InlineData("Needs review", "Placed", DurableJobState.Succeeded, false)]
    [InlineData("Placed", "Placed", DurableJobState.Succeeded, false)]
    [InlineData("Failed", "Queued", DurableJobState.Failed, false)]
    [InlineData("Queued", "Queued", DurableJobState.Failed, false)]
    [InlineData("Cancelled", "Cancelled", DurableJobState.Cancelled, false)]
    public async Task AnAdditionKeepsTheDownloadsItsSongsStillWaitFor(string run, string song, DurableJobState job, bool kept)
    {
        await EndAsync(DurableJobState.Succeeded, LongAgo);
        await AddRunAsync(run, job, JsonSerializer.Serialize(new PromotionAlbumPlan(new PromotionProfile(),
            [new PromotionTrack { RecordingId = Guid.CreateVersion7(), Outcome = song, AcquisitionJobId = fixture.JobId }])), Guid.Empty);

        if (kept) await AssertKeptAsync();
        else Assert.Equal(1, (await fixture.Resolver.DeleteFinishedWorkspacesAsync(Now)).Removed);
    }

    [Fact]
    public async Task ASingleSongAdditionKeepsTheDownloadItNames()
    {
        await EndAsync(DurableJobState.Succeeded, LongAgo);
        await AddRunAsync("Needs review", DurableJobState.Succeeded, "{}", artifact.Id);

        await AssertKeptAsync();
    }

    [Fact]
    public async Task OnlyOldFoldersNamedLikeADownloadAndWithoutARecordGo()
    {
        var old = Folder(new string('a', 64), LongAgo);
        var recent = Folder(new string('b', 64), Now);
        string[] others = [Folder("promotions", LongAgo), Folder("better-copies", LongAgo), Folder($"transient-{Guid.NewGuid():N}", LongAgo),
            Folder(new string('z', 64), LongAgo), Folder(new string('a', 63), LongAgo)];
        // The record decides, whatever the age of the folder.
        Directory.SetLastWriteTimeUtc(folder, LongAgo.UtcDateTime);

        Assert.Equal(1, (await fixture.Resolver.DeleteFinishedWorkspacesAsync(Now)).Removed);

        Assert.False(Directory.Exists(old));
        Assert.All([recent, folder, .. others], path => Assert.True(Directory.Exists(path), path));
    }

    [Fact]
    public async Task LinksAreNotFollowedAndAFolderThatCannotGoDoesNotStopTheRest()
    {
        await EndAsync(DurableJobState.Succeeded, LongAgo);
        var outside = Directory.CreateTempSubdirectory("allstarr-outside-").FullName;
        try
        {
            var song = Path.Combine(outside, "song.flac");
            await File.WriteAllTextAsync(song, "library song");
            var link = Path.Combine(fixture.Root, new string('0', 64));
            Directory.CreateSymbolicLink(link, outside);
            var blocked = Folder(new string('1', 64), LongAgo);
            Directory.CreateSymbolicLink(Path.Combine(blocked, "inside"), outside);
            Directory.SetLastWriteTimeUtc(blocked, LongAgo.UtcDateTime);
            var last = Folder(new string('f', 64), LongAgo);

            var result = await fixture.Resolver.DeleteFinishedWorkspacesAsync(Now);

            Assert.Equal((2, 1), (result.Removed, result.Failed));
            Assert.IsType<UnauthorizedAccessException>(result.Error);
            Assert.False(Directory.Exists(folder));
            Assert.False(Directory.Exists(last));
            Assert.True(Directory.Exists(blocked));
            Assert.True(Directory.Exists(link));
            Assert.Equal("library song", await File.ReadAllTextAsync(song));
        }
        finally { Directory.Delete(outside, true); }
    }

    // Cached songs age only while the song cache is on; finished downloads are removed either way.
    [Theory]
    [InlineData(StorageMode.Cache)]
    [InlineData(StorageMode.Permanent)]
    public async Task TheHourlyCleanupRemovesFinishedDownloadsAndCachedSongsPastTheirHours(StorageMode mode)
    {
        await EndAsync(DurableJobState.Succeeded, LongAgo);
        await using var audio = await ManagedAudioCapacityTests.AudioFixture.CreateAsync(24);
        var expired = await audio.PublishAsync("expired", 8);
        audio.Clock.Advance(TimeSpan.FromHours(2));
        var fresh = await audio.PublishAsync("fresh", 8);
        audio.Clock.Advance(TimeSpan.FromHours(2));
        Assert.StartsWith(Path.Combine(audio.Root, "cache"), expired.LocalPath, StringComparison.Ordinal);
        var activity = new BackgroundTaskActivity(fixture.Factory, TimeProvider.System, NullLogger<BackgroundTaskActivity>.Instance);
        var additions = new LibraryPromotionService(null!, null!, null!, new ProviderDownloadWorkspaceOptions { RootPath = fixture.Root },
            null!, null!, null!, null!, null!, null!);
        using var service = new CacheCleanupService(audio.Service, fixture.Resolver, additions,
            Options.Create(new SubsonicSettings { StorageMode = mode, CacheDurationHours = 3 }), NullLogger<CacheCleanupService>.Instance, activity);
        async Task<string?> StateAsync() => (await activity.ReadAsync(default)).SingleOrDefault()?.State;

        await service.StartAsync(CancellationToken.None);
        for (var wait = 0; wait < 200 && await StateAsync() is null or "Waiting" or "Running"; wait++) await Task.Delay(50);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal("Scheduled", await StateAsync());
        Assert.False(Directory.Exists(folder));
        Assert.Equal(mode == StorageMode.Permanent, File.Exists(expired.LocalPath));
        Assert.True(File.Exists(fresh.LocalPath));
    }

    private async Task AssertKeptAsync()
    {
        Assert.Equal(default, await fixture.Resolver.DeleteFinishedWorkspacesAsync(Now));
        Assert.Equal(artifact.Id, (await fixture.FreshResolver().FindByJobAsync(fixture.JobId, fixture.ProviderId))!.Id);
    }

    private string Folder(string name, DateTimeOffset changed)
    {
        var path = Directory.CreateDirectory(Path.Combine(fixture.Root, name)).FullName;
        File.WriteAllText(Path.Combine(path, "part"), "x");
        Directory.SetLastWriteTimeUtc(path, changed.UtcDateTime);
        return path;
    }

    private async Task EndAsync(DurableJobState state, DateTimeOffset? at)
    {
        await using var db = fixture.Open();
        var job = await db.Jobs.SingleAsync(item => item.Id == fixture.JobId);
        job.State = state;
        job.CompletedAt = at;
        await db.SaveChangesAsync();
    }

    private async Task AddRunAsync(string outcome, DurableJobState state, string plan, Guid artifactId)
    {
        await using var db = fixture.Open();
        var job = DatabaseLineageConstraintTests.Job(Guid.CreateVersion7(), fixture.UserId, "addition", LongAgo);
        job.State = state;
        db.Jobs.Add(job);
        db.Set<PromotionRunRecord>().Add(new()
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = fixture.UserId,
            JobId = job.Id,
            RequestKey = "addition",
            RequestJson = JsonSerializer.Serialize(new PromoteSongRequest(Guid.CreateVersion7(), artifactId, Guid.CreateVersion7(), "music", "addition")),
            PlanJson = plan,
            Outcome = outcome,
            CreatedAt = LongAgo
        });
        await db.SaveChangesAsync();
    }
}
