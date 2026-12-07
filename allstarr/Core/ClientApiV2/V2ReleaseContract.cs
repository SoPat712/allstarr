using System.ComponentModel;
using System.Text.Json.Serialization;

namespace allstarr.Core.ClientApiV2;

public sealed record V2ReleaseArtist(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("imageUrl")] string? ImageUrl)
{
    [JsonPropertyName("libraryId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), Description("The media server artist when it is in the library.")]
    public string? LibraryId => V2Ids.LibrarySource(Id, V2IdKind.Artist);

    [JsonPropertyName("aliases"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), Description("The older service id of an artist that is not in the library, which the media-server routes accept.")]
    public IReadOnlyList<string>? Aliases => V2Ids.ServiceSource(Id, V2IdKind.Artist) is { } source ? [source] : null;
}

public sealed record V2Release(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("releaseDate")] string? ReleaseDate,
    [property: JsonPropertyName("artist")] V2ReleaseArtist Artist,
    [property: JsonPropertyName("albumId")] string AlbumId,
    [property: JsonPropertyName("coverUrl")] string CoverUrl)
{
    [JsonPropertyName("albumLibraryId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), Description("The media server album when it is in the library.")]
    public string? AlbumLibraryId => V2Ids.LibrarySource(AlbumId, V2IdKind.Album);

    [JsonPropertyName("albumAliases"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), Description("The older service id of an album that is not in the library, which the media-server routes accept.")]
    public IReadOnlyList<string>? AlbumAliases => V2Ids.ServiceSource(AlbumId, V2IdKind.Album) is { } source ? [source] : null;
}

public sealed record V2Releases(
    [property: JsonPropertyName("releases")] IReadOnlyList<V2Release> Releases,
    [property: JsonPropertyName("followedArtists")] IReadOnlyList<V2ReleaseArtist> FollowedArtists,
    [property: JsonPropertyName("upcoming"), Description("Announced releases of followed artists with a date after today, soonest first (session feature upcomingReleases).")]
    IReadOnlyList<V2UpcomingRelease> Upcoming);

public sealed record V2UpcomingRelease(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("releaseDate")] string ReleaseDate,
    [property: JsonPropertyName("datePrecision"), Description("day or month.")] string DatePrecision,
    [property: JsonPropertyName("artist")] V2ReleaseArtist Artist,
    [property: JsonPropertyName("albumId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
        Description("The service album when a service already lists the release.")] string? AlbumId,
    [property: JsonPropertyName("preAdded"), Description("True when the listener asked for it to be added to the library on release day.")] bool PreAdded);

public sealed record V2ReleaseCalendar(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("url"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
        Description("The full address to give a calendar app, when the music address is known.")] string? Url);

[Description("What happens to a followed artist's new releases: action notify lists them; addToLibrary also adds each one of the chosen kinds on release day through the usual library approval. The include switches bring live, remix and compilation releases into the list.")]
public sealed record V2FollowRule(
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("types")] IReadOnlyList<string> Types,
    [property: JsonPropertyName("includeLive")] bool IncludeLive,
    [property: JsonPropertyName("includeRemixes")] bool IncludeRemixes,
    [property: JsonPropertyName("includeCompilations")] bool IncludeCompilations);

public sealed record V2ArtistFollowRule(
    [property: JsonPropertyName("rule")] V2FollowRule Rule,
    [property: JsonPropertyName("householdDefault"), Description("True when this follow uses the household default rather than its own rule.")] bool HouseholdDefault);

public sealed record V2SetFollowRule(
    [property: JsonPropertyName("rule"), Description("The follow's own rule, or null to use the household default.")] V2FollowRule? Rule);

public sealed record V2FollowRulePreviewItem(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("releaseDate")] string? ReleaseDate,
    [property: JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
        Description("Why it would be skipped: type, edition, covered, live, remix, compilation, appearance, reissue or date-unknown.")] string? Reason);

public sealed record V2FollowRulePreview(
    [property: JsonPropertyName("rule")] V2FollowRule Rule,
    [property: JsonPropertyName("added")] IReadOnlyList<V2FollowRulePreviewItem> Added,
    [property: JsonPropertyName("skipped")] IReadOnlyList<V2FollowRulePreviewItem> Skipped,
    [property: JsonPropertyName("status"), Description("known, or unavailable when no service could list the artist's releases.")] string Status);

public sealed record V2ArtistFollow(
    [property: JsonPropertyName("followed")] bool Followed,
    [property: JsonPropertyName("artist")] V2ReleaseArtist Artist);
