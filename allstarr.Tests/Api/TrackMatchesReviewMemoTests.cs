using System.Text.Json;
using allstarr.Controllers;
using allstarr.Core.Caching;
using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

// The Matches list builds its rows from every reviewed song, which takes seconds on a large household. Paging, sorting and
// switching filters reuse those rows until something they were read from changes.
public sealed class TrackMatchesReviewMemoTests : IAsyncLifetime
{
    private readonly Guid owner = Guid.NewGuid();
    private readonly Mock<ITrackMatchRepository> repository = new(MockBehavior.Strict);
    private readonly Mock<IProtocolProviderGateway> gateway = new(MockBehavior.Strict);
    private readonly Mock<IApplicationCache> cache = new();
    private readonly TrackMatchReviewMemo memo = new(new SystemPlatformClock());
    private SqliteTestDatabase database = null!;
    private Factory factory = null!;
    private ExternalMetadataSnapshotRecord source = null!;
    private TrackMatchReviewData review = null!;
    private int reads;

    public async Task InitializeAsync()
    {
        database = await SqliteTestDatabase.CreateAsync();
        factory = new(database.Options);
        await using var db = factory.CreateDbContext();
        db.Users.Add(new()
        {
            Id = owner,
            DisplayName = "Listener",
            Enabled = true,
            BackendType = "jellyfin",
            BackendInstanceId = "fixture",
            BackendPrincipalId = "listener"
        });
        await db.SaveChangesAsync();
        source = Snapshot();
        var authority = new ManualTrackOverrideRecord
        {
            Id = Guid.NewGuid(),
            OwnerUserId = owner,
            ExternalSnapshotId = source.Id,
            SourceProviderId = source.ProviderId,
            SourceExternalIdHash = source.ExternalIdHash,
            Decision = ManualOverrideDecision.Pin,
            TargetProviderId = "deezer",
            TargetExternalId = "chosen"
        };
        review = new([source], [], [authority], [], []);
        repository.Setup(item => item.GetReviewDataAsync(new TrackMatchActor(owner, false), null, It.IsAny<string?>(), null, 5000,
                It.IsAny<CancellationToken>(), It.IsAny<string[]?>(), false))
            .Returns(async () =>
            {
                Interlocked.Increment(ref reads);
                await Task.Delay(50);
                return review;
            });
        gateway.Setup(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["deezer"]);
    }

    public Task DisposeAsync() => database.DisposeAsync().AsTask();

    [Fact]
    public async Task PagesSortsAndFiltersShareOneReadUntilAMatchChanges()
    {
        await Task.WhenAll(List(), List(page: 2));
        await List(state: "manual_matches");
        await List(sort: "title");
        Assert.Equal(1, reads);

        await using (var db = factory.CreateDbContext())
        {
            db.ExternalMetadataSnapshots.Add(Snapshot());
            await db.SaveChangesAsync();
        }
        await List();
        Assert.Equal(2, reads);

        await List(search: "Source");
        Assert.Equal(3, reads);
    }

    [Fact]
    public async Task KeptRowsFillInTheTargetAgainForEachRequest()
    {
        cache.SetupSequence(item => item.GetStringAsync(CacheKeyBuilder.BuildPlaybackMetadataKey("deezer", "chosen")))
            .ReturnsAsync((string?)null)
            .ReturnsAsync("""{"metadata":{"title":"Chosen title","artist":"Chosen artist"}}""");

        var first = (await List()).GetProperty("matches")[0].GetProperty("target");
        var second = (await List()).GetProperty("matches")[0].GetProperty("target");

        Assert.Equal(1, reads);
        Assert.Equal(JsonValueKind.Null, first.GetProperty("title").ValueKind);
        Assert.Equal("Chosen title", second.GetProperty("title").GetString());
        Assert.Equal("deezer", second.GetProperty("providerId").GetString());
        Assert.Equal("chosen", second.GetProperty("externalId").GetString());
    }

    private async Task<JsonElement> List(int page = 1, string? state = null, string? sort = null, string? search = null)
    {
        var http = new DefaultHttpContext();
        http.Items[AdminAuthSessionService.HttpContextSessionItemKey] = new AdminAuthSession
        {
            SessionId = "fixture",
            UserId = "listener",
            UserName = "Listener",
            IsAdministrator = false,
            BackendType = "jellyfin",
            BackendInstanceId = "fixture",
            AllstarrUserId = owner,
            JellyfinAccessToken = "fixture",
            ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
        };
        var controller = new TrackMatchesController(repository.Object, gateway.Object, new(factory, new SystemPlatformClock()),
            factory, null!, null!, new TrackMatchDecisionEngine(), null!, applicationCache: cache.Object, reviewMemo: memo)
        { ControllerContext = new() { HttpContext = http } };
        var result = Assert.IsType<OkObjectResult>(await controller.List(state: state, search: search, sort: sort, page: page, pageSize: 1));
        return JsonSerializer.SerializeToElement(result.Value);
    }

    private ExternalMetadataSnapshotRecord Snapshot() => new()
    {
        Id = Guid.NewGuid(),
        OwnerUserId = owner,
        ProviderId = "spotify",
        ResourceKind = "track",
        Protocol = "jellyfin",
        BackendInstanceId = "fixture",
        BackendPrincipalId = "listener",
        ExternalIdHash = Convert.ToHexStringLower(Guid.NewGuid().ToByteArray()) + new string('a', 32),
        SnapshotVersion = 1,
        PayloadSha256 = new string('c', 64),
        ProviderRevision = "fixture",
        CorrelationId = "fixture",
        RetrievedAt = DateTimeOffset.UtcNow,
        PayloadJson = """{"title":"Source title","artist":"Source artist","album":"Source album"}"""
    };

    private sealed class Factory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }
}
