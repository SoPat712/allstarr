using allstarr.Controllers;
using allstarr.Core.Operations;
using allstarr.Core.Playlists;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace allstarr.Tests;

public sealed partial class PlaylistLinksControllerContractTests
{
    [Theory]
    [InlineData(true, "someone-elses-playlist", false, false)]
    [InlineData(false, "someone-elses-playlist", false, false)]
    [InlineData(true, "own-playlist", false, true)]
    [InlineData(false, "own-playlist", false, true)]
    // Saving other settings sends the playlist it already has, which must not depend on the media server answering.
    [InlineData(false, "linked-before", false, true)]
    [InlineData(false, "someone-elses-playlist", true, true)]
    public async Task ALinkOnlyTakesOverAPlaylistItsListenerMayEdit(bool create, string playlistId, bool administrator, bool allowed)
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new Factory(database.Options);
        var now = DateTimeOffset.UtcNow;
        var listener = new UserRecord
        {
            Id = Guid.CreateVersion7(),
            BackendType = "jellyfin",
            BackendInstanceId = "backend",
            BackendPrincipalId = "listener-a",
            DisplayName = "Listener A",
            Enabled = true,
            IsAdmin = administrator,
            CreatedAt = now,
            UpdatedAt = now,
            LastSeenAt = now
        };
        var link = new PlaylistLinkRecord
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = listener.Id,
            SourceProviderId = "deezer",
            SourcePlaylistId = "source-list",
            SourcePlaylistIdHash = new string('a', 64),
            TargetProtocol = "jellyfin",
            TargetBackendInstanceId = "backend",
            TargetPlaylistId = "linked-before",
            Mode = PlaylistLinkMode.Virtual,
            MaterializationMode = PlaylistMaterializationMode.Reconcile,
            RuleVersion = "rules",
            PolicyVersion = "policy",
            Revision = 1,
            CreatedAt = now,
            UpdatedAt = now
        };
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Users.Add(listener);
            if (!create) db.PlaylistLinks.Add(link);
            await db.SaveChangesAsync();
        }
        var stored = new InvalidOperationException("The link would have been stored.");
        var persistence = new Mock<IPlaylistPersistenceService>(MockBehavior.Strict);
        persistence.Setup(service => service.CreateLinkAsync(It.IsAny<ProtocolExecutionContext>(),
            It.Is<PlaylistLinkInput>(input => input.TargetPlaylistId == playlistId), It.IsAny<CancellationToken>())).ThrowsAsync(stored);
        persistence.Setup(service => service.UpdateLinkAsync(It.IsAny<ProtocolExecutionContext>(), link.Id,
            It.Is<PlaylistLinkUpdate>(update => update.TargetPlaylistId == playlistId), It.IsAny<CancellationToken>())).ThrowsAsync(stored);
        var target = new Mock<IBackendPlaylistTarget>();
        target.Setup(item => item.CanWriteAsync(It.Is<BackendPlaylistTargetContext>(context => context.VerifiedPrincipalId == "listener-a"),
            "own-playlist", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var targets = new Mock<IBackendPlaylistTargetResolver>();
        targets.Setup(item => item.Resolve("jellyfin")).Returns(target.Object);
        var clock = new SystemPlatformClock();
        var controller = Controller(factory, persistence.Object, clock, new AdminProtocolExecutionContextFactory(factory, clock),
            targets: targets.Object);
        controller.HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] = new AdminAuthSession
        {
            SessionId = "session",
            AllstarrUserId = listener.Id,
            UserId = listener.BackendPrincipalId,
            UserName = listener.DisplayName,
            BackendType = "Jellyfin",
            BackendInstanceId = "backend",
            IsAdministrator = administrator,
            JellyfinAccessToken = "fixture",
            ExpiresAtUtc = now.UtcDateTime.AddHours(1)
        };

        Task<IActionResult> Ask() => create
            ? controller.Create(new CreatePlaylistLinkRequest(null, "deezer", "source-list", "jellyfin", "backend", "virtual",
                "reconcile", TargetPlaylistId: playlistId), CancellationToken.None)
            : controller.Update(link.Id, new UpdatePlaylistLinkRequest(1, "virtual", "reconcile", null, playlistId, null,
                true, true, true, true, true), CancellationToken.None);

        if (allowed)
        {
            // Storing it is another owner's work, so reaching that point is the answer here.
            var failure = await Record.ExceptionAsync(Ask);
            if (failure != null) Assert.Same(stored, failure);
            Assert.Single(persistence.Invocations);
        }
        else
        {
            Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsAssignableFrom<ObjectResult>(await Ask()).StatusCode);
            Assert.Empty(persistence.Invocations);
        }
    }
}
