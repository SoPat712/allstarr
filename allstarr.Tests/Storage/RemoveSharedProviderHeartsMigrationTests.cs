using allstarr.Core.Favorites;
using allstarr.Core.Jobs;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

[Trait("Lane", "ReleaseCritical")]
public sealed class RemoveSharedProviderHeartsMigrationTests
{
    private const string Before = "20261230160000_ImportedPlaylistsDropSongs";
    private const string MergeJob = "favorite.link-union";
    private const string Song = "ext-deezer-song-42";

    [Fact]
    public async Task ADatabaseWithLinkedProfilesUpgradesAndTheListenerKeepsTheirOwnHearts()
    {
        await using var database = await SqliteTestDatabase.CreateAtAsync(Before);
        await using var db = new AllstarrDbContext(database.Options);
        var listener = await SeedLinkedProfilesAsync(db);

        await db.Database.MigrateAsync();

        var rows = await db.Database.SqlQueryRaw<int>("""
            SELECT count(*) AS Value FROM provider_favorite_links UNION ALL SELECT count(*) FROM provider_favorite_link_members
            UNION ALL SELECT count(*) FROM linked_provider_favorite_states UNION ALL SELECT count(*) FROM provider_favorite_link_requests
            """).ToArrayAsync();
        Assert.Equal([1, 2, 1, 1], rows);
        Assert.Equal(0, await db.Database.SqlQueryRaw<int>("SELECT count(*) AS Value FROM pragma_foreign_key_check").SingleAsync());

        var factory = new TestDbContextFactory(database.Options);
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var execution = new ProtocolExecutionContext(ProtocolKind.Jellyfin, "home", "listener",
            new(listener, "jellyfin", "home", "listener", "Listener", false), "after-upgrade", clock.UtcNow.AddMinutes(1), default);
        var reader = new FavoriteViewReader(factory);
        Assert.Equal(Song, Assert.Single(await reader.ReadAsync(execution)).ItemId);
        await new FavoriteActionPipeline(factory, new DurableJobQueue(factory, new(), new JobPayloadPolicy(new()), clock), clock)
            .RecordAsync(new(execution, Song, FavoriteOperation.Unfavorite, "taken-back"));
        Assert.Empty(await reader.ReadAsync(execution));
    }

    [Fact]
    public async Task AnUnfinishedMergeOfTwoProfilesIsCancelledAndOtherJobsAreLeftAlone()
    {
        await using var database = await SqliteTestDatabase.CreateAtAsync(Before);
        await using var db = new AllstarrDbContext(database.Options);
        var listener = Guid.NewGuid();
        await SqliteTestDatabase.InsertHistoricalUserAsync(db, TestRows.User(listener, "listener", "Listener"));
        var states = new[] { DurableJobState.Pending, DurableJobState.Running, DurableJobState.RetryScheduled, DurableJobState.Succeeded };
        db.Jobs.AddRange(states.Select(state => Job(listener, MergeJob, state)));
        db.Jobs.Add(Job(listener, FavoriteActionPipeline.JobType, DurableJobState.Pending));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await db.Database.MigrateAsync();

        var jobs = await db.Jobs.ToArrayAsync();
        Assert.Equal(DurableJobState.Pending, jobs.Single(job => job.Type == FavoriteActionPipeline.JobType).State);
        var merges = jobs.Where(job => job.Type == MergeJob).ToDictionary(job => job.IdempotencyKey);
        Assert.Equal(DurableJobState.Succeeded, merges[$"{MergeJob}:{DurableJobState.Succeeded}"].State);
        foreach (var state in states[..3])
        {
            var merge = merges[$"{MergeJob}:{state}"];
            Assert.Equal(DurableJobState.Cancelled, merge.State);
            Assert.NotNull(merge.CompletedAt);
        }
    }

    /// <summary>Two profiles that an older version linked, with a heart accepted since and the merge still waiting.</summary>
    internal static async Task<Guid> SeedLinkedProfilesAsync(AllstarrDbContext db)
    {
        var (listener, peer, link, heart, state) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await SqliteTestDatabase.InsertHistoricalUserAsync(db, TestRows.User(listener, "listener", "Listener", instance: "home"));
        await SqliteTestDatabase.InsertHistoricalUserAsync(db, TestRows.User(peer, "peer", "Listener", backend: "subsonic", instance: "home"));
        var merge = Job(listener, MergeJob, DurableJobState.Pending);
        var accepted = Job(listener, FavoriteActionPipeline.JobType, DurableJobState.Succeeded);
        db.Jobs.AddRange(merge, accepted);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var (pair, fingerprint) = (new string('a', 64), new string('b', 64));
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO provider_favorite_links ("Id","PairKey","ConfirmedByUserId","ConfirmationVersion","CreatedAt","UnionJobId","UnionAttempt","UnionAdministratorFingerprint","Phase","ProcessedRows","SeededItems","Revision")
            VALUES ({link},{pair},{listener},1,1,{merge.Id},1,{fingerprint},0,0,0,1);
            INSERT INTO provider_favorite_link_members ("UserId","LinkId","Protocol","BackendInstanceId","BackendPrincipalId","IdentityFingerprint","ConfirmedDisplayName")
            VALUES ({listener},{link},'jellyfin','home','listener',{fingerprint},'Listener'), ({peer},{link},'subsonic','home','peer',{fingerprint},'Listener');
            INSERT INTO favorite_events ("Id","OwnerUserId","Protocol","BackendInstanceId","BackendPrincipalId","ItemId","Operation","SourceRevision","EventKey","CorrelationId","PolicySnapshotJson","JobId","State","CreatedAt","UpdatedAt","Revision","IsRealProviderIntent","SharedLinkId","SharedLifecycleVersion")
            VALUES ({heart},{listener},'jellyfin','home','listener',{Song},'Favorite','1','heart','fixture',json_object(),{accepted.Id},'Succeeded',1,1,1,1,{link},0);
            INSERT INTO favorite_states ("Id","OwnerUserId","Protocol","BackendInstanceId","ItemId","IsFavorite","LastEventId","UpdatedAt","Revision")
            VALUES ({state},{listener},'jellyfin','home',{Song},1,{heart},1,1);
            INSERT INTO linked_provider_favorite_states ("LinkId","ProviderId","ResourceKind","ExternalId","IsFavorite","LifecycleVersion","Revision","EffectiveAt","LastIntentEventId")
            VALUES ({link},'deezer','track','42',1,0,1,1,{heart});
            INSERT INTO provider_favorite_link_requests ("AdministratorUserId","RequestId","Operation","RequestHash","LinkId","JobId","Created","CreatedAt")
            VALUES ({listener},{Guid.NewGuid()},'create',{pair},{link},{merge.Id},1,1);
            """);
        return listener;
    }

    private static DurableJobRecord Job(Guid owner, string type, DurableJobState state) => new()
    {
        Id = Guid.NewGuid(),
        OwnerUserId = owner,
        ScopeKey = "fixture",
        Type = type,
        IdempotencyKey = $"{type}:{state}",
        State = state
    };
}
