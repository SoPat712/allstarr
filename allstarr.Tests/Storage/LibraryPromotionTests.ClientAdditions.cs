using System.Text.Json;
using allstarr.Core.ClientApi;
using allstarr.Providers.Contracts;
using allstarr.Core.Enrichment;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;
using Moq;
using allstarr.Core.ClientEvents;
using allstarr.Core.Favorites;
using allstarr.Controllers.ClientApiV2;
using allstarr.Core.ClientApiV2;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Tests;

public sealed partial class LibraryPromotionTests
{
    [Theory]
    [InlineData("ext-spotify-song-track", "song", true)]
    [InlineData("ext-source-album-release", "album", false)]
    public async Task ClientApi_AdditionsRetainTheRequestedItemInResponsesAndEvents(string itemId, string unit, bool direct)
    {
        await SetPromotionRoleAsync(false, direct);
        using var hub = new ClientEventHub(new() { CoalesceWindow = TimeSpan.Zero });
        using var listener = hub.Subscribe(owner, "listener")!;
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "source", "release"))
            .ReturnsAsync(new allstarr.Models.Domain.Album { Songs = [new() { Id = recordingId.ToString() }] });
        var additions = ClientAdditions(RequestService(clientEvents: hub), gateway.Object);

        var added = await additions.AddAsync(Context, new(itemId, unit));

        Assert.Equal(itemId, added.RequestedItemId);
        Assert.Null(added.LibraryItemId);
        Assert.Equal(itemId, Assert.Single(await ClientAdditions(RequestService()).ListAsync(Context)).RequestedItemId);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var update = JsonSerializer.Deserialize<JsonElement>((await listener.ReadAsync(timeout.Token))!.Json);
        Assert.Equal(itemId, update.GetProperty("requestedItemId").GetString());
        Assert.False(update.TryGetProperty("libraryItemId", out _));
    }

    [Fact]
    public async Task ClientApi_AdditionKeysReplayCurrentStateArePersonalAndExpire()
    {
        await SetPromotionRoleAsync(false, false);
        var additions = ClientAdditions(RequestService());
        var request = new AddClientLibraryItem("ext-spotify-song-track", "song");
        var first = await additions.AddIdempotentAsync(Context, request, "tap");
        Assert.False(first.Replayed);
        await additions.CancelAsync(Context, first.Addition.Id);
        var replay = await ClientAdditions(RequestService()).AddIdempotentAsync(Context, request, "tap");
        Assert.True(replay.Replayed);
        Assert.Equal(first.Addition.Id, replay.Addition.Id);
        Assert.Equal("cancelled", replay.Addition.State);
        var other = await AddPromotionUserAsync(false);
        Assert.NotEqual(first.Addition.Id, (await additions.AddIdempotentAsync(other, request, "tap")).Addition.Id);
        await Assert.ThrowsAsync<PromotionException>(() => additions.AddIdempotentAsync(Context, request with { Unit = "album" }, "tap"));
        await Assert.ThrowsAsync<PromotionException>(() => additions.AddIdempotentAsync(Context, request with { ItemId = "ext-other-song-track" }, "tap"));
        await using (var db = factory.CreateDbContext())
        {
            foreach (var receipt in await db.AuditEvents.Where(item => item.Action == "library-addition.accepted").ToArrayAsync())
                receipt.CreatedAt = DateTimeOffset.UtcNow.AddHours(-25);
            await db.SaveChangesAsync();
        }
        var expired = await additions.AddIdempotentAsync(Context, request with { Unit = "album" }, "tap");
        Assert.False(expired.Replayed);
        Assert.NotEqual(first.Addition.Id, expired.Addition.Id);
    }

    [Fact]
    public async Task ClientApi_AdditionKeyIsSavedWithAcceptanceBeforePublishing()
    {
        var events = new Mock<IClientEventPublisher>();
        events.Setup(item => item.Publish(owner, It.IsAny<ClientEvent>(), null)).Throws(new IOException("Connection closed."));
        var request = new AddClientLibraryItem("ext-spotify-song-track", "song");
        await Assert.ThrowsAsync<IOException>(() => ClientAdditions(RequestService(clientEvents: events.Object))
            .AddIdempotentAsync(Context, request, "tap"));

        var replay = await ClientAdditions(RequestService()).AddIdempotentAsync(Context, request, "tap");

        Assert.True(replay.Replayed);
        await using var db = factory.CreateDbContext();
        Assert.Equal((await db.Set<PromotionRunRecord>().SingleAsync()).Id, replay.Addition.Id);
    }

    [Fact]
    public async Task ClientApi_AdditionPostReturnsAcceptedThenOkAndConflictsForChangedBody()
    {
        await SetPromotionRoleAsync(false, false);
        var http = new DefaultHttpContext();
        http.Items[ProtocolExecutionContextFactory.HttpContextItemKey] = Context;
        var endpoints = new V2LibraryEndpoints(null!, null!, null!, ClientAdditions(RequestService()), null!, null!);
        var controller = new LibraryAdditionsController(endpoints) { ControllerContext = new() { HttpContext = http } };
        V2AddLibraryItem Request(string unit) => new() { ItemId = V2Ids.Track(recordingId), Unit = unit };
        var first = Assert.IsType<ObjectResult>(await controller.Add(Request("song"), "tap"));
        Assert.Equal(202, first.StatusCode);
        var replay = Assert.IsType<ObjectResult>(await controller.Add(Request("song"), "tap"));
        Assert.Equal(200, replay.StatusCode);
        Assert.Equal(Assert.IsType<V2LibraryAddition>(first.Value).Id, Assert.IsType<V2LibraryAddition>(replay.Value).Id);
        Assert.Equal(409, Assert.IsAssignableFrom<Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult>(
            await controller.Add(Request("album"), "tap")).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClientApi_AdditionsKeepDistinctRequestedRowsWhenAcquisitionIsShared(bool direct)
    {
        await SetPromotionRoleAsync(false, direct);
        var additions = ClientAdditions(RequestService());
        var first = await additions.AddAsync(Context, new("ext-spotify-song-track", "song"));
        var second = await additions.AddAsync(Context, new($"ext-allstarr-song-{recordingId:D}", "song"));
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal("ext-spotify-song-track", first.RequestedItemId);
        Assert.Equal($"ext-allstarr-song-{recordingId:D}", second.RequestedItemId);
        var saved = await additions.ListAsync(Context);
        Assert.Contains(saved, item => item.RequestedItemId == first.RequestedItemId);
        Assert.Contains(saved, item => item.RequestedItemId == second.RequestedItemId);
        await using var db = factory.CreateDbContext();
        Assert.Equal(direct ? 1 : 0, await db.Set<PromotionRunRecord>().CountAsync());
    }

    [Theory]
    [InlineData(true, "song")]
    [InlineData(false, "album")]
    public async Task ClientApi_AdditionsReuseApprovalRulesAndCancel(bool direct, string unit)
    {
        await SetPromotionRoleAsync(false, direct);
        var batch = RequestService();
        var additions = ClientAdditions(batch);
        var added = await additions.AddAsync(Context, new("ext-allstarr-song-" + recordingId, unit));
        Assert.Equal(unit, added.Unit);
        Assert.Equal(direct ? "adding" : "waitingForApproval", added.State);
        Assert.Equal(added.Id, (await additions.AddAsync(Context, new("ext-allstarr-song-" + recordingId, unit))).Id);
        Assert.Equal(added.Id, Assert.Single(await additions.ListAsync(Context)).Id);
        var other = await AddPromotionUserAsync(true);
        Assert.Empty(await additions.ListAsync(other));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => additions.CancelAsync(other, added.Id));
        Assert.Equal("cancelled", (await additions.CancelAsync(Context, added.Id)).State);
        Assert.Equal("cancelled", Assert.Single(await additions.ListAsync(Context)).State);
        await using var db = factory.CreateDbContext();
        var json = direct ? (await db.Set<PromotionRunRecord>().SingleAsync()).RequestJson :
            (await db.PromotionRequests.SingleAsync()).RequestJson;
        Assert.Equal(unit, JsonSerializer.Deserialize<PromoteSongRequest>(json)!.Unit);
    }

    [Fact]
    public async Task ClientApi_AdditionsReadTheSavedUnitOfEarlierPromotions()
    {
        await new PromotionProfiles(factory).SaveMineAsync(Context, new() { NamingConfirmed = true, DefaultUnit = "song" });
        var batch = RequestService();
        await batch.StartAsync(Context, Request());
        Assert.Equal("song", Assert.Single(await ClientAdditions(batch).ListAsync(Context)).Unit);
    }

    [Fact]
    public async Task ClientApi_AdditionsShowApprovalDeclineAndCompletion()
    {
        await SetPromotionRoleAsync(false, false);
        var administrator = await AddPromotionUserAsync(true);
        var batch = RequestService();
        var additions = ClientAdditions(batch);
        var pending = await additions.AddAsync(Context, new(recordingId.ToString(), "song"));
        await batch.DeclineRequestAsync(administrator, pending.Id, "Please choose the original release.");
        var declined = Assert.Single(await additions.ListAsync(Context));
        Assert.Equal("declined", declined.State);
        Assert.Contains("original release", declined.Reason);
        var next = await additions.AddAsync(Context, new(recordingId.ToString(), "song"));
        var approved = await batch.ApproveRequestAsync(administrator, next.Id);
        Assert.Equal("adding", (await additions.ListAsync(Context)).Single(item => item.Id == next.Id).State);
        await using (var db = factory.CreateDbContext())
        {
            var run = await db.Set<PromotionRunRecord>().SingleAsync(item => item.Id == approved.RunId);
            run.Outcome = "Needs review";
            await db.SaveChangesAsync();
        }
        Assert.Equal("needsLook", (await additions.ListAsync(Context)).Single(item => item.Id == next.Id).State);
        await using (var db = factory.CreateDbContext())
        {
            var run = await db.Set<PromotionRunRecord>().SingleAsync(item => item.Id == approved.RunId);
            run.Outcome = "Placed";
            var plan = System.Text.Json.Nodes.JsonNode.Parse(run.PlanJson)!;
            plan["Tracks"]![0]!["Outcome"] = "Placed";
            run.PlanJson = plan.ToJsonString();
            await db.SaveChangesAsync();
        }
        Assert.Equal("done", (await additions.ListAsync(Context)).Single(item => item.Id == next.Id).State);
    }

    [Fact]
    public async Task ClientApi_AddAlbumResolvesItsRepresentativeSongAndRejectsOtherUnits()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "source", "release"))
            .ReturnsAsync(new allstarr.Models.Domain.Album
            {
                Songs = [new() { Id = recordingId.ToString(), Title = "Song", Album = "Album" }]
            });
        var additions = ClientAdditions(RequestService(), gateway.Object);
        Assert.Equal("album", (await additions.AddAsync(Context, new("ext-source-album-release", "album"))).Unit);
        await Assert.ThrowsAsync<ArgumentException>(() => additions.AddAsync(Context, new("ext-source-album-release", "song")));
        await Assert.ThrowsAsync<ArgumentException>(() => additions.AddAsync(Context, new(recordingId.ToString(), "playlist")));
        gateway.VerifyAll();
    }

    [Fact]
    public async Task ClientApi_ASongNobodyHasPlayedYetIsAddedFromItsService()
    {
        // Straight from search: the service song has no recording until it is remembered, as playing it would.
        await SetPromotionRoleAsync(false, true);
        var remembered = 0;
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.RememberTrackAsync(It.IsAny<ProtocolExecutionContext>(), "ext-deezer-song-unplayed"))
            .Callback(() => remembered++).Returns(Task.CompletedTask);
        var identities = new Mock<allstarr.Core.Matching.ITrackIdentityService>();
        identities.Setup(item => item.ResolveRecordingAsync(It.IsAny<ProviderActorContext>(), "ext-deezer-song-unplayed", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => remembered > 0 ? new allstarr.Core.Matching.CanonicalRecordingIdentity(recordingId, owner, null, null, 0) : null);
        var additions = ClientAdditions(RequestService(), gateway.Object, identities.Object);

        var added = await additions.AddAsync(Context, new("ext-deezer-song-unplayed", "song"));

        Assert.Equal("adding", added.State);
        Assert.Equal("ext-deezer-song-unplayed", added.RequestedItemId);
        Assert.Equal($"ext-allstarr-song-{recordingId:D}", added.ItemId);
        Assert.Equal(1, remembered);
        // A song its service does not know is still not found.
        await Assert.ThrowsAsync<KeyNotFoundException>(() => additions.AddAsync(Context, new("ext-deezer-song-missing", "song")));
    }

    [Fact]
    public async Task ClientApi_AnAddWhoseLibraryPermissionsCannotBeReadIsUnavailableNotMissing()
    {
        // The listener's request ran out of time before the media server said which libraries they may open.
        await SetPromotionRoleAsync(false, true);
        var access = new Mock<IBackendLibraryAccessResolver>();
        access.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendLibraryAccess.Unavailable);
        var identities = new Mock<allstarr.Core.Matching.ITrackIdentityService>();
        identities.Setup(item => item.ResolveRecordingAsync(It.IsAny<ProviderActorContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new allstarr.Core.Matching.CanonicalRecordingIdentity(recordingId, owner, null, null, 0));
        var additions = new ClientLibraryAdditions(factory, RequestService(), new PromotionProfiles(factory), roots, identities.Object,
            access.Object, Mock.Of<IProtocolProviderGateway>());

        await Assert.ThrowsAsync<HttpRequestException>(() => additions.AddAsync(Context, new($"ext-allstarr-song-{recordingId:D}", "song")));
    }

    [Fact]
    public async Task PromotionStart_IsNotHeldUpByAnotherAdditionsPass()
    {
        // The first addition's pass waits in its download, as a long album does, while a second one is added.
        await SetPromotionRoleAsync(true, false);
        var other = Guid.CreateVersion7();
        var catalog = new Mock<IPromotionCatalog>();
        foreach (var id in new[] { recordingId, other })
            catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), id, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new[] { new Song { CanonicalRecordingId = id, Title = "Song " + id, Artist = "Artist", Album = "Album " + id, Year = 2022, Track = 1 } });
        var acquiring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(), It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                acquiring.TrySetResult();
                await release.Task;
                return new PromotionAcquisitionResult(null, true, "Waiting for download.");
            });
        var batch = BatchService(catalog.Object, acquisition.Object);
        var first = await batch.StartAsync(Context, Request("first") with { Unit = "song", ArtifactId = Guid.Empty });
        var pass = ExecuteBatchAsync(batch);
        try
        {
            await acquiring.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = await batch.StartAsync(Context, new PromoteSongRequest(other, Guid.Empty, rootId, "music", "second") { Unit = "song" })
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotEqual(first.Id, second.Id);
        }
        finally
        {
            release.TrySetResult();
            await pass;
        }
    }

    [Fact]
    public async Task PromotionStart_LooksUpTwoReleasesAtOnce()
    {
        // Each release lookup goes on only once both have started, so lookups taken one at a time would never finish.
        await SetPromotionRoleAsync(true, false);
        var other = Guid.CreateVersion7();
        var started = 0;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new Mock<IPromotionCatalog>();
        foreach (var id in new[] { recordingId, other })
            catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), id, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    if (Interlocked.Increment(ref started) == 2) both.TrySetResult();
                    await both.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    return (IReadOnlyList<Song>)[new Song { CanonicalRecordingId = id, Title = "Song " + id, Artist = "Artist", Album = "Album " + id, Year = 2022, Track = 1 }];
                });
        var batch = BatchService(catalog.Object, Mock.Of<IPromotionAcquisition>());

        var runs = await Task.WhenAll(
            batch.StartAsync(Context, Request("first") with { Unit = "song", ArtifactId = Guid.Empty }),
            batch.StartAsync(Context, new PromoteSongRequest(other, Guid.Empty, rootId, "music", "second") { Unit = "song" }));

        Assert.NotEqual(runs[0].Id, runs[1].Id);
    }

    private ClientLibraryAdditions ClientAdditions(LibraryPromotionService promotions, IProtocolProviderGateway? gateway = null,
        allstarr.Core.Matching.ITrackIdentityService? identities = null)
    {
        if (identities == null)
        {
            var known = new Mock<allstarr.Core.Matching.ITrackIdentityService>();
            known.Setup(item => item.ResolveRecordingAsync(It.IsAny<ProviderActorContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new allstarr.Core.Matching.CanonicalRecordingIdentity(recordingId, owner, null, null, 0));
            identities = known.Object;
        }
        return new(factory, promotions, new PromotionProfiles(factory), roots, identities,
            new TestBackendLibraryAccess(factory, "music"), gateway ?? Mock.Of<IProtocolProviderGateway>());
    }

    [Fact]
    public async Task FavoriteAddition_UsesSongUnitApprovalAndStableRetryKey()
    {
        await SetPromotionRoleAsync(false, false);
        var batch = RequestService();
        var executor = new FavoriteLibraryAdditionExecutor(ClientAdditions(batch));
        var favorite = new FavoriteEventRecord
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = owner,
            Protocol = "jellyfin",
            BackendInstanceId = "backend",
            BackendPrincipalId = "principal",
            ItemId = recordingId.ToString(),
            CorrelationId = "heart-addition"
        };
        Assert.True((await executor.ExecuteAsync(favorite, new(), 1, default)).Succeeded);
        Assert.True((await executor.ExecuteAsync(favorite, new(), 2, default)).Succeeded);
        await using var db = factory.CreateDbContext();
        var request = Assert.Single(await db.PromotionRequests.ToArrayAsync());
        Assert.Equal("song", request.Unit);
        Assert.Equal("pending", request.State);
        Assert.Empty(await db.Set<PromotionRunRecord>().ToArrayAsync());
        var administrator = await AddPromotionUserAsync(true);
        await batch.DeclineRequestAsync(administrator, request.Id, null);
        Assert.True((await executor.ExecuteAsync(favorite, new(), 3, default)).Succeeded);
        Assert.Equal(1, await db.PromotionRequests.CountAsync());
    }

    [Fact]
    public async Task ClientApi_AdditionEventsFollowOwnersThroughApprovalAndCancellation()
    {
        await SetPromotionRoleAsync(false, false);
        var administrator = await AddPromotionUserAsync(true);
        using var hub = new ClientEventHub(new() { CoalesceWindow = TimeSpan.Zero });
        using var listener = hub.Subscribe(owner, "listener")!;
        using var admin = hub.Subscribe(administrator.Principal!.UserId, "administrator")!;
        var batch = RequestService(clientEvents: hub);
        var additions = ClientAdditions(batch);
        var pending = await additions.AddAsync(Context, new(recordingId.ToString(), "song"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var created = await listener.ReadAsync(timeout.Token);
        Assert.Equal("libraryRequest.updated", created!.Type);
        Assert.Contains("waitingForApproval", created.Json);
        Assert.Equal(0, admin.PendingCount);
        await batch.ApproveRequestAsync(administrator, pending.Id);
        Assert.Equal("libraryAddition.updated", (await listener.ReadAsync(timeout.Token))!.Type);
        Assert.Contains("adding", (await listener.ReadAsync(timeout.Token))!.Json);
        Assert.Equal(0, admin.PendingCount);
        Assert.Equal("cancelled", (await additions.CancelAsync(Context, pending.Id)).State);
        var updates = new[] { (await listener.ReadAsync(timeout.Token))!, (await listener.ReadAsync(timeout.Token))! };
        Assert.Contains(updates, item => item.Type == "libraryAddition.updated" && item.Json.Contains("cancelled", StringComparison.Ordinal));
        Assert.Contains(updates, item => item.Type == "libraryRequest.updated" && item.Json.Contains("cancelled", StringComparison.Ordinal));
        Assert.Equal(0, admin.PendingCount);
        var declined = await additions.AddAsync(Context, new(recordingId.ToString(), "album"));
        await batch.DeclineRequestAsync(administrator, declined.Id, "Choose another release.");
        Assert.Contains("declined", (await listener.ReadAsync(timeout.Token))!.Json);
        Assert.Equal(0, admin.PendingCount);
    }
}
