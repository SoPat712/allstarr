using System.Text.Json.Serialization;

namespace allstarr.Core.Releases;

/// <summary>What happens to a followed artist's new releases: listed only (notify), or also added to the library
/// through the usual approval rules; which kinds are added; and which kinds New releases lists at all.</summary>
public sealed record ReleaseFollowRule(string Action, string[] Types, bool IncludeLive = false, bool IncludeRemixes = false,
    bool IncludeCompilations = false)
{
    public const string Notify = "notify", AddToLibrary = "addToLibrary";
    public static readonly string[] AllTypes = ["album", "ep", "single"];

    [JsonIgnore]
    public ReleaseContentSwitches Switches => new(IncludeLive, IncludeRemixes, IncludeCompilations);

    /// <summary>Whether a release of this kind is added; a release of unknown kind counts as an album.</summary>
    public bool Adds(string type) => Types.Contains(type == "unknown" ? "album" : type, StringComparer.Ordinal);

    public ReleaseFollowRule Validated()
    {
        if (Action is not (Notify or AddToLibrary)) throw new ArgumentException("Choose notify or addToLibrary.");
        if (Types is not { Length: > 0 } || Types.Any(type => !AllTypes.Contains(type, StringComparer.Ordinal)))
            throw new ArgumentException("Choose one or more of album, ep and single.");
        return this with { Types = AllTypes.Where(Types.Contains).ToArray() };
    }
}

/// <summary>A followed artist's release, as a notification would describe it.</summary>
public sealed record ReleaseNotice(Guid OwnerUserId, string ReleaseId, string Title, string Artist, string Type,
    string? ReleaseDate, string ProviderId, string AlbumId);

/// <summary>Where "new release from a followed artist" and "release added" are announced. The built-in one does
/// nothing; a notifications feature replaces it.</summary>
public interface IReleaseNotifications
{
    /// <summary>A followed artist's release came out (or reached a catalogue late) in the last two weeks.</summary>
    Task NewReleaseAsync(ReleaseNotice release, CancellationToken cancellationToken);

    /// <summary>A follow rule or an "add when it's out" started adding a release; <paramref name="state"/> is the
    /// library addition's state (adding, waitingForApproval, done).</summary>
    Task ReleaseAddedAsync(ReleaseNotice release, Guid additionId, string state, CancellationToken cancellationToken);
}

public sealed class NoReleaseNotifications : IReleaseNotifications
{
    public Task NewReleaseAsync(ReleaseNotice release, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task ReleaseAddedAsync(ReleaseNotice release, Guid additionId, string state, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed record ReleaseCalendarAddress(string Path, string? Url);

public sealed record ReleaseRulePreviewItem(string Title, string Type, string? ReleaseDate, string? Reason = null);

/// <summary>What a rule would have added from the artist's last year, and what it would have skipped and why.
/// Status is known, or unavailable when no service could list the artist's releases.</summary>
public sealed record ReleaseRulePreview(ReleaseFollowRule Rule, IReadOnlyList<ReleaseRulePreviewItem> Added,
    IReadOnlyList<ReleaseRulePreviewItem> Skipped, string Status);
