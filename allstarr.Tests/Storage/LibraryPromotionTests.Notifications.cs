using allstarr.Core.ClientEvents;
using allstarr.Core.Notifications;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed partial class LibraryPromotionTests
{
    [Fact]
    public async Task PromotionRequestDecisionsTellTheListenerWhoAsked()
    {
        await SetPromotionRoleAsync(false, false);
        var administrator = await AddPromotionUserAsync(true);
        var notifications = new RecordingListenerNotifications();
        var batch = RequestService(notifications: notifications);
        var pending = (await batch.StartOrRequestAsync(Context, Request())).Request!;
        Assert.Empty(notifications.Raised);
        await batch.ApproveRequestAsync(administrator, pending.Id);
        var approved = Assert.Single(notifications.Raised, item => item.Kind == ListenerNotificationKind.LibraryRequestApproved);
        Assert.Equal(owner, approved.UserId);
        Assert.Equal("Album", approved.Title);
        Assert.Equal("Artist", approved.Artist);
        Assert.Equal($"library-request:{pending.Id:N}:approved", approved.Key);
        // The addition the approval started is told through the request, not again as the listener's own addition.
        Assert.DoesNotContain(notifications.Raised, item => item.Kind == ListenerNotificationKind.LibraryAdditionFinished);
    }

    [Fact]
    public async Task PromotionDeclineTellsTheListenerWithoutRepeatingTheNote()
    {
        await SetPromotionRoleAsync(false, false);
        var administrator = await AddPromotionUserAsync(true);
        var notifications = new RecordingListenerNotifications();
        var batch = RequestService(notifications: notifications);
        var pending = (await batch.StartOrRequestAsync(Context, Request())).Request!;
        await batch.DeclineRequestAsync(administrator, pending.Id, "Already on the shelf.");
        var declined = Assert.Single(notifications.Raised);
        Assert.Equal(ListenerNotificationKind.LibraryRequestDeclined, declined.Kind);
        Assert.Equal(owner, declined.UserId);
        Assert.DoesNotContain("shelf", declined.Title + declined.Artist);
    }

    [Fact]
    public async Task PromotionFinishedAdditionTellsItsOwnerOnce()
    {
        var notifications = new RecordingListenerNotifications();
        var batch = RequestService(clientEvents: Mock.Of<IClientEventPublisher>(), notifications: notifications);
        var run = await batch.StartAsync(Context, Request());
        await using (var db = factory.CreateDbContext())
        {
            (await db.Set<PromotionRunRecord>().SingleAsync(item => item.Id == run.Id)).Outcome = "Placed";
            await db.SaveChangesAsync();
        }
        await batch.PublishLinkedAdditionsAsync(owner, recordingId, default);
        var finished = Assert.Single(notifications.Raised, item => item.Kind == ListenerNotificationKind.LibraryAdditionFinished);
        Assert.Equal(owner, finished.UserId);
        Assert.Equal($"library-run:{run.Id:N}:done", finished.Key);
    }
}
