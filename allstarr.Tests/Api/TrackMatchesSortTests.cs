using System.Text.Json;
using allstarr.Controllers;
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

// The Matches table sorts from its column headers: song title, where the song plays from, and how sure the match is.
public sealed class TrackMatchesSortTests : IAsyncLifetime
{
    private readonly Guid owner = Guid.NewGuid();
    private readonly Mock<ITrackMatchRepository> repository = new();
    private readonly Mock<IProtocolProviderGateway> gateway = new();
    private SqliteTestDatabase database = null!;
    private Factory factory = null!;
    private TrackMatchReviewData review = null!;

    private delegate bool TryGetProvider(string providerId, out ProviderDescriptor? descriptor);

    public async Task InitializeAsync()
    {
        database = await SqliteTestDatabase.CreateAsync();
        factory = new(database.Options);
        await using (var db = factory.CreateDbContext())
        {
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
        }
        var track = new LibraryTrackRecord
        {
            Id = Guid.NewGuid(),
            OwnerUserId = owner,
            Protocol = "jellyfin",
            BackendInstanceId = "fixture",
            BackendLibraryId = "music",
            BackendItemId = "local-track",
            Title = "Charlie",
            Artist = "Local artist"
        };
        var bravo = Source("Bravo", 'b');
        var alpha = Source("Alpha", 'a');
        var charlie = Source("Charlie", 'c');
        var delta = Source("Delta", 'd');
        review = new([bravo, alpha, charlie, delta], [],
            [Pin(bravo, "deezer"), Pin(alpha, "qobuz"), Pin(charlie, libraryTrackId: track.Id)], [track], []);
        repository.Setup(item => item.GetReviewDataAsync(It.IsAny<TrackMatchActor>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<Guid?>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<string[]?>(), It.IsAny<bool>()))
            .ReturnsAsync(() => review);
        gateway.Setup(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["deezer", "qobuz"]);
    }

    public Task DisposeAsync() => database.DisposeAsync().AsTask();

    [Fact]
    [Trait("Category", "Sqlite")]
    public async Task TitleSortsBothWays()
    {
        Assert.Equal(["Alpha", "Bravo", "Charlie", "Delta"], await Titles("title"));
        Assert.Equal(["Delta", "Charlie", "Bravo", "Alpha"], await Titles("title_desc"));
    }

    [Fact]
    [Trait("Category", "Sqlite")]
    public async Task PlaysAsSortsByTheNameTheServiceShowsAndKeepsUnmatchedSongsLast()
    {
        // Air (qobuz), then the media server for the library song, then Wave (deezer): names, not ids, decide.
        Assert.Equal(["Alpha", "Charlie", "Bravo", "Delta"], await Titles("plays"));
        Assert.Equal(["Bravo", "Charlie", "Alpha", "Delta"], await Titles("plays_desc"));
    }

    [Theory]
    [Trait("Category", "Sqlite")]
    [InlineData("confidence_asc")]
    [InlineData("confidence_desc")]
    [InlineData("newest")]
    [InlineData("playlist")]
    [InlineData("")]
    public async Task EarlierSortsStillWork(string sort)
    {
        Assert.Equal(4, (await Titles(sort)).Length);
    }

    [Fact]
    public async Task UnknownSortIsRefused()
    {
        Assert.IsType<BadRequestObjectResult>(await Controller().List(sort: "plays_up"));
    }

    private async Task<string[]> Titles(string sort)
    {
        var result = Assert.IsType<OkObjectResult>(await Controller().List(sort: sort, pageSize: 10));
        return JsonSerializer.SerializeToElement(result.Value).GetProperty("matches").EnumerateArray()
            .Select(item => item.GetProperty("title").GetString()!).ToArray();
    }

    private ExternalMetadataSnapshotRecord Source(string title, char hash) => new()
    {
        Id = Guid.NewGuid(),
        OwnerUserId = owner,
        ProviderId = "spotify",
        ResourceKind = "track",
        Protocol = "jellyfin",
        BackendInstanceId = "fixture",
        BackendPrincipalId = "listener",
        ExternalIdHash = new string(hash, 64),
        SnapshotVersion = 1,
        PayloadSha256 = new string(hash, 64),
        ProviderRevision = "fixture",
        CorrelationId = "fixture",
        RetrievedAt = DateTimeOffset.UtcNow,
        PayloadJson = $$"""{"title":"{{title}}","artist":"Source artist"}"""
    };

    private ManualTrackOverrideRecord Pin(ExternalMetadataSnapshotRecord source, string? providerId = null, Guid? libraryTrackId = null) => new()
    {
        Id = Guid.NewGuid(),
        OwnerUserId = owner,
        ExternalSnapshotId = source.Id,
        SourceProviderId = source.ProviderId,
        SourceExternalIdHash = source.ExternalIdHash,
        Decision = ManualOverrideDecision.Pin,
        TargetProviderId = providerId,
        TargetExternalId = providerId == null ? null : "pinned-" + source.ExternalIdHash[0],
        LibraryTrackId = libraryTrackId
    };

    private TrackMatchesController Controller()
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
        var names = new Dictionary<string, string> { ["deezer"] = "Wave", ["qobuz"] = "Air" };
        var registry = new Mock<IProviderRegistry>();
        registry.Setup(item => item.TryGet(It.IsAny<string>(), out It.Ref<ProviderDescriptor?>.IsAny))
            .Returns(new TryGetProvider((string id, out ProviderDescriptor? descriptor) =>
            {
                descriptor = names.TryGetValue(id, out var name)
                    ? new ProviderDescriptor(id, name, "Fixture", ProviderOrigin.BuiltIn, "1", "1.0", [], new ProviderPermissionDescriptor())
                    : null;
                return descriptor != null;
            }));
        return new TrackMatchesController(repository.Object, gateway.Object, new(factory, new SystemPlatformClock()),
            factory, null!, null!, new TrackMatchDecisionEngine(), null!, providerRegistry: registry.Object)
        { ControllerContext = new() { HttpContext = http } };
    }

    private sealed class Factory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }
}
