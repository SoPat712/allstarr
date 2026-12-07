namespace allstarr.Core.Wanted;

/// <summary>A wanted song that became playable, or was added to the library, so a listener can be told.</summary>
/// <param name="Outcome"><c>playable</c> for a playlist's song a service can now play; <c>added</c> for a finished addition.</param>
public sealed record WantedSongNotice(Guid WantedId, string Kind, string Outcome, string Title, string Artist, string? PlaylistName,
    Guid? PlaylistLinkId, Guid? PromotionRunId);

/// <summary>Where news for one listener goes beyond the apps' live event stream, such as a push or a mail.</summary>
public interface IListenerNotifications
{
    Task WantedSongResolvedAsync(Guid listenerId, WantedSongNotice notice, CancellationToken token);
}

/// <summary>Sends nothing; the live event stream already tells the listener's open apps.</summary>
public sealed class NoListenerNotifications : IListenerNotifications
{
    public Task WantedSongResolvedAsync(Guid listenerId, WantedSongNotice notice, CancellationToken token) => Task.CompletedTask;
}
