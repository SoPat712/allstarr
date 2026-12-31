using System.Net;
using System.Text.Json;
using allstarr.Controllers;
using allstarr.Core.Health;
using allstarr.Core.Jobs;
using allstarr.Core.Notifications;
using allstarr.Core.Operations;
using allstarr.Core.Secrets;
using allstarr.Core.Storage;
using allstarr.Models.Settings;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace allstarr.Tests;

public sealed class ListenerNotificationTests : IAsyncLifetime
{
    private SqliteTestDatabase _database = null!;
    private TestDbContextFactory _factory = null!;
    private EncryptedSecretStore _secrets = null!;
    private DurableJobQueue _jobs = null!;
    private ProblemAlertService _alerts = null!;
    private ListenerNotificationService _service = null!;
    private readonly Mock<IPlatformClock> _clock = new();
    private DateTimeOffset _now = new(2026, 3, 10, 12, 0, 0, TimeSpan.Zero);
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _other = Guid.NewGuid();
    private readonly Guid _admin = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        _database = await SqliteTestDatabase.CreateAsync();
        _factory = new(_database.Options);
        _clock.SetupGet(item => item.UtcNow).Returns(() => _now);
        var options = new SecretStoreOptions { KeyRingPath = Path.Combine(_database.StorageOptions.DataDirectory, "keyring.json") };
        var ring = new FileSecretKeyRingProvider(options);
        await ring.CreateIfMissingAsync(false);
        _secrets = new(_factory, ring, options, _clock.Object);
        var jobs = new DurableJobOptions();
        _jobs = new(_factory, jobs, new JobPayloadPolicy(jobs), _clock.Object);
        _alerts = new(_factory, _secrets, _jobs, _clock.Object,
            new(BackendType.Subsonic, "Subsonic", "fixture", false, false, null), new() { BackendInstanceId = "fixture" });
        _service = new(_factory, _alerts, _clock.Object);
        await using var db = await _factory.CreateDbContextAsync();
        foreach (var id in new[] { _owner, _other, _admin })
            db.Users.Add(TestRows.User(id, id.ToString(), "Listener", admin: id == _admin, backend: "subsonic", instance: "fixture"));
        await db.SaveChangesAsync();
        await _alerts.SaveNetworkAsync(Session(_admin), ["notification-fixture"], 0, default);
    }

    public async Task DisposeAsync() => await _database.DisposeAsync();

    private AdminAuthSession Session(Guid id) => new()
    {
        SessionId = "fixture",
        UserId = id.ToString(),
        UserName = "Listener",
        AllstarrUserId = id,
        IsAdministrator = id == _admin,
        BackendType = "Subsonic",
        BackendInstanceId = "fixture",
        JellyfinAccessToken = "",
        ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
    };

    private Task<NotificationChannelView> Channel(Guid owner, bool household = false, string kind = "ntfy",
        Dictionary<string, bool>? events = null) =>
        _alerts.SaveChannelAsync(Session(owner), null, new("Push", kind, true, household,
            "http://notification-fixture/topic-private", 0, events), default);

    private ProblemAlertDeliveryHandler Handler(Transport transport)
    {
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(item => item.CreateClient("problem-alerts")).Returns(() => new HttpClient(transport, false));
        return new(_factory, _secrets, clients.Object, _alerts, _clock.Object, _service);
    }

    private async Task<DurableJobCompletion> RunNextAsync(ProblemAlertDeliveryHandler handler)
    {
        var claim = await _jobs.ClaimNextAsync("delivery", [ProblemAlertService.DeliveryJobType]);
        Assert.NotNull(claim);
        using var services = new ServiceCollection().BuildServiceProvider();
        var result = await handler.ExecuteAsync(new(claim!, services), default);
        await _jobs.CompleteAsync(claim!, result);
        return result;
    }

    private static ListenerNotification Added(string title, string? key = null) =>
        new(ListenerNotificationKind.LibraryAdditionFinished, null, title, "Example Artist", Key: key);

    [Fact]
    public async Task NewsReachesTheListenersOwnChannelAndTheHouseholdOnlyForWhatItActsOn()
    {
        var personal = await Channel(_owner);
        var other = await Channel(_other);
        var household = await Channel(_admin, true);
        await _service.RaiseAsync(new(ListenerNotificationKind.FollowedArtistRelease, _owner, "Blue Lines", "Massive Attack"));
        await _service.RaiseAsync(new(ListenerNotificationKind.LibraryAdditionNeedsReview, null, "Mezzanine", "Massive Attack"));
        await using var db = await _factory.CreateDbContextAsync();
        var rows = await db.ListenerNotifications.ToArrayAsync();
        Assert.Contains(rows, item => item.ChannelId == personal.Id && item.Kind == "followed-artist-release");
        Assert.Contains(rows, item => item.ChannelId == household.Id && item.Kind == "library-addition-needs-review");
        Assert.DoesNotContain(rows, item => item.ChannelId == other.Id);
        Assert.DoesNotContain(rows, item => item.ChannelId == household.Id && item.Kind == "followed-artist-release");
        // Household-wide news reaches a listener's own channel only when they turn it on.
        Assert.DoesNotContain(rows, item => item.ChannelId == personal.Id && item.Kind == "library-addition-needs-review");
    }

    [Fact]
    public async Task TwentyAdditionsInAFewMinutesGoOutAsOneMessage()
    {
        await Channel(_admin, true, events: new() { ["library-addition-finished"] = true });
        for (var index = 0; index < 20; index++)
        {
            await _service.RaiseAsync(Added($"Song {index}"));
            _now = _now.AddSeconds(10);
        }
        await using var db = await _factory.CreateDbContextAsync();
        var delivery = Assert.Single(await db.NotificationDeliveries.ToArrayAsync());
        Assert.Equal(20, await db.ListenerNotifications.CountAsync(item => item.DeliveryId == delivery.Id));
        Assert.Null(await _jobs.ClaimNextAsync("early", [ProblemAlertService.DeliveryJobType]));
        _now = _now.AddMinutes(5);
        var transport = new Transport();
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await RunNextAsync(Handler(transport))).Kind);
        Assert.Equal("20 songs were added to the library.", Assert.Single(transport.Bodies));
        Assert.Equal("Added to the library", transport.Requests[0].Headers.GetValues("Title").Single());
        // News after the message went out starts the next one.
        await _service.RaiseAsync(Added("Late song"));
        Assert.Equal(2, await db.NotificationDeliveries.CountAsync());
    }

    [Fact]
    public async Task RaisingTheSameChangeTwiceQueuesItOnce()
    {
        await Channel(_owner);
        var news = new ListenerNotification(ListenerNotificationKind.LibraryRequestApproved, _owner, "Dummy", "Portishead", Key: "request-1:approved");
        await _service.RaiseAsync(news);
        await _service.RaiseAsync(news);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Single(await db.ListenerNotifications.ToArrayAsync());
    }

    [Fact]
    public async Task NewsAtNightGoesOutAfterTheBatchWindowAlongsideProblems()
    {
        _now = new(2026, 3, 10, 23, 0, 0, TimeSpan.Zero);
        await Channel(_owner);
        await _service.RaiseAsync(new(ListenerNotificationKind.WeeklyMixesReady, _owner));
        await _alerts.ObserveAsync(new("provider-login", "source-fixture", _owner, true, "warning", _now), default);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(2, await db.NotificationDeliveries.CountAsync());
        var claim = await _jobs.ClaimNextAsync("delivery", [ProblemAlertService.DeliveryJobType]);
        Assert.Equal("provider-login", (await db.NotificationDeliveries.AsNoTracking().SingleAsync(item => item.JobId == claim!.JobId)).Kind);
        await _jobs.CompleteAsync(claim!, DurableJobCompletion.Success());
        _now = _now.AddMinutes(5);
        var transport = new Transport();
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await RunNextAsync(Handler(transport))).Kind);
        Assert.Single(transport.Bodies);
    }

    [Fact]
    public async Task ChannelEventChoicesTurnNewsAndProblemsOff()
    {
        var channel = await Channel(_admin, true, events: new() { ["library-addition-needs-review"] = false, ["disk-space"] = false });
        Assert.False(channel.Events["library-addition-needs-review"]);
        Assert.False(channel.Events["disk-space"]);
        Assert.True(channel.Events["health-check"]);
        await _service.RaiseAsync(new(ListenerNotificationKind.LibraryAdditionNeedsReview, null, "Song"));
        await _alerts.ObserveAsync(new("disk-space", "volume", null, true, "critical", _now), default);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.NotificationDeliveries.ToArrayAsync());
        await _alerts.ObserveAsync(new("health-check", "health", null, true, "warning", _now), default);
        Assert.Single(await db.NotificationDeliveries.ToArrayAsync());
        await Assert.ThrowsAsync<ArgumentException>(() => _alerts.SaveChannelAsync(Session(_admin), channel.Id,
            new("Push", "ntfy", true, true, null, channel.Revision, new() { ["unknown-event"] = true }), default));
    }

    [Fact]
    public async Task SettingsListTheEventsAChannelCanSend()
    {
        var settings = JsonSerializer.SerializeToElement(await _service.ReadSettingsAsync(Session(_owner), default), Web);
        var events = settings.GetProperty("events").EnumerateArray().ToArray();
        var release = Assert.Single(events, item => item.GetProperty("kind").GetString() == "release-added");
        Assert.Equal("good-news", release.GetProperty("group").GetString());
        Assert.True(release.TryGetProperty("defaults", out _));
        Assert.False(release.TryGetProperty("template", out _));
        Assert.False(settings.TryGetProperty("batchMinutes", out _));
        Assert.Contains(events, item => item.GetProperty("kind").GetString() == "disk-space");
    }

    [Fact]
    public void RenderingFillsOnlyKnownPlaceholdersAndTheDashboardLink()
    {
        var items = new ListenerNotificationRecord[] { new() { Title = "Teardrop", Artist = "Massive Attack", Count = 1 } };
        Assert.Equal("Teardrop by Massive Attack {unknown} https://music.example.test/#/for-you",
            ListenerNotificationService.Render("{title} by {artist} {unknown} {link}", items, "https://music.example.test/#/for-you"));
    }

    [Fact]
    public async Task EventTestSendsTheEventsWordingWithExampleValues()
    {
        var channel = await Channel(_owner, kind: "discord");
        await _alerts.TestAsync(Session(_owner), channel.Id, default, "library-request-added");
        await Assert.ThrowsAsync<ArgumentException>(() => _alerts.TestAsync(Session(_owner), channel.Id, default, "disk-space"));
        var transport = new Transport();
        await RunNextAsync(Handler(transport));
        var body = JsonDocument.Parse(transport.Bodies.Single()).RootElement;
        Assert.Equal("Request added\nExample album is now in your library.", body.GetProperty("content").GetString());
        Assert.Empty(body.GetProperty("allowed_mentions").GetProperty("parse").EnumerateArray());
    }

    [Fact]
    public async Task WebhookReceivesTheDocumentedJsonShape()
    {
        await Channel(_owner, kind: "webhook");
        await _service.RaiseAsync(new(ListenerNotificationKind.PlaylistChanged, _owner, "Road trip", Count: 4, Removed: 2));
        await _service.RaiseAsync(new(ListenerNotificationKind.PlaylistChanged, _owner, "Workout", Count: 1));
        _now = _now.AddMinutes(5);
        var transport = new Transport();
        await RunNextAsync(Handler(transport));
        var body = JsonDocument.Parse(transport.Bodies.Single()).RootElement;
        Assert.Equal(1, body.GetProperty("version").GetInt32());
        Assert.Equal("allstarr.notification", body.GetProperty("type").GetString());
        Assert.Equal("playlist-changed", body.GetProperty("event").GetString());
        Assert.False(body.GetProperty("test").GetBoolean());
        Assert.Equal("Playlist changed", body.GetProperty("heading").GetString());
        Assert.Equal("Your synced playlists changed: 5 added, 2 removed.", body.GetProperty("message").GetString());
        Assert.Equal(5, body.GetProperty("count").GetInt32());
        Assert.Equal(2, body.GetProperty("removed").GetInt32());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("link").ValueKind);
        Assert.Equal(2, body.GetProperty("items").GetArrayLength());
        Assert.Equal("Road trip", body.GetProperty("items")[0].GetProperty("title").GetString());
        Assert.True(Guid.TryParse(body.GetProperty("deliveryId").GetString(), out _));
        Assert.Equal(DateTimeOffset.Parse("2026-03-10T12:00:00Z"), body.GetProperty("occurredAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task TelegramAndGotifyKeepTheirTokensEncryptedAndSendTheirOwnRequests()
    {
        var telegram = await _alerts.SaveChannelAsync(Session(_admin), null, new("Chat", "telegram", true, true,
            "http://telegram-fixture.test", Events: new() { ["release-added"] = true }, Token: "123456:secret-bot-token-value-abcdefghij", ChatId: "-100987654321"), default);
        var gotify = await _alerts.SaveChannelAsync(Session(_admin), null, new("Phone", "gotify", true, true,
            "http://gotify-fixture.test/push", Events: new() { ["release-added"] = true }, Token: "gotify-app-token"), default);
        await Assert.ThrowsAsync<ArgumentException>(() => _alerts.SaveChannelAsync(Session(_admin), null,
            new("Chat", "telegram", true, true, Token: "not a token", ChatId: "1"), default));
        await Assert.ThrowsAsync<ArgumentException>(() => _alerts.SaveChannelAsync(Session(_admin), telegram.Id,
            new("Chat", "ntfy", true, true, null, telegram.Revision), default));
        await _service.RaiseAsync(new(ListenerNotificationKind.ReleaseAdded, null, "Third", "Portishead"));
        _now = _now.AddMinutes(5);
        var transport = new Transport();
        var handler = Handler(transport);
        await RunNextAsync(handler);
        await RunNextAsync(handler);
        var telegramRequest = transport.Requests.Single(item => item.RequestUri!.Host == "telegram-fixture.test");
        Assert.Equal("/bot123456:secret-bot-token-value-abcdefghij/sendMessage", telegramRequest.RequestUri!.AbsolutePath);
        var telegramBody = JsonDocument.Parse(transport.Bodies[transport.Requests.IndexOf(telegramRequest)]).RootElement;
        Assert.Equal("-100987654321", telegramBody.GetProperty("chat_id").GetString());
        Assert.Equal("New release on its way\nThird by Portishead is on its way to the library.", telegramBody.GetProperty("text").GetString());
        var gotifyRequest = transport.Requests.Single(item => item.RequestUri!.Host == "gotify-fixture.test");
        Assert.Equal("/push/message", gotifyRequest.RequestUri!.AbsolutePath);
        Assert.Equal("gotify-app-token", gotifyRequest.Headers.GetValues("X-Gotify-Key").Single());
        Assert.Equal("New release on its way", JsonDocument.Parse(transport.Bodies[transport.Requests.IndexOf(gotifyRequest)]).RootElement
            .GetProperty("title").GetString());
        await using var db = await _factory.CreateDbContextAsync();
        var stored = JsonSerializer.Serialize(new object[]
        {
            await db.NotificationChannels.ToArrayAsync(), await db.Jobs.ToArrayAsync(), await db.NotificationDeliveries.ToArrayAsync(),
            await _alerts.ReadAsync(Session(_admin), default), telegram, gotify
        });
        Assert.DoesNotContain("secret-bot-token", stored);
        Assert.DoesNotContain("gotify-app-token", stored);
        Assert.DoesNotContain("100987654321", stored);
    }

    [Fact]
    public async Task AppriseGetsTheMessageForEveryServiceSavedUnderItsKey()
    {
        await _alerts.SaveChannelAsync(Session(_admin), null, new("Everything", "apprise", true, true,
            "http://apprise-fixture.test/notify/allstarr", Events: new() { ["release-added"] = true }), default);
        await _service.RaiseAsync(new(ListenerNotificationKind.ReleaseAdded, null, "Third", "Portishead"));
        _now = _now.AddMinutes(5);
        var transport = new Transport();

        await RunNextAsync(Handler(transport));

        Assert.Equal("/notify/allstarr", Assert.Single(transport.Requests).RequestUri!.AbsolutePath);
        var body = JsonDocument.Parse(Assert.Single(transport.Bodies)).RootElement;
        Assert.Equal("New release on its way", body.GetProperty("title").GetString());
        Assert.Equal("Third by Portishead is on its way to the library.", body.GetProperty("body").GetString());
        Assert.Equal("all", body.GetProperty("tag").GetString());
    }

    [Fact]
    public async Task FailedDeliveryCanBeResentOnceTheChannelIsFixed()
    {
        var channel = await Channel(_owner);
        await _service.RaiseAsync(new(ListenerNotificationKind.WeeklyMixesReady, _owner));
        _now = _now.AddMinutes(5);
        var transport = new Transport { Status = HttpStatusCode.BadRequest };
        Assert.Equal(DurableJobCompletionKind.Failed, (await RunNextAsync(Handler(transport))).Kind);
        var log = JsonSerializer.SerializeToElement(await _alerts.ReadAsync(Session(_owner), default), Web).GetProperty("deliveries")[0];
        Assert.True(log.GetProperty("canResend").GetBoolean());
        Assert.Equal(1, log.GetProperty("items").GetInt32());
        var id = log.GetProperty("id").GetGuid();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _alerts.ResendAsync(Session(_other), id, default));
        await _alerts.SaveChannelAsync(Session(_owner), channel.Id, new("Push", "ntfy", true, false,
            "http://notification-fixture/topic-fixed", channel.Revision), default);
        await _alerts.ResendAsync(Session(_owner), id, default);
        transport.Status = HttpStatusCode.NoContent;
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await RunNextAsync(Handler(transport))).Kind);
        Assert.Equal("/topic-fixed", transport.Requests[^1].RequestUri!.AbsolutePath);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal("delivered", (await db.NotificationDeliveries.SingleAsync()).Status);
        await Assert.ThrowsAsync<ArgumentException>(() => _alerts.ResendAsync(Session(_owner), id, default));
    }

    [Fact]
    public async Task NewsTextIsCleanedAndAFailingQueueNeverReachesTheCaller()
    {
        await Channel(_owner);
        await _service.RaiseAsync(new(ListenerNotificationKind.WantedSongPlayable, _owner, "Glory\nBox\t ", new string('x', 300)));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var row = await db.ListenerNotifications.SingleAsync();
            Assert.Equal("Glory Box", row.Title);
            Assert.Equal(120, row.Artist!.Length);
        }
        await _database.DisposeAsync();
        await _service.RaiseAsync(new(ListenerNotificationKind.WantedSongPlayable, _owner, "Roads"));
        _database = await SqliteTestDatabase.CreateAsync();
    }

    [Fact]
    public async Task AlertSettingsApiServesEventsAndResend()
    {
        var controller = new ProblemAlertsController(_alerts, _service) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
        controller.HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] = Session(_admin);
        var settings = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await controller.Notifications(default)).Value, Web);
        Assert.Contains(settings.GetProperty("events").EnumerateArray(), item => item.GetProperty("kind").GetString() == "weekly-mixes-ready");
        Assert.Equal(403, Assert.IsType<ObjectResult>(await controller.Resend(Guid.NewGuid(), default)).StatusCode);
    }

    [Fact]
    public async Task ReleaseAnnouncementsBecomeFollowedArtistAndReleaseAddedNews()
    {
        var recorded = new RecordingListenerNotifications();
        var releases = new ReleaseNotifications(recorded);
        var notice = new allstarr.Core.NewReleases.ReleaseNotice(_owner, "entry-1", "Heligoland", "Massive Attack", "album", "2026-03-01", "deezer", "album-1");
        await releases.NewReleaseAsync(notice, default);
        var addition = Guid.NewGuid();
        await releases.ReleaseAddedAsync(notice, addition, "waitingForApproval", default);
        await releases.ReleaseAddedAsync(notice, addition, "adding", default);
        Assert.Equal([ListenerNotificationKind.FollowedArtistRelease, ListenerNotificationKind.ReleaseAdded], recorded.Raised.Select(item => item.Kind));
        Assert.All(recorded.Raised, item => Assert.Equal((_owner, "Heligoland", "Massive Attack"), (item.UserId, item.Title, item.Artist)));
        Assert.Equal($"release-added:{addition:N}", recorded.Raised[1].Key);
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed class Transport : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.NoContent;
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Add(request);
            Bodies.Add(await request.Content!.ReadAsStringAsync(token));
            return new HttpResponseMessage(Status);
        }
    }
}

/// <summary>Collects raised news for tests of the features that raise it.</summary>
internal sealed class RecordingListenerNotifications : IListenerNotifications
{
    public List<ListenerNotification> Raised { get; } = [];
    public Task RaiseAsync(ListenerNotification notification, CancellationToken token = default)
    {
        lock (Raised) Raised.Add(notification);
        return Task.CompletedTask;
    }
}
