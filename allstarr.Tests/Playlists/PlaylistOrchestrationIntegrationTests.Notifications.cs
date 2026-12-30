using allstarr.Core.Matching;
using allstarr.Core.Notifications;
using allstarr.Core.Playlists;
using allstarr.Core.Storage;

namespace allstarr.Tests;

public sealed partial class PlaylistOrchestrationIntegrationTests
{
    [Fact]
    public async Task Playlist_that_grew_or_lost_songs_raises_one_notice_with_counts_but_its_first_sync_does_not()
    {
        var notifications = new RecordingListenerNotifications();
        var service = new PlaylistOrchestrationService(_factory, _source, new FakeTargetResolver(_target), new PlaylistMaterializationPlanner(),
            new TrackMatchDecisionEngine(), _trackMatches, new TestClock(_now), new KeyedAsyncLock(), new TestBackendLibraryAccess(_factory, "music"),
            notifications: notifications);
        await SetLink(mode: PlaylistLinkMode.Virtual);
        _source.Snapshot = Snapshot("first", Entry(0, "entry-a", "source-1", "One"), Entry(1, "entry-b", "source-2", "Two"));
        await service.RefreshAsync(Context(), _link);
        Assert.Empty(notifications.Raised);
        _source.Snapshot = Snapshot("second", Entry(0, "entry-a", "source-1", "One"), Entry(1, "entry-c", "source-3", "Three"),
            Entry(2, "entry-d", "source-4", "Four"));
        await service.RefreshAsync(Context(), _link);
        await service.RefreshAsync(Context(), _link);
        // A repeated sync of the same snapshot raises the same key, which the notification owner queues once.
        Assert.Single(notifications.Raised.Select(item => item.Key).Distinct());
        var notice = notifications.Raised[0];
        Assert.Equal(ListenerNotificationKind.PlaylistChanged, notice.Kind);
        Assert.Equal(_user, notice.UserId);
        Assert.Equal(2, notice.Count);
        Assert.Equal(1, notice.Removed);
        Assert.False(string.IsNullOrWhiteSpace(notice.Title));
    }
}
