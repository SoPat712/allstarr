using System.Text.Json;
using allstarr.Controllers;
using allstarr.Providers.Contracts;
using allstarr.Core.Jobs;
using allstarr.Core.Playlists;
using allstarr.Core.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed partial class PlaylistOrchestrationIntegrationTests
{
    [Fact]
    public async Task DashboardLinkKeepsItsNameAndAnswersWhileItsFirstSyncWaitsOrRuns()
    {
        var controller = FirstSyncController();
        var id = await CreateDashboardLinkAsync(controller, "road-trip", "Road Trip");
        var job = await InitialJobAsync(id);

        var listed = ListedLink(await controller.List(default), id);
        Assert.Equal("Road Trip", listed.GetProperty("name").GetString());
        Assert.Equal(0, listed.GetProperty("trackCount").GetInt32());
        Assert.Equal("queued", listed.GetProperty("firstSync").GetProperty("state").GetString());
        Assert.Equal(job.AvailableAt, listed.GetProperty("firstSync").GetProperty("scheduledAt").GetDateTimeOffset());

        var details = await DetailsAsync(controller, id);
        Assert.Equal(id, details.GetProperty("id").GetGuid());
        Assert.Equal("Road Trip", details.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, details.GetProperty("snapshotId").ValueKind);
        Assert.Equal(JsonValueKind.Null, details.GetProperty("trackCount").ValueKind);
        Assert.Equal(JsonValueKind.Null, details.GetProperty("playableCount").ValueKind);
        Assert.Equal(0, details.GetProperty("tracks").GetArrayLength());
        Assert.Equal("queued", details.GetProperty("firstSync").GetProperty("state").GetString());
        var missing = Assert.IsType<ConflictObjectResult>(await controller.ExportMissingSongs(id, "json"));
        Assert.Contains("playlist_not_synced", JsonSerializer.Serialize(missing.Value), StringComparison.Ordinal);

        await SetJobAsync(job.Id, DurableJobState.Running, null);
        var running = (await DetailsAsync(controller, id)).GetProperty("firstSync");
        Assert.Equal("running", running.GetProperty("state").GetString());
        Assert.Equal(_now, running.GetProperty("startedAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task FailedFirstSyncIsShownWithItsFailureCodeInsteadOfMissing()
    {
        var controller = FirstSyncController();
        var id = await CreateDashboardLinkAsync(controller, "broken-source", null);
        await SetJobAsync((await InitialJobAsync(id)).Id, DurableJobState.Failed, "source_unavailable");

        var listed = ListedLink(await controller.List(default), id);
        Assert.Equal("Playlist", listed.GetProperty("name").GetString());
        Assert.Equal("failed", listed.GetProperty("firstSync").GetProperty("state").GetString());
        var details = await DetailsAsync(controller, id);
        var firstSync = details.GetProperty("firstSync");
        Assert.Equal("failed", firstSync.GetProperty("state").GetString());
        Assert.Equal("source_unavailable", firstSync.GetProperty("failureCode").GetString());
        Assert.Equal(_now, firstSync.GetProperty("failedAt").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, firstSync.GetProperty("scheduledAt").ValueKind);
    }

    [Fact]
    public async Task PublishedSnapshotNameReplacesTheNameKeptBeforeTheFirstSync()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var link = await db.PlaylistLinks.SingleAsync(item => item.Id == _link);
            db.ExternalMetadataSnapshots.Add(PlaylistFirstSync.NameMarker(link, "Name before sync", "principal", "correlation", _now)!);
            await db.SaveChangesAsync();
        }
        var controller = FirstSyncController();
        var before = ListedLink(await controller.List(default), _link);
        Assert.Equal("Name before sync", before.GetProperty("name").GetString());
        Assert.Equal("notSynced", before.GetProperty("firstSync").GetProperty("state").GetString());

        _source.Snapshot = Snapshot("first-sync", Entry(0, "one", "source-1", "One"));
        await _service.RunAsync(Context(), new(_link, 1));

        var after = ListedLink(await controller.List(default), _link);
        Assert.Equal("Provider Mix", after.GetProperty("name").GetString());
        Assert.Equal(1, after.GetProperty("trackCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, after.GetProperty("firstSync").ValueKind);
    }

    [Fact]
    public async Task ListenerWaitsBetweenUpdatesOfAPlaylistByHand()
    {
        Assert.True(_service.MayUpdateByHand(_link));

        var refused = Assert.IsType<ObjectResult>(await FirstSyncController().Refresh(_link, default));

        Assert.Equal(StatusCodes.Status429TooManyRequests, refused.StatusCode);
        Assert.Equal(0, _source.CollectCalls);
        Assert.True(_service.MayUpdateByHand(Guid.NewGuid()));
    }

    private async Task<Guid> CreateDashboardLinkAsync(PlaylistLinksController controller, string sourceId, string? name)
    {
        var created = JsonSerializer.SerializeToElement(Assert.IsType<CreatedAtActionResult>(await controller.Create(
            new(_account, "fixture", sourceId, "jellyfin", "backend", "hybrid", "reconcile", Name: name), default)).Value);
        return created.GetProperty("id").GetGuid();
    }

    private async Task<DurableJobRecord> InitialJobAsync(Guid linkId)
    {
        await using var db = await _factory.CreateDbContextAsync();
        return await db.Jobs.AsNoTracking().SingleAsync(item => item.IdempotencyKey == $"initial-import:{linkId:N}");
    }

    private async Task SetJobAsync(Guid jobId, DurableJobState state, string? errorCode)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var job = await db.Jobs.SingleAsync(item => item.Id == jobId);
        job.State = state;
        job.StartedAt = _now;
        job.LastErrorCode = errorCode;
        job.CompletedAt = state == DurableJobState.Failed ? _now : null;
        await db.SaveChangesAsync();
    }

    private static JsonElement ListedLink(IActionResult result, Guid id) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value).GetProperty("playlistLinks")
            .EnumerateArray().Single(item => item.GetProperty("id").GetGuid() == id);

    private static async Task<JsonElement> DetailsAsync(PlaylistLinksController controller, Guid id) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await controller.Details(id, "resolved", default)).Value);

    private PlaylistLinksController FirstSyncController()
    {
        var clock = new TestClock(_now);
        var options = new DurableJobOptions();
        var persistence = new PlaylistPersistenceService(_factory, new(_factory), clock, _trackMatches,
            new TestBackendLibraryAccess(_factory, "music"));
        var controller = new PlaylistLinksController(_factory, persistence,
            new(_factory, new TestBackendLibraryAccess(_factory, "music")), _trackMatches, _service,
            new DurableJobQueue(_factory, options, new JobPayloadPolicy(options), clock),
            new ProviderPlaylistUpdateService(_factory, new ProviderRegistry([]), null!, null!, clock, null!),
            null!, null!, null!, null!, null!, clock, null!, new(_factory, clock), null!, null!, null!, null!);
        controller.ControllerContext = new() { HttpContext = new DefaultHttpContext() };
        controller.HttpContext.SignIn(_user, userId: "principal", name: "Owner", instance: "backend");
        return controller;
    }
}
