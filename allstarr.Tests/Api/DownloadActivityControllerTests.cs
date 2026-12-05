using allstarr.Core.Artwork;
using allstarr.Core.Playback;
using System.Text.Json;
using allstarr.Controllers;
using allstarr.Core.Intelligence;
using allstarr.Core.Storage;
using allstarr.Core.Settings;
using System.Collections.Immutable;
using allstarr.Core.Capabilities;
using allstarr.Core.Identity;
using allstarr.Core.Protocols;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace allstarr.Tests;

public sealed class DownloadActivityControllerTests
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(null, 0)]
    public async Task CleanOnlyNowPlayingUsesTheViewersVerifiedRecordingPolicy(int? rating, int expected)
    {
        var session = AdministratorSession();
        var owner = session.AllstarrUserId!.Value;
        var context = new ProtocolExecutionContext(ProtocolKind.Jellyfin, "primary", "listener",
            new(owner, "jellyfin", "primary", "listener", "Listener", false), "clean-display", DateTimeOffset.UtcNow.AddMinutes(1), default);
        var policies = new Mock<IEffectiveProviderPolicyResolver>();
        policies.Setup(item => item.ResolveForUserAsync(owner, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EffectiveProviderPolicySnapshot(ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty,
                ImmutableHashSet<string>.Empty, "Lossless", .07)
            { Preferences = new("CleanOnly") });
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetStoredSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "track"))
            .ReturnsAsync(new allstarr.Models.Domain.Song { Id = "ext-deezer-song-track", ExplicitContentLyrics = rating });
        var access = new Mock<IBackendLibraryAccessResolver>();
        access.Setup(item => item.ResolveUserAsync(owner, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BackendLibraryAccessContext(context, BackendLibraryAccess.Unavailable));
        var source = new StubPlaybackSource(new PlaybackActivityState("device", "ext-deezer-song-track", 0, DateTime.UtcNow, owner));
        var controller = CreateController([source], [], libraryAccess: access.Object, policies: policies.Object, providers: gateway.Object);
        controller.HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] = session;
        using var body = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(await controller.GetNowPlaying(default)).Value));
        Assert.Equal(expected, body.RootElement.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Artwork_WithoutCoverReturnsNoContentWithReleaseCachePolicy()
    {
        var controller = CreateController([], []);
        controller.HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] = AdministratorSession();
        Assert.IsType<NoContentResult>(await controller.GetPlaybackArtwork("ext-apple-musickit-song-6792884096", default));
        Assert.Equal("private, max-age=3600", controller.Response.Headers.CacheControl);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NowPlaying_CapturesServerClockAfterMetadataAndPreservesUnknownPosition(bool unknown)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-10-25T12:00:00Z"));
        var anchor = clock.GetUtcNow();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new StubPlaybackSource(new PlaybackActivityState("device", "local-item",
            unknown ? null : TimeSpan.FromMilliseconds(587).Ticks, DateTime.UtcNow)
        { IsPaused = unknown ? null : false, PositionUpdatedAt = unknown ? null : anchor });
        var metadata = new Mock<IPlaybackMetadataResolver>(MockBehavior.Strict);
        metadata.Setup(value => value.ResolveAsync("local-item", It.IsAny<CancellationToken>())).Returns(async () =>
        {
            entered.TrySetResult();
            await release.Task;
            return new PlaybackTrackMetadata("Track", "Artist", null, null, 0);
        });
        var controller = CreateController([source], [metadata.Object], timeProvider: clock);
        controller.HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] = AdministratorSession();
        var pending = controller.GetNowPlaying(default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.Advance(TimeSpan.FromSeconds(2));
            release.TrySetResult();
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(await pending.WaitAsync(TimeSpan.FromSeconds(5))).Value));
            Assert.Equal(clock.GetUtcNow(), json.RootElement.GetProperty("capturedAt").GetDateTimeOffset());
            var item = Assert.Single(json.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal(JsonValueKind.Null, item.GetProperty("DurationSeconds").ValueKind);
            Assert.Equal(JsonValueKind.Null, item.GetProperty("Progress").ValueKind);
            if (unknown)
            {
                Assert.Equal(JsonValueKind.Null, item.GetProperty("PositionSeconds").ValueKind);
                Assert.Equal(JsonValueKind.Null, item.GetProperty("IsPaused").ValueKind);
                Assert.Equal(JsonValueKind.Null, item.GetProperty("PositionUpdatedAt").ValueKind);
            }
            else
            {
                Assert.Equal(0.587, item.GetProperty("PositionSeconds").GetDouble());
                Assert.False(item.GetProperty("IsPaused").GetBoolean());
                Assert.Equal(anchor, item.GetProperty("PositionUpdatedAt").GetDateTimeOffset());
            }
        }
        finally
        {
            release.TrySetResult();
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task NowPlaying_PreservesFractionalPositionAndDoesNotInventClockOrDuration(int duration)
    {
        var source = new StubPlaybackSource(new PlaybackActivityState("device", "local-item",
            TimeSpan.FromMilliseconds(587).Ticks, DateTime.UtcNow));
        var controller = CreateController([source], [new StubMetadataResolver(new PlaybackTrackMetadata("Track", "Artist", null, null, duration))]);
        controller.HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] = AdministratorSession();

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(await controller.GetNowPlaying(default)).Value));
        var item = Assert.Single(json.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(0.587, item.GetProperty("PositionSeconds").GetDouble());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("DurationSeconds").ValueKind);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("IsPaused").ValueKind);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("PositionUpdatedAt").ValueKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NowPlaying_ProjectsUserClientSourceProgressAndScrobbleState(bool confirmed)
    {
        var userId = Guid.CreateVersion7();
        var source = new StubPlaybackSource(new PlaybackActivityState(
            "device-1",
            "ext-deezer-song-123",
            TimeSpan.FromSeconds(30).Ticks,
            DateTime.UtcNow,
            userId,
            "backend-user-1",
            "Avery",
            "Feishin",
            "Desktop"));
        var resolver = new StubMetadataResolver(
            new PlaybackTrackMetadata("Rocket", "Artist", "Album", "/art", DurationSeconds: 120));
        var deliveries = new PlaybackDeliveryActivityStore();
        deliveries.MarkDelivered(userId, "ext-deezer-song-123", "device-1");
        using var streamResponse = new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        if (confirmed)
        {
            var context = new ProtocolExecutionContext(ProtocolKind.Jellyfin, "backend", "principal",
                new AllstarrPrincipal(userId, "jellyfin", "backend", "principal", "User", false),
                "stream", DateTimeOffset.UtcNow.AddMinutes(1), default, new ProtocolClientDescriptor("client", "device-1"));
            var lease = new ProviderStreamLease("lease", new Uri("https://media.example.test/track"),
                DateTimeOffset.UtcNow.AddMinutes(1), true, true, new ProviderMediaFormat("audio/flac", "flac", "flac"),
                ProviderStreamRetryBehavior.DoNotRetry);
            deliveries.StreamOpened(context, "ext-deezer-song-123", ProviderAudioQuality.Any,
                new ProtocolProviderStream(streamResponse, lease, "qobuz", "actual-track"));
        }
        var controller = CreateController([source], [resolver], deliveries);
        controller.HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] = AdministratorSession();

        var result = await controller.GetNowPlaying(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        var item = Assert.Single(document.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(userId, item.GetProperty("UserId").GetGuid());
        Assert.Equal("Avery", item.GetProperty("UserName").GetString());
        Assert.Equal("Feishin", item.GetProperty("Client").GetString());
        Assert.Equal(confirmed ? "qobuz" : "deezer", item.GetProperty("ProviderId").GetString());
        Assert.Equal("deezer", item.GetProperty("CatalogProviderId").GetString());
        Assert.Equal(confirmed, item.GetProperty("SourceConfirmed").GetBoolean());
        Assert.Equal(confirmed ? "provider-priority" : null,
            item.GetProperty("RouteReason").GetString());
        Assert.Equal(confirmed ? "sequential" : null, item.GetProperty("SeekRung").GetString());
        Assert.Equal(0.25, item.GetProperty("Progress").GetDouble());
        Assert.True(item.GetProperty("Scrobbled").GetBoolean());
        Assert.Equal(60, item.GetProperty("ScrobbleThresholdSeconds").GetDouble());
        Assert.False(item.GetProperty("ScrobbleEligible").GetBoolean());
        Assert.Empty(item.GetProperty("ScrobbleDeliveries").EnumerateArray());
        Assert.Equal("/api/admin/ui/users/backend-user-1/avatar", item.GetProperty("AvatarUrl").GetString());
    }

    [Fact]
    public async Task NowPlaying_IdentifiesNativeLocalPlaybackWithoutAProviderLease()
    {
        var source = new StubPlaybackSource(new PlaybackActivityState(
            "device-1", "local-item", 0, DateTime.UtcNow));
        var controller = CreateController([source],
            [new StubMetadataResolver(new PlaybackTrackMetadata("Local", "Artist", null, null))]);
        controller.HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] = AdministratorSession();

        var result = await controller.GetNowPlaying(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        var item = Assert.Single(document.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("jellyfin", item.GetProperty("ProviderId").GetString());
        Assert.Equal("native-local-library", item.GetProperty("RouteReason").GetString());
        Assert.True(item.GetProperty("SourceConfirmed").GetBoolean());
    }

    [Fact]
    [Trait("Category", "Sqlite")]
    public async Task NowPlaying_QueriesPortableTimestampColumnsWithConvertedParameters()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new TestDbContextFactory(database.Options);
        var userId = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Set<UserRecord>().Add(new UserRecord
            {
                Id = userId,
                DisplayName = "Listener",
                Enabled = true,
                BackendType = "jellyfin",
                BackendInstanceId = "primary",
                BackendPrincipalId = "backend-user-1",
                CreatedAt = now,
                UpdatedAt = now
            });
            db.ListeningEvents.Add(new ListeningEventRecord
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = userId,
                Protocol = "jellyfin",
                BackendInstanceId = "primary",
                OccurrenceKey = new string('a', 64),
                State = ListeningEventState.Playing,
                StartedAt = now.AddMinutes(-1),
                UpdatedAt = now,
                SourceKind = "protocol",
                TrackReference = "ext-deezer-song-123",
                ProviderId = "deezer",
                Revision = 1
            });
            await db.SaveChangesAsync();
        }
        var source = new StubPlaybackSource(new PlaybackActivityState(
            "device-1",
            "ext-deezer-song-123",
            TimeSpan.FromSeconds(30).Ticks,
            now.UtcDateTime,
            userId,
            "backend-user-1",
            "Listener",
            "Client",
            "Device"));
        var controller = CreateController([source], [], contextFactory: factory);
        controller.HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] = AdministratorSession();

        var result = await controller.GetNowPlaying(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        var item = Assert.Single(document.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("deezer", item.GetProperty("ProviderId").GetString());
    }

    [Fact]
    public async Task Artwork_IsServedThroughProtectedAdminControllerAdapter()
    {
        var resolver = new StubMetadataResolver(
            metadata: null,
            artwork: new PlaybackArtwork([1, 2, 3], "image/jpeg"));
        var viewerId = Guid.CreateVersion7();
        var viewer = new ProtocolExecutionContext(ProtocolKind.Jellyfin, "backend", "admin",
            new AllstarrPrincipal(viewerId, "jellyfin", "backend", "admin", "Admin", true),
            "artwork", DateTimeOffset.UtcNow.AddMinutes(1), default);
        var permissions = new Mock<IBackendLibraryAccessResolver>();
        permissions.Setup(item => item.ResolveUserAsync(viewerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BackendLibraryAccessContext(viewer, new(true, ["music"])));
        var controller = CreateController([], [resolver], libraryAccess: permissions.Object);
        controller.HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] = AdministratorSession(viewerId);

        var result = await controller.GetPlaybackArtwork("local-item", CancellationToken.None);

        var file = Assert.IsType<FileContentResult>(result);
        Assert.Equal("image/jpeg", file.ContentType);
        Assert.Equal([1, 2, 3], file.FileContents);
        Assert.Equal("private, no-store", controller.Response.Headers.CacheControl);
        permissions.Setup(item => item.ResolveUserAsync(viewerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BackendLibraryAccessContext(viewer, BackendLibraryAccess.Unavailable));
        Assert.IsType<NotFoundResult>(await controller.GetPlaybackArtwork("local-item", default));
        controller.HttpContext.Items.Remove(AdminAuthSessionService.HttpContextSessionItemKey);
        Assert.IsType<NotFoundResult>(await controller.GetPlaybackArtwork("local-item", default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NowPlaying_SameDeviceAndTrack_SeparatesListenersAndDelivery(bool administrator)
    {
        var owner = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();
        const string track = "ext-deezer-song-123";
        var now = DateTime.UtcNow;
        var source = new StubPlaybackSource(
            new("same-device", track, 0, now, owner, "owner", "Owner"),
            new("same-device", track, 0, now.AddSeconds(1), other, "other", "Other"));
        using var deliveries = new PlaybackDeliveryActivityStore();
        deliveries.MarkDelivered(other, track, "same-device");
        var controller = CreateController([source], [], deliveries);
        controller.HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] = new AdminAuthSession
        {
            SessionId = "session",
            UserId = "owner",
            UserName = "Owner",
            IsAdministrator = administrator,
            AllstarrUserId = owner,
            JellyfinAccessToken = "fixture",
            ExpiresAtUtc = now.AddHours(1)
        };
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(
            Assert.IsType<OkObjectResult>(await controller.GetNowPlaying(default)).Value));
        var items = json.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(administrator ? 2 : 1, items.Length);
        var own = Assert.Single(items, item => item.GetProperty("UserId").GetGuid() == owner);
        Assert.False(own.GetProperty("Scrobbled").GetBoolean());
        Assert.Equal(administrator ? "/api/admin/ui/users/owner/avatar" : "/api/admin/auth/me/avatar",
            own.GetProperty("AvatarUrl").GetString());
        if (administrator)
            Assert.True(Assert.Single(items, item => item.GetProperty("UserId").GetGuid() == other)
                .GetProperty("Scrobbled").GetBoolean());
        controller.HttpContext.Items.Clear();
        Assert.Equal(403, Assert.IsType<ObjectResult>(await controller.GetNowPlaying(default)).StatusCode);
        Assert.IsType<NotFoundResult>(await controller.GetPlaybackArtwork(track, default));
    }

    private static DownloadActivityController CreateController(
        IEnumerable<IPlaybackActivitySource> playbackSources,
        IEnumerable<IPlaybackMetadataResolver> metadataResolvers,
        IPlaybackDeliveryActivitySource? playbackDeliveries = null,
        IDbContextFactory<AllstarrDbContext>? contextFactory = null,
        IBackendLibraryAccessResolver? libraryAccess = null,
        TimeProvider? timeProvider = null, IEffectiveProviderPolicyResolver? policies = null, IProtocolProviderGateway? providers = null)
    {
        if (libraryAccess == null)
        {
            var permissions = new Mock<IBackendLibraryAccessResolver>();
            permissions.Setup(item => item.ResolveUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new BackendLibraryAccessContext(null, BackendLibraryAccess.Unavailable));
            libraryAccess = permissions.Object;
        }
        var controller = new DownloadActivityController(
            playbackSources,
            metadataResolvers,
            new MediaAssetResolver(
                new TestMemoryApplicationCache(),
                NullLogger<MediaAssetResolver>.Instance),
            NullLogger<DownloadActivityController>.Instance,
            libraryAccess,
            playbackDeliveries,
            contextFactory,
            timeProvider, providerGateway: providers, policies: policies)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };
        return controller;
    }

    private static AdminAuthSession AdministratorSession(Guid? userId = null) => new()
    {
        SessionId = "session",
        UserId = "admin",
        UserName = "Admin",
        IsAdministrator = true,
        AllstarrUserId = userId ?? Guid.CreateVersion7(),
        JellyfinAccessToken = "token",
        ExpiresAtUtc = DateTime.UtcNow.AddHours(1),
        LastSeenUtc = DateTime.UtcNow
    };

    private sealed class StubPlaybackSource(params PlaybackActivityState[] states)
        : IPlaybackActivitySource
    {
        public IReadOnlyList<PlaybackActivityState> GetActivePlaybackStates(TimeSpan maxAge) => states;
    }

    private sealed class StubMetadataResolver(
        PlaybackTrackMetadata? metadata,
        PlaybackArtwork? artwork = null) : IPlaybackMetadataResolver
    {
        public Task<PlaybackTrackMetadata?> ResolveAsync(
            string itemId,
            CancellationToken cancellationToken) => Task.FromResult(metadata);

        public Task<PlaybackArtwork?> ResolveArtworkAsync(
            string itemId,
            CancellationToken cancellationToken) => Task.FromResult(artwork);
    }

    private sealed class TestDbContextFactory(DbContextOptions<AllstarrDbContext> options)
        : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);

        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }
}
