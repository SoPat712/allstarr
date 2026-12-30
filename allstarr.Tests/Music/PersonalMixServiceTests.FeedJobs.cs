using allstarr.Providers.Contracts;
using allstarr.Core.Jobs;
using allstarr.Core.Music;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed partial class PersonalMixServiceTests
{
    private async Task<DurableJobRecord[]> ActiveFeedJobs(Guid account)
    {
        await using var db = factory.CreateDbContext();
        return await db.Jobs.AsNoTracking().Where(item => item.Type == PersonalMixService.FeedPrepareJobType && item.ProviderAccountId == account &&
            (item.State == DurableJobState.Pending || item.State == DurableJobState.RetryScheduled || item.State == DurableJobState.Running)).ToArrayAsync();
    }

    private async Task AssertOneFeedJobWaiting(Guid account)
    {
        var active = await ActiveFeedJobs(account);
        Assert.True(active.Count(item => item.State != DurableJobState.Running) <= 1,
            "Waiting: " + string.Join(", ", active.Select(item => item.State + " " + item.PayloadJson)));
        Assert.True(active.Length <= 2);
    }

    [Fact]
    public async Task ServiceFeeds_ViewsPassesAndBatchesKeepOnePreparationWaitingPerAccount()
    {
        var options = new DurableJobOptions();
        var queue = new DurableJobQueue(factory, options, new(options), clock);
        var (capability, account) = await FeedAccount(queue: queue);
        capability.Setup(item => item.GetUserPlaylistsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderUserPlaylistsRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderPlaylistSummary>>.Success(new("spotify",
                Enumerable.Range(0, 7).Select(index => new ProviderPlaylistSummary(new("spotify", ProviderResourceKind.Playlist, "37i9dQZ" + index),
                    "Service mix " + index, new("spotify"), "revision", trackCount: 1)).ToArray())));
        capability.Setup(item => item.GetPlaylistTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderPlaylistTracksRequest>()))
            .ReturnsAsync((ProviderExecutionContext _, ProviderPlaylistTracksRequest request) => ConcurrentFeedPage(request));
        for (var view = 0; view < 3; view++) await service.ListCardsAsync(owner);
        Assert.Single(await ActiveFeedJobs(account));

        var handler = new ServiceFeedPreparationJobHandler(service);
        var runs = 0;
        while (await queue.ClaimNextAsync("feed-fixture", [PersonalMixService.FeedPrepareJobType]) is { } claim)
        {
            Assert.True(++runs < 10, "Preparation kept queuing more work.");
            var completion = await handler.ExecuteAsync(new(claim, null!), default);
            // The listener keeps opening their mixes while a batch runs.
            await service.ListCardsAsync(owner);
            await AssertOneFeedJobWaiting(account);
            await queue.CompleteAsync(claim, completion);
            await AssertOneFeedJobWaiting(account);
        }
        Assert.Equal(7, (await service.ListCardsAsync(owner)).Count(item => item.Kind == "external" && item.Readiness.Message != "Preparing songs from your service…"));
        // What is left is the next six-hourly pass, and opening mixes again doesn't add to it.
        await service.ListCardsAsync(owner);
        var next = Assert.Single(await ActiveFeedJobs(account));
        Assert.Equal(DurableJobState.Pending, next.State);
        Assert.True(next.AvailableAt > clock.UtcNow);

        clock.UtcNow += TimeSpan.FromHours(7);
        await service.ListCardsAsync(owner);
        await service.ListCardsAsync(owner);
        Assert.Equal(next.Id, Assert.Single(await ActiveFeedJobs(account)).Id);
        Assert.Equal(next.Id, (await queue.ClaimNextAsync("feed-fixture", [PersonalMixService.FeedPrepareJobType]))?.JobId);
    }

    [Fact]
    public async Task ServiceFeeds_ANextBatchWaitsBehindAnotherAccountsDuePreparation()
    {
        var options = new DurableJobOptions();
        var queue = new DurableJobQueue(factory, options, new(options), clock);
        var (capability, feeds) = await ConcurrentFeedsAsync(2, cardsPerAccount: 4, queue: queue);
        capability.Setup(item => item.GetPlaylistTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderPlaylistTracksRequest>()))
            .ReturnsAsync((ProviderExecutionContext _, ProviderPlaylistTracksRequest request) => ConcurrentFeedPage(request));
        // The second listener's playlists were read a little later, so their preparation fell due later.
        await using (var db = factory.CreateDbContext())
        {
            var read = await db.ExternalMetadataSnapshots.AsNoTracking().SingleAsync(item => item.ProviderAccountId == feeds[1].Account && item.ResourceKind == "service-feeds");
            db.ExternalMetadataSnapshots.Add(new()
            {
                Id = Guid.NewGuid(),
                OwnerUserId = read.OwnerUserId,
                ProviderAccountId = read.ProviderAccountId,
                ProviderId = read.ProviderId,
                ResourceKind = read.ResourceKind,
                ExternalIdHash = read.ExternalIdHash,
                SnapshotVersion = read.SnapshotVersion + 1,
                Protocol = read.Protocol,
                BackendInstanceId = read.BackendInstanceId,
                BackendPrincipalId = read.BackendPrincipalId,
                ProviderRevision = read.ProviderRevision,
                RetrievedAt = clock.UtcNow.AddMinutes(5),
                PayloadJson = read.PayloadJson,
                PayloadSha256 = read.PayloadSha256,
                CorrelationId = read.CorrelationId
            });
            await db.SaveChangesAsync();
        }
        clock.UtcNow += TimeSpan.FromMinutes(10);
        await service.ListCardsAsync(feeds[0].Owner);
        await service.ListCardsAsync(feeds[1].Owner);
        var handler = new ServiceFeedPreparationJobHandler(service);

        var first = await queue.ClaimNextAsync("feed-fixture", [PersonalMixService.FeedPrepareJobType]);
        Assert.Equal(feeds[0].Account, first!.ProviderAccountId);
        await queue.CompleteAsync(first, await handler.ExecuteAsync(new(first, null!), default));
        Assert.Contains(await ActiveFeedJobs(feeds[0].Account), item => item.PayloadJson.Contains("\"Offset\":3", StringComparison.Ordinal));

        var second = await queue.ClaimNextAsync("feed-fixture", [PersonalMixService.FeedPrepareJobType]);
        Assert.Equal(feeds[1].Account, second!.ProviderAccountId);
    }

    [Fact]
    public async Task ServiceFeeds_AServiceThatRefusesItsFeedFinishesQuietlyAndKeepsItsSongs()
    {
        var options = new DurableJobOptions();
        var queue = new DurableJobQueue(factory, options, new(options), clock);
        var (capability, account) = await FeedAccount(queue: queue);
        var resource = new ProviderExternalResourceId("spotify", ProviderResourceKind.Track, "song");
        capability.Setup(item => item.GetPlaylistTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderPlaylistTracksRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPlaylistTrackPage>.Success(new(
                new(new("spotify", ProviderResourceKind.Playlist, "37i9dQZweekly"), "Discover Weekly", new("spotify"), "revision", trackCount: 1),
                new("spotify", [new(0, resource, metadata: new(resource, "A song", [new("An artist")]))]))));
        var card = Assert.Single(await service.ListCardsAsync(owner), item => item.Kind == "external");
        var handler = new ServiceFeedPreparationJobHandler(service);
        var claim = await queue.ClaimNextAsync("feed-fixture", [PersonalMixService.FeedPrepareJobType]);
        await queue.CompleteAsync(claim!, await handler.ExecuteAsync(new(claim!, null!), default));
        Assert.Equal("A song", Assert.Single((await service.GetAsync(owner, card.Id)).Songs).Song.Title);

        clock.UtcNow += TimeSpan.FromHours(7);
        capability.Setup(item => item.GetPlaylistTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderPlaylistTracksRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPlaylistTrackPage>.Failure(new(ProviderErrorKind.Forbidden)));
        await service.ListCardsAsync(owner);
        claim = await queue.ClaimNextAsync("feed-fixture", [PersonalMixService.FeedPrepareJobType]);
        var completion = await handler.ExecuteAsync(new(claim!, null!), default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, completion.Kind);
        await queue.CompleteAsync(claim!, completion);
        capability.Verify(item => item.GetPlaylistTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderPlaylistTracksRequest>()), Times.Exactly(2));
        Assert.Equal("A song", Assert.Single((await service.GetAsync(owner, card.Id)).Songs).Song.Title);
        var next = Assert.Single(await ActiveFeedJobs(account));
        Assert.Equal(DurableJobState.Pending, next.State);
        Assert.True(next.AvailableAt > clock.UtcNow);
    }

    [Fact]
    public async Task ServiceFeeds_AFeedRefusedBeforeItWasEverPreparedSaysWhy()
    {
        var options = new DurableJobOptions();
        var queue = new DurableJobQueue(factory, options, new(options), clock);
        var (capability, _) = await FeedAccount(queue: queue);
        var refusal = ProviderError.LastFmProRequired();
        capability.Setup(item => item.GetPlaylistTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderPlaylistTracksRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPlaylistTrackPage>.Failure(refusal));
        var card = Assert.Single(await service.ListCardsAsync(owner), item => item.Kind == "external");
        var claim = await queue.ClaimNextAsync("feed-fixture", [PersonalMixService.FeedPrepareJobType]);
        var completion = await new ServiceFeedPreparationJobHandler(service).ExecuteAsync(new(claim!, null!), default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, completion.Kind);
        var detail = await service.GetAsync(owner, card.Id);
        Assert.False(detail.Readiness.Ready);
        Assert.Equal(refusal.SafeMessage, detail.Readiness.Message);
    }

    [Fact]
    public async Task ServiceFeeds_ABusyServiceIsStillAskedAgainSoon()
    {
        var options = new DurableJobOptions();
        var queue = new DurableJobQueue(factory, options, new(options), clock);
        var (capability, _) = await FeedAccount(queue: queue);
        capability.Setup(item => item.GetPlaylistTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderPlaylistTracksRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPlaylistTrackPage>.Failure(new(ProviderErrorKind.RateLimited, TimeSpan.FromMinutes(1))));
        await service.ListCardsAsync(owner);
        var claim = await queue.ClaimNextAsync("feed-fixture", [PersonalMixService.FeedPrepareJobType]);
        var completion = await new ServiceFeedPreparationJobHandler(service).ExecuteAsync(new(claim!, null!), default);
        Assert.Equal(DurableJobCompletionKind.Retry, completion.Kind);
        Assert.Equal("service-feed-unavailable", completion.ErrorCode);
        Assert.Equal(TimeSpan.FromMinutes(1), completion.RetryDelay);
    }
}
