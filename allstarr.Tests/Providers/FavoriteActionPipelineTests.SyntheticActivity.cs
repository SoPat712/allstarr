using allstarr.Core.Favorites;
using allstarr.Core.Identity;
using allstarr.Core.Jobs;
using allstarr.Core.Protocols;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed partial class FavoriteActionPipelineTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SyntheticActivity_HeartsDoNotCreateOrExecuteAutomaticDownloads(bool designateAfterAcceptance)
    {
        if (!designateAfterAcceptance)
        {
            await using var before = _factory.CreateDbContext();
            (await before.Users.SingleAsync(item => item.Id == _userId)).IsSynthetic = true;
            await before.SaveChangesAsync();
        }
        await _pipeline.RecordAsync(Request(FavoriteOperation.Favorite, "synthetic-heart") with { ItemId = "ext-deezer-song-42" });
        await using (var db = _factory.CreateDbContext())
        {
            if (!designateAfterAcceptance)
                Assert.DoesNotContain(await db.FavoriteActions.ToArrayAsync(), action => action.ActionType == "download");
            (await db.Users.SingleAsync(item => item.Id == _userId)).IsSynthetic = true;
            await db.SaveChangesAsync();
        }
        var downloads = new List<string>();
        var handler = new FavoriteActionJobHandler(_factory, [new RecordingExecutor("download", downloads)], _clock);
        var claim = await _jobs.ClaimNextAsync("synthetic-heart", [FavoriteActionPipeline.JobType]);
        var result = await handler.ExecuteAsync(new(claim!, EmptyServices.Instance), default);
        Assert.Equal(DurableJobCompletionKind.Succeeded, result.Kind);
        Assert.Empty(downloads);
        await using var verify = _factory.CreateDbContext();
        Assert.True((await verify.FavoriteStates.SingleAsync()).IsFavorite);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SyntheticActivity_FavoritesRemainFunctionalWithoutDownloads(bool synthetic)
    {
        await using (var db = _factory.CreateDbContext())
        {
            (await db.Users.SingleAsync(item => item.Id == _userId)).IsSynthetic = synthetic;
            await db.SaveChangesAsync();
        }
        var downloads = new List<string>();
        var handler = new FavoriteActionJobHandler(_factory, [new RecordingExecutor("download", downloads)], _clock);
        foreach (var operation in new[] { FavoriteOperation.Favorite, FavoriteOperation.Unfavorite })
        {
            var accepted = await _pipeline.RecordAsync(Request(operation, operation.ToString()) with
            {
                ItemId = "ext-fixture-song-track-1"
            });
            var claim = await _jobs.ClaimNextAsync("exclusion", [FavoriteActionPipeline.JobType]);
            Assert.NotNull(claim);
            var result = await handler.ExecuteAsync(new(claim!, EmptyServices.Instance), default);
            Assert.Equal(DurableJobCompletionKind.Succeeded, result.Kind);
            await _jobs.CompleteAsync(claim!, result);
            Assert.True(accepted.Created);
            await using var db = _factory.CreateDbContext();
            Assert.Equal(operation == FavoriteOperation.Favorite, (await db.Set<FavoriteStateRecord>().SingleAsync()).IsFavorite);
        }
        Assert.Equal(synthetic ? 0 : 1, downloads.Count);
    }

    [Fact]
    public async Task SyntheticActivity_AcceptedHeartKeepsWhetherItWasReal()
    {
        await _pipeline.RecordAsync(Request(FavoriteOperation.Favorite, "real-heart") with { ItemId = "ext-deezer-song-42" });
        await using var db = _factory.CreateDbContext();
        (await db.FavoriteEvents.SingleAsync()).IsRealProviderIntent = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        var error = await Assert.ThrowsAsync<SqliteException>(() =>
            db.Database.ExecuteSqlRawAsync("UPDATE favorite_events SET \"IsRealProviderIntent\"=0"));
        Assert.Contains("CK_favorite_event_scope_immutable", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SyntheticActivity_ReturningToTheSameRealIdentityAcceptsANewHeart(bool replacement)
    {
        const string temporary = "temporary-principal";
        var request = Request(FavoriteOperation.Favorite, "unchanged") with { ItemId = "ext-deezer-song-42" };
        var original = await _pipeline.RecordAsync(request);
        await ChangeIdentityAsync(replacement ? temporary : "backend-user", !replacement);
        await _pipeline.RecordAsync(replacement ? request with
        {
            ExecutionContext = new(ProtocolKind.Jellyfin, "jellyfin-main", temporary,
                new AllstarrPrincipal(_userId, "jellyfin", "jellyfin-main", temporary, "Favorite user", false),
                "replacement", _clock.UtcNow.AddMinutes(1), default)
        } : request);
        await using (var db = _factory.CreateDbContext())
        {
            (await db.FavoriteStates.SingleAsync()).DisplayMetadataJson = "{}";
            await db.SaveChangesAsync();
        }
        await ChangeIdentityAsync("backend-user", false);

        var restored = await _pipeline.RecordAsync(request);

        Assert.True(restored.Created);
        Assert.NotEqual(original.EventId, restored.EventId);
        Assert.False((await _pipeline.RecordAsync(request)).Created);
        await using var saved = _factory.CreateDbContext();
        Assert.True((await saved.FavoriteEvents.SingleAsync(item => item.Id == restored.EventId)).IsRealProviderIntent);
        var state = await saved.FavoriteStates.SingleAsync();
        Assert.Equal(restored.EventId, state.LastEventId);
        // Details another principal saved are not this one's to see.
        Assert.Equal(replacement ? null : "{}", state.DisplayMetadataJson);

        async Task ChangeIdentityAsync(string principal, bool synthetic)
        {
            await using var db = _factory.CreateDbContext();
            var user = await db.Users.SingleAsync(item => item.Id == _userId);
            user.BackendPrincipalId = principal;
            user.IsSynthetic = synthetic;
            await db.SaveChangesAsync();
        }
    }
}
