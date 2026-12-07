using allstarr.Core.Music;
using allstarr.Core.Notifications;
using allstarr.Core.Operations;
using Moq;

namespace allstarr.Tests;

public sealed class PersonalMixNotificationTests
{
    [Fact]
    public async Task ScheduledWeeklyMixesRaiseOneNoticeAndDailyBlendsNone()
    {
        var clock = new Mock<IPlatformClock>();
        clock.SetupGet(item => item.UtcNow).Returns(new DateTimeOffset(2026, 3, 9, 5, 0, 0, TimeSpan.Zero));
        var notifications = new RecordingListenerNotifications();
        var owner = Guid.NewGuid();
        var mixes = new PersonalMixService(null!, clock.Object, null!, null!, null!, null!, null!, null!, null!, null!,
            notifications: notifications);
        await mixes.NotifyWeeklyMixesAsync(owner, ["daily-1", "daily-2"], default);
        Assert.Empty(notifications.Raised);
        await mixes.NotifyWeeklyMixesAsync(owner, ["daily-1", "discover-weekly", "rewind"], default);
        var notice = Assert.Single(notifications.Raised);
        Assert.Equal(ListenerNotificationKind.WeeklyMixesReady, notice.Kind);
        Assert.Equal(owner, notice.UserId);
        Assert.Equal(2, notice.Count);
        Assert.Equal("mixes:2026-03-09:discover-weekly,rewind", notice.Key);
    }
}
