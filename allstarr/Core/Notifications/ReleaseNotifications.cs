using allstarr.Core.NewReleases;

namespace allstarr.Core.Notifications;

/// <summary>Turns the release feature's announcements into listener notifications.</summary>
public sealed class ReleaseNotifications(IListenerNotifications notifications) : IReleaseNotifications
{
    public Task NewReleaseAsync(ReleaseNotice release, CancellationToken cancellationToken) =>
        notifications.RaiseAsync(new(ListenerNotificationKind.FollowedArtistRelease, release.OwnerUserId, release.Title, release.Artist,
            Key: $"release:{release.ReleaseId}"), cancellationToken);

    // A release waiting for approval is told through its library request; the rest are on their way to the library.
    public Task ReleaseAddedAsync(ReleaseNotice release, Guid additionId, string state, CancellationToken cancellationToken) =>
        state == "waitingForApproval" ? Task.CompletedTask : notifications.RaiseAsync(new(ListenerNotificationKind.ReleaseAdded,
            release.OwnerUserId, release.Title, release.Artist, Key: $"release-added:{additionId:N}"), cancellationToken);
}
