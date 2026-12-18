namespace allstarr.Core.Notifications;

/// <summary>Good news a listener or the household may want to hear about outside the apps.</summary>
public enum ListenerNotificationKind
{
    FollowedArtistRelease,
    ReleaseAdded,
    LibraryRequestApproved,
    LibraryRequestAdded,
    LibraryRequestDeclined,
    LibraryAdditionFinished,
    LibraryAdditionNeedsReview,
    PlaylistChanged,
    WantedSongPlayable,
    WeeklyMixesReady,
    YearlyRecapReady
}

/// <summary>
/// One piece of good news. <paramref name="UserId"/> is the listener it is about; null means the whole household.
/// Only display text and counts travel: never a path, address, token or provider id. <paramref name="Key"/> makes a
/// repeated raise for the same change harmless (for example "library-request:{id}:approved").
/// </summary>
public sealed record ListenerNotification(ListenerNotificationKind Kind, Guid? UserId, string? Title = null,
    string? Artist = null, int? Count = null, int? Removed = null, string? Key = null);

/// <summary>Raises listener-facing notifications without knowing which channels want it.</summary>
public interface IListenerNotifications
{
    /// <summary>Queues the notification for every channel that wants it. Never throws for delivery problems.</summary>
    Task RaiseAsync(ListenerNotification notification, CancellationToken token = default);
}

/// <summary>An event's built-in wording for one piece of news and for a batch; {title}, {artist}, {count}, {removed}
/// and {link} are filled in.</summary>
public sealed record NotificationTemplate(string Single, string Batch);

public sealed record NotificationEventInfo(string Kind, string Group, string Heading, bool Household, bool Personal,
    string? Page, NotificationTemplate? Template);

/// <summary>The fixed list of notification events: their stable names, defaults, headings and dashboard pages.</summary>
public static class NotificationEvents
{
    public const string ProblemGroup = "problem", GoodNewsGroup = "good-news";

    // Problems keep reaching every channel unless a channel turns one off; good news reaches a listener's own
    // channels for their own events, and the household channel only for what an administrator acts on.
    public static readonly IReadOnlyList<NotificationEventInfo> All =
    [
        new("provider-login", ProblemGroup, "A source needs signing in again", true, true, null, null),
        new("source-failure", ProblemGroup, "A source keeps failing", true, true, null, null),
        new("disk-space", ProblemGroup, "Disk space is low", true, true, null, null),
        new("health-check", ProblemGroup, "A health check is failing", true, true, null, null),
        Good(ListenerNotificationKind.FollowedArtistRelease, "New release", false, true, "#/for-you",
            "{artist} released {title}.", "{count} new releases from artists you follow."),
        Good(ListenerNotificationKind.ReleaseAdded, "New release on its way", false, false, "#/library/to-library",
            "{title} by {artist} is on its way to the library.", "{count} new releases are on their way to the library."),
        Good(ListenerNotificationKind.LibraryRequestApproved, "Request approved", false, true, "#/activity",
            "Your request for {title} was approved.", "{count} of your requests were approved."),
        Good(ListenerNotificationKind.LibraryRequestAdded, "Request added", false, true, "#/activity",
            "{title} is now in your library.", "{count} of your requests are now in your library."),
        Good(ListenerNotificationKind.LibraryRequestDeclined, "Request declined", false, true, "#/activity",
            "Your request for {title} was declined.", "{count} of your requests were declined."),
        Good(ListenerNotificationKind.LibraryAdditionFinished, "Added to the library", false, true, "#/library/to-library",
            "{title} by {artist} was added to the library.", "{count} songs were added to the library."),
        Good(ListenerNotificationKind.LibraryAdditionNeedsReview, "Addition needs a look", true, true, "#/library/to-library",
            "{title} by {artist} needs a look before it can be added.", "{count} library additions need a look."),
        Good(ListenerNotificationKind.PlaylistChanged, "Playlist changed", false, true, "#/library/playlists",
            "{title} changed: {count} added, {removed} removed.", "Your synced playlists changed: {count} added, {removed} removed."),
        Good(ListenerNotificationKind.WantedSongPlayable, "Ready to play", false, true, "#/for-you",
            "{title} by {artist} can be played now.", "{count} songs you wanted can be played now."),
        Good(ListenerNotificationKind.WeeklyMixesReady, "Weekly mixes", false, true, "#/for-you",
            "Your weekly mixes are ready.", "Your weekly mixes are ready."),
        Good(ListenerNotificationKind.YearlyRecapReady, "Your year in music", false, true, "#/for-you",
            "Your {title} recap is ready.", "Your recaps are ready.")
    ];

    private static readonly Dictionary<string, NotificationEventInfo> ByName = All.ToDictionary(item => item.Kind, StringComparer.Ordinal);

    private static NotificationEventInfo Good(ListenerNotificationKind kind, string heading, bool household, bool personal,
        string page, string single, string batch) => new(Name(kind), GoodNewsGroup, heading, household, personal, page, new(single, batch));

    public static string Name(ListenerNotificationKind kind) => kind switch
    {
        ListenerNotificationKind.FollowedArtistRelease => "followed-artist-release",
        ListenerNotificationKind.ReleaseAdded => "release-added",
        ListenerNotificationKind.LibraryRequestApproved => "library-request-approved",
        ListenerNotificationKind.LibraryRequestAdded => "library-request-added",
        ListenerNotificationKind.LibraryRequestDeclined => "library-request-declined",
        ListenerNotificationKind.LibraryAdditionFinished => "library-addition-finished",
        ListenerNotificationKind.LibraryAdditionNeedsReview => "library-addition-needs-review",
        ListenerNotificationKind.PlaylistChanged => "playlist-changed",
        ListenerNotificationKind.WantedSongPlayable => "wanted-song-playable",
        ListenerNotificationKind.WeeklyMixesReady => "weekly-mixes-ready",
        ListenerNotificationKind.YearlyRecapReady => "yearly-recap-ready",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static NotificationEventInfo? Find(string kind) => ByName.GetValueOrDefault(kind);
    public static bool IsGoodNews(string kind) => Find(kind)?.Group == GoodNewsGroup;

    /// <summary>Whether a channel wants an event. A listener's own channel hears household-wide news only when turned on.</summary>
    public static bool Wants(IReadOnlyDictionary<string, bool> overrides, bool household, string kind, bool householdWide = false)
    {
        if (overrides.TryGetValue(kind, out var chosen)) return chosen;
        if (!household && householdWide) return false;
        return Find(kind) is { } info && (household ? info.Household : info.Personal);
    }

    public static IReadOnlyDictionary<string, bool> Effective(IReadOnlyDictionary<string, bool> overrides, bool household) =>
        All.ToDictionary(item => item.Kind, item => Wants(overrides, household, item.Kind), StringComparer.Ordinal);
}
