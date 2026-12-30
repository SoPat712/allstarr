using System.Text.Json;
using allstarr.Core.ClientApi;
using allstarr.Core.Enrichment;
using allstarr.Core.Identity;
using allstarr.Core.Jobs;
using allstarr.Core.Protocols;
using allstarr.Core.NewReleases;
using allstarr.Core.Settings;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed partial class NewReleasesTests
{
    private static readonly ReleaseFollowRule AddAlbums = new(ReleaseFollowRule.AddToLibrary, ["album"]);

    private NewReleasesService RuleService(IReleaseNotifications? notifications = null) =>
        new(_factory, _clock, _router.Object, _settings.Object, jobs: _queue, notifications: notifications);

    [Fact]
    public async Task Follow_rules_default_to_notify_are_validated_and_survive_following_again()
    {
        Assert.Equal(ReleaseFollowRule.Notify, (await _service.HouseholdRuleAsync(default)).Action);
        Assert.Equal(ReleaseFollowRule.AllTypes, (await _service.HouseholdRuleAsync(default)).Types);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _service.SetRuleAsync(_first, "deezer", "a", null, AddAlbums));
        await Follow(_first);
        await Assert.ThrowsAsync<ArgumentException>(() => _service.SetRuleAsync(_first, "deezer", "a", null, new("download", ["album"])));
        await Assert.ThrowsAsync<ArgumentException>(() => _service.SetRuleAsync(_first, "deezer", "a", null, new(ReleaseFollowRule.AddToLibrary, ["mixtape"])));

        var saved = await _service.SetRuleAsync(_first, "deezer", "a", null, new(ReleaseFollowRule.AddToLibrary, ["single", "album"]));
        Assert.Equal(["album", "single"], saved.Rule!.Types);
        Assert.Equal(_clock.UtcNow, saved.RuleSince);
        _clock.UtcNow += TimeSpan.FromDays(1);
        await Follow(_first);
        var kept = Assert.Single(await _service.ListAsync(_first));
        Assert.Equal(ReleaseFollowRule.AddToLibrary, kept.Rule!.Action);
        Assert.Equal(saved.RuleSince, kept.RuleSince);
        Assert.Null((await _service.SetRuleAsync(_first, "deezer", "a", null, null)).Rule);
        Assert.Null(Assert.Single(await _service.ListAsync(_first)).RuleSince);
    }

    [Fact]
    public async Task A_rule_that_adds_queues_one_addition_per_release_within_two_weeks_and_after_it_was_switched_on()
    {
        _service = RuleService();
        _clock.UtcNow = new(2026, 10, 12, 12, 0, 0, TimeSpan.Zero);
        await Follow(_first);
        await Follow(_second);
        await _service.SetRuleAsync(_first, "deezer", "a", null, AddAlbums);
        _clock.UtcNow = new(2026, 10, 28, 12, 0, 0, TimeSpan.Zero);
        _albums = [Titled("fresh", "Fresh Album", "album", "2026-10-20"), Titled("single", "Fresh Single", "single", "2026-10-21"),
            Titled("before", "Before Switching On", "album", "2026-10-11"), Titled("live", "Fresh Album (Live at the Hall)", "album", "2026-10-22")];
        await Poll(_first);
        await Poll(_second);
        _clock.UtcNow += TimeSpan.FromDays(1);
        await Poll(_first);

        await using var db = _factory.CreateDbContext();
        var job = Assert.Single(await db.Jobs.Where(item => item.Type == ReleaseAdditionJob.Type).ToArrayAsync());
        Assert.Equal(_first, job.OwnerUserId);
        var notice = JsonSerializer.Deserialize<ReleaseNotice>(job.PayloadJson)!;
        Assert.Equal(("deezer", "fresh", "Fresh Album"), (notice.ProviderId, notice.AlbumId, notice.Title));
    }

    [Fact]
    public async Task The_household_default_adds_for_follows_without_their_own_rule_but_never_older_than_two_weeks()
    {
        _settings.Setup(value => value.GetManyAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, EffectiveRuntimeSetting>
            {
                [ReleaseSettingKeys.NewReleaseAction] = new(ReleaseSettingKeys.NewReleaseAction, RuntimeSettingValueType.String,
                    ReleaseFollowRule.AddToLibrary, ReleaseFollowRule.AddToLibrary, RuntimeSettingOrigin.Durable, 1, null, null, null),
                [ReleaseSettingKeys.AddTypes] = new(ReleaseSettingKeys.AddTypes, RuntimeSettingValueType.StringList,
                    new[] { "ep" }, "ep", RuntimeSettingOrigin.Durable, 1, null, null, null)
            });
        _service = RuleService();
        await Follow(_first);
        _albums = [Titled("recent-ep", "Recent", "ep", "2026-10-20"), Titled("old-ep", "Older", "ep", "2026-10-01"),
            Titled("album", "Album", "album", "2026-10-21")];
        await Poll(_first);
        await using var db = _factory.CreateDbContext();
        var job = Assert.Single(await db.Jobs.Where(item => item.Type == ReleaseAdditionJob.Type).ToArrayAsync());
        Assert.Equal("recent-ep", JsonSerializer.Deserialize<ReleaseNotice>(job.PayloadJson)!.AlbumId);
    }

    [Fact]
    public async Task New_releases_are_announced_once_and_the_first_check_only_remembers_what_is_there()
    {
        var announced = new List<ReleaseNotice>();
        var notifications = new Mock<IReleaseNotifications>();
        notifications.Setup(item => item.NewReleaseAsync(It.IsAny<ReleaseNotice>(), It.IsAny<CancellationToken>()))
            .Callback<ReleaseNotice, CancellationToken>((notice, _) => announced.Add(notice)).Returns(Task.CompletedTask);
        _service = RuleService(notifications.Object);
        await Follow(_first);
        _albums = [Titled("known", "Already Out", "album", "2026-10-20")];
        await Poll(_first);
        Assert.Empty(announced);

        _clock.UtcNow += TimeSpan.FromDays(1);
        _albums = [Titled("known", "Already Out", "album", "2026-10-20"), Titled("late", "Reached The Catalogue Late", "single", "2026-10-25")];
        await Poll(_first);
        _clock.UtcNow += TimeSpan.FromDays(1);
        await Poll(_first);
        var notice = Assert.Single(announced);
        Assert.Equal((_first, "Reached The Catalogue Late", "single"), (notice.OwnerUserId, notice.Title, notice.Type));
    }

    [Fact]
    public async Task A_rule_preview_lists_what_it_would_have_added_from_the_last_year_and_why_the_rest_is_skipped()
    {
        await Follow(_first);
        _albums = [Titled("one", "One", "album", "2026-03-01"), Titled("two", "Two", "single", "2026-09-01"),
            Titled("live", "One (Live at the Hall)", "album", "2026-05-01"), Titled("deluxe", "One (Deluxe)", "album", "2026-04-01"),
            Titled("old", "Zero", "album", "2025-06-01")];
        var preview = await _service.PreviewRuleAsync(_first, "deezer", "a", null, AddAlbums);
        Assert.Equal("known", preview.Status);
        Assert.Equal(["One"], preview.Added.Select(item => item.Title));
        Assert.Equal([("Two", "type"), ("One (Live at the Hall)", "live"), ("One (Deluxe)", "edition")],
            preview.Skipped.Select(item => (item.Title, item.Reason!)));
        await using (var db = _factory.CreateDbContext()) Assert.Empty(await db.Jobs.ToArrayAsync());
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _service.PreviewRuleAsync(_second, "deezer", "a", null, null));
    }

    [Fact]
    public async Task Release_addition_uses_the_album_add_with_one_request_key_and_explains_a_refusal()
    {
        var principal = new AllstarrPrincipal(_first, "subsonic", "main", _first.ToString(), "Listener", false);
        var context = new ProtocolExecutionContext(ProtocolKind.Subsonic, "main", _first.ToString(), principal,
            "releases", _clock.UtcNow.AddMinutes(5), default);
        var access = new Mock<IBackendLibraryAccessResolver>();
        access.Setup(item => item.ResolveUserAsync(_first, It.IsAny<CancellationToken>())).ReturnsAsync(new BackendLibraryAccessContext(context, new(true, ["music"])));
        var added = new List<(string ItemId, string Unit, string Key)>();
        var refuse = false;
        var notifications = new Mock<IReleaseNotifications>();
        var job = new ReleaseAdditionJob(access.Object, (_, item, key, _) =>
        {
            if (refuse) throw new PromotionException(PromotionFailure.NamingPatternNotSelected);
            added.Add((item.ItemId, item.Unit, key));
            return Task.FromResult(new ClientLibraryAddition(Guid.CreateVersion7(), item.ItemId, item.Unit, "waitingForApproval", "Waiting for household approval."));
        }, notifications.Object);
        var notice = new ReleaseNotice(_first, "entry", "Fresh Album", "Artist", "album", "2026-10-20", "deezer", "fresh");
        DurableJobExecutionContext Execution(Guid? owner) => new(new(Guid.CreateVersion7(), 1, ReleaseAdditionJob.Type,
            JsonSerializer.SerializeToElement(notice), owner, null, null, JsonDocument.Parse("{}").RootElement, "releases"), null!);

        Assert.Equal(DurableJobCompletionKind.Succeeded, (await job.ExecuteAsync(Execution(_first), default)).Kind);
        Assert.Equal(("ext-deezer-album-fresh", "album", ReleaseAdditionJob.RequestKey(_first, "deezer", "fresh")), Assert.Single(added));
        notifications.Verify(item => item.ReleaseAddedAsync(notice, It.IsAny<Guid>(), "waitingForApproval", It.IsAny<CancellationToken>()), Times.Once);
        Assert.True(ReleaseAdditionJob.RequestKey(_first, "deezer", "fresh").Length <= 100);

        Assert.Equal(DurableJobCompletionKind.Failed, (await job.ExecuteAsync(Execution(_second), default)).Kind);
        refuse = true;
        Assert.Equal(DurableJobCompletionKind.Failed, (await job.ExecuteAsync(Execution(_first), default)).Kind);
        Assert.Single(added);
    }
}
