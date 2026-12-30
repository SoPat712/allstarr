using System.Text.Json;
using allstarr.Core.Operations;
using allstarr.Controllers;
using allstarr.Core.Capabilities;
using allstarr.Core.Providers.Spotify;
using allstarr.Core.Routing;
using allstarr.Core.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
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
        var capability = new Mock<IProviderPlaylistCapability>();
        capability.SetupGet(item => item.ProviderId).Returns("spotify");
        capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Playlist);
        capability.Setup(item => item.GetUserPlaylistsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderUserPlaylistsRequest>()))
            .ReturnsAsync((ProviderExecutionContext _, ProviderUserPlaylistsRequest request) =>
                ProviderOutcome<ProviderPage<ProviderPlaylistSummary>>.Success(request.Page.Cursor == null
                    ? new("spotify", [SourceList("a"), SourceList("b")], "page-2", isPartial: true)
                    : new("spotify", [SourceList("b"), SourceList("c")])));
        var lyrics = Mock.Of<IProviderLyricsCapability>(item => item.ProviderId == "spotify" && item.Capability == ProviderCapabilityKind.Lyrics);
        var descriptor = SpotifyPlaylistCapabilityAdapter.CreateRegistration(
            new(new HttpClient(), Mock.Of<IProviderAccountSecretAccessor>()), lyrics).Descriptor;
        var asked = new List<Guid?>();
        var router = new Mock<IProviderRouter>();
        router.Setup(item => item.PlanAsync<IProviderPlaylistCapability>(It.IsAny<ProviderRouteRequest>()))
            .Returns<ProviderRouteRequest>(request =>
            {
                asked.Add(request.ProviderStates["spotify"].RequestedAccountId);
                return Task.FromResult(new ProviderRoutePlan<IProviderPlaylistCapability>(
                    request, [new(0, descriptor, descriptor.Capabilities.Single(item => item.Capability == ProviderCapabilityKind.Playlist),
                        capability.Object, new(request.Actor, "spotify", null, request.Policy, request.OperationId,
                            request.CorrelationId, request.Deadline, request.CancellationToken), null)],
                    new(request.CorrelationId, ProviderCapabilityKind.Playlist, "spotify", null, [])));
            });
        var clock = new SystemPlatformClock();
        var controller = Controller(factory, clock: clock, protocolContexts: new(factory, clock),
            registry: new ProviderRegistry([new(descriptor, [capability.Object, lyrics])]), router: router.Object);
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

    private static ProviderPlaylistSummary SourceList(string id) =>
        new(new("spotify", ProviderResourceKind.Playlist, id), "Playlist " + id, new("owner"), "revision");

    private static UserRecord SourceUser(string principal, bool administrator) =>
        TestRows.User(Guid.CreateVersion7(), principal, principal, DateTimeOffset.UtcNow, administrator, instance: "main");

    private static ProviderAccountRecord SourceAccount(Guid? owner) =>
        TestRows.Account(Guid.CreateVersion7(), owner, "spotify", "Source", DateTimeOffset.UtcNow);

    private static void SignIn(PlaylistLinksController controller, UserRecord user) =>
        controller.HttpContext.SignIn(user.Id, administrator: user.IsAdmin, userId: user.BackendPrincipalId, name: user.DisplayName,
            instance: user.BackendInstanceId, token: "fixture-token");
}
