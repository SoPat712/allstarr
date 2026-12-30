using System.Text.Json;
using allstarr.Core.Operations;
using allstarr.Controllers;
using allstarr.Core.Capabilities;
using allstarr.Core.Providers.Spotify;
using allstarr.Core.Routing;
using allstarr.Core.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Moq;

namespace allstarr.Tests;

public sealed partial class PlaylistLinksControllerContractTests
{
    [Fact]
    public async Task SourceDiscovery_ReadsEveryPageOnceAndOnlyFromTheListenersOwnOrASharedAccount()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new TestDbContextFactory(database.Options);
        var listener = SourceUser("listener", administrator: false);
        var other = SourceUser("other", administrator: false);
        ProviderAccountRecord own = SourceAccount(listener.Id), foreign = SourceAccount(other.Id), shared = SourceAccount(null);
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.AddRange(listener, other, own, foreign, shared);
            await db.SaveChangesAsync();
        }
        var capability = SourceCapability("spotify");
        capability.Setup(item => item.GetUserPlaylistsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderUserPlaylistsRequest>()))
            .ReturnsAsync((ProviderExecutionContext _, ProviderUserPlaylistsRequest request) =>
                ProviderOutcome<ProviderPage<ProviderPlaylistSummary>>.Success(request.Page.Cursor == null
                    ? new("spotify", [SourceList("a"), SourceList("b")], "page-2", isPartial: true)
                    : new("spotify", [SourceList("b"), SourceList("c")])));
        var lyrics = Mock.Of<IProviderLyricsCapability>(item => item.ProviderId == "spotify" && item.Capability == ProviderCapabilityKind.Lyrics);
        var descriptor = SpotifyPlaylistCapabilityAdapter.CreateRegistration(
            new(new HttpClient(), Mock.Of<IProviderAccountSecretAccessor>()), lyrics).Descriptor;
        var asked = new List<Guid?>();
        var clock = new SystemPlatformClock();
        var controller = Controller(factory, clock: clock, protocolContexts: new(factory, clock),
            registry: new ProviderRegistry([new(descriptor, [capability.Object, lyrics])]), router: SourceRouter(descriptor, capability.Object, asked));
        SignIn(controller, listener);

        var sources = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await controller.ListPlaylistSources(default)).Value);
        Assert.Equal(new[] { own.Id, shared.Id }.Order(),
            sources.GetProperty("accounts").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).Order());

        foreach (var account in new[] { own.Id, shared.Id })
        {
            var page = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(
                await controller.BrowseSourcePlaylists(account, null, null)).Value);
            Assert.Equal(["a", "b", "c"], page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetString()));
        }
        Assert.IsType<NotFoundResult>(await controller.BrowseSourcePlaylists(foreign.Id, null, null));
        Assert.Equal([own.Id, shared.Id], asked);
        await controller.BrowseSourcePlaylists(own.Id, null, null);
        capability.Verify(item => item.GetUserPlaylistsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderUserPlaylistsRequest>()),
            Times.Exactly(4));
    }

    [Fact]
    public async Task SourceDiscovery_ListsWorkingServicesInTheOrderTheAdministratorSet()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new TestDbContextFactory(database.Options);
        ProviderDescriptor[] services = [SourceService("alpha"), SourceService("beta"), SourceService("gamma"),
            SourceService("broken", ProviderCapabilitySupportState.Unavailable), SourceService("unset", ProviderCapabilitySupportState.ConfiguredOnly)];
        var controller = Controller(factory,
            registry: new ProviderRegistry(services.Select(item => new ProviderRegistration(item,
                item.Capabilities[0].HasUsableImplementation ? [SourceCapability(item.Id).Object] : []))),
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Providers:PlaylistOrder"] = "broken,gamma,alpha" }).Build());
        SignIn(controller, SourceUser("listener", administrator: false));

        var sources = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await controller.ListPlaylistSources(default)).Value);

        Assert.Equal(["gamma", "alpha", "beta"],
            sources.GetProperty("providers").EnumerateArray().Select(item => item.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task SourceDiscovery_TellsTheListenerWhenALimitedServiceCanBeAskedAgain()
    {
        var capability = SourceCapability("alpha");
        capability.Setup(item => item.GetUserPlaylistsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderUserPlaylistsRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderPlaylistSummary>>.Failure(
                new(ProviderErrorKind.RateLimited, TimeSpan.FromSeconds(41.2))));
        await using var fixture = await SourceFixture.CreateAsync(capability.Object);

        var refused = Assert.IsType<ObjectResult>(await fixture.Controller.BrowseSourcePlaylists(fixture.Own, null, null));

        Assert.Equal(StatusCodes.Status429TooManyRequests, refused.StatusCode);
        Assert.Equal("42", fixture.Controller.Response.Headers.RetryAfter);
        Assert.Equal(42, JsonSerializer.SerializeToElement(refused.Value).GetProperty("retryAfterSeconds").GetInt32());
    }

    [Fact]
    public async Task SourceArtwork_IsNotSentAgainAndStaysWithTheAccountsOwner()
    {
        var capability = SourceCapability("alpha");
        capability.Setup(item => item.ResolveArtworkAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderPlaylistArtworkRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPlaylistArtwork>.Success(new([1, 2, 3], "image/png")));
        await using var fixture = await SourceFixture.CreateAsync(capability.Object);
        var controller = fixture.Controller;

        Assert.IsType<NotFoundResult>(await controller.SourcePlaylistArtwork(fixture.Foreign, "list", null, default));
        capability.Verify(item => item.ResolveArtworkAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderPlaylistArtworkRequest>()), Times.Never);

        var cover = Assert.IsType<FileContentResult>(await controller.SourcePlaylistArtwork(fixture.Own, "list", null, default));
        Assert.Equal([1, 2, 3], cover.FileContents);
        controller.Request.Headers.IfNoneMatch = controller.Response.Headers.ETag;
        var unchanged = Assert.IsType<StatusCodeResult>(await controller.SourcePlaylistArtwork(fixture.Own, "list", null, default));
        Assert.Equal(StatusCodes.Status304NotModified, unchanged.StatusCode);
    }

    [Theory]
    [InlineData("owner", false, "Only an administrator can update a source playlist.")]
    [InlineData("other", true, "Only the playlist owner can update its source playlist.")]
    public async Task SourceUpdates_NeedTheAdministratorWhoOwnsThePlaylist(string caller, bool administrator, string message)
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new TestDbContextFactory(database.Options);
        UserRecord owner = SourceUser("owner", administrator), other = SourceUser("other", administrator);
        var link = new PlaylistLinkRecord
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = owner.Id,
            SourceProviderId = "spotify",
            SourcePlaylistId = "source-list",
            SourcePlaylistIdHash = new string('a', 64),
            TargetProtocol = "jellyfin",
            TargetBackendInstanceId = "main",
            RuleVersion = "rules",
            PolicyVersion = "policy",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.AddRange(owner, other, link);
            await db.SaveChangesAsync();
        }
        var controller = Controller(factory);
        SignIn(controller, caller == "owner" ? owner : other);

        foreach (var answer in new[]
                 {
                     await controller.PreviewSourceUpdate(link.Id, default),
                     await controller.ApplySourceUpdate(link.Id, new(link.Revision, new string('a', 64)), default)
                 })
        {
            var refused = Assert.IsType<ObjectResult>(answer);
            Assert.Equal(StatusCodes.Status403Forbidden, refused.StatusCode);
            Assert.Equal(message, JsonSerializer.SerializeToElement(refused.Value).GetProperty("error").GetString());
        }
        await using var after = await factory.CreateDbContextAsync();
        Assert.Empty(after.Jobs);
    }

    private sealed class SourceFixture : IAsyncDisposable
    {
        private SqliteTestDatabase _database = null!;
        public PlaylistLinksController Controller { get; private set; } = null!;
        public Guid Own { get; private set; }
        public Guid Foreign { get; private set; }

        public static async Task<SourceFixture> CreateAsync(IProviderPlaylistCapability capability)
        {
            var database = await SqliteTestDatabase.CreateAsync();
            var factory = new TestDbContextFactory(database.Options);
            UserRecord listener = SourceUser("listener", administrator: false), other = SourceUser("other", administrator: false);
            ProviderAccountRecord own = SourceAccount(listener.Id, capability.ProviderId), foreign = SourceAccount(other.Id, capability.ProviderId);
            await using (var db = await factory.CreateDbContextAsync())
            {
                db.AddRange(listener, other, own, foreign);
                await db.SaveChangesAsync();
            }
            var service = SourceService(capability.ProviderId);
            var clock = new SystemPlatformClock();
            var controller = PlaylistLinksControllerContractTests.Controller(factory, clock: clock, protocolContexts: new(factory, clock),
                registry: new ProviderRegistry([new(service, [capability])]), router: SourceRouter(service, capability));
            SignIn(controller, listener);
            return new() { _database = database, Controller = controller, Own = own.Id, Foreign = foreign.Id };
        }

        public ValueTask DisposeAsync() => _database.DisposeAsync();
    }

    private static Mock<IProviderPlaylistCapability> SourceCapability(string provider)
    {
        var capability = new Mock<IProviderPlaylistCapability>();
        capability.SetupGet(item => item.ProviderId).Returns(provider);
        capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Playlist);
        return capability;
    }

    private static ProviderDescriptor SourceService(string id, ProviderCapabilitySupportState state = ProviderCapabilitySupportState.Supported) =>
        new(id, id, id, ProviderOrigin.BuiltIn, "1", "1", [new(ProviderCapabilityKind.Playlist, state, ProviderAccountRequirement.Required, "1",
            state == ProviderCapabilitySupportState.Supported ? ["getUserPlaylists", "getPlaylistTracks"] : [],
            [ProviderAccountScope.Personal, ProviderAccountScope.Shared])], new());

    private static IProviderRouter SourceRouter(ProviderDescriptor service, IProviderPlaylistCapability capability, List<Guid?>? asked = null)
    {
        var router = new Mock<IProviderRouter>();
        router.Setup(item => item.PlanAsync<IProviderPlaylistCapability>(It.IsAny<ProviderRouteRequest>()))
            .Returns<ProviderRouteRequest>(request =>
            {
                asked?.Add(request.ProviderStates[service.Id].RequestedAccountId);
                return Task.FromResult(new ProviderRoutePlan<IProviderPlaylistCapability>(
                    request, [new(0, service, service.Capabilities.Single(item => item.Capability == ProviderCapabilityKind.Playlist),
                        capability, new(request.Actor, service.Id, null, request.Policy, request.OperationId,
                            request.CorrelationId, request.Deadline, request.CancellationToken), null)],
                    new(request.CorrelationId, ProviderCapabilityKind.Playlist, service.Id, null, [])));
            });
        return router.Object;
    }

    private static ProviderPlaylistSummary SourceList(string id) =>
        new(new("spotify", ProviderResourceKind.Playlist, id), "Playlist " + id, new("owner"), "revision");

    private static UserRecord SourceUser(string principal, bool administrator) =>
        TestRows.User(Guid.CreateVersion7(), principal, principal, DateTimeOffset.UtcNow, administrator, instance: "main");

    private static ProviderAccountRecord SourceAccount(Guid? owner, string provider = "spotify") =>
        TestRows.Account(Guid.CreateVersion7(), owner, provider, "Source", DateTimeOffset.UtcNow);

    private static void SignIn(PlaylistLinksController controller, UserRecord user) =>
        controller.HttpContext.SignIn(user.Id, administrator: user.IsAdmin, userId: user.BackendPrincipalId, name: user.DisplayName,
            instance: user.BackendInstanceId, token: "fixture-token");
}
