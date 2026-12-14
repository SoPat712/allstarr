using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace allstarr.Core.ClientApiV2;

public sealed record V2SmartPlaylists([property: JsonPropertyName("smartPlaylists")] IReadOnlyList<V2SmartPlaylist> SmartPlaylists);

[Description("A listener's smart playlist: rules in Navidrome's .nsp shape, kept current by Allstarr and shown in every app as a read-only playlist.")]
public sealed record V2SmartPlaylist(
    [property: JsonPropertyName("id"), Description("sp_ followed by 32 hex digits.")] string Id,
    [property: JsonPropertyName("kind"), Description("rules for a smart playlist, recipe for a designed mix.")] string Kind,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description"), Description("The rules in words, also shown by apps as the playlist's description.")] string Description,
    [property: JsonPropertyName("rules"), Description("{\"all\"|\"any\": [rule or group]}; a rule is {operator: {field: value}}. See /smart-playlists/fields.")] JsonElement? Rules,
    [property: JsonPropertyName("sort")] string? Sort,
    [property: JsonPropertyName("order")] string? Order,
    [property: JsonPropertyName("limit")] int? Limit,
    [property: JsonPropertyName("inApps"), Description("Shown in the listener's apps as a playlist.")] bool InApps,
    [property: JsonPropertyName("timeZoneId")] string TimeZoneId,
    [property: JsonPropertyName("revision"), Description("Send back as expectedRevision to refuse saving over a change made elsewhere.")] long Revision,
    [property: JsonPropertyName("itemCount")] int ItemCount,
    [property: JsonPropertyName("matched"), Description("Songs that met the rules before the limit.")] int Matched,
    [property: JsonPropertyName("durationMs")] long DurationMs,
    [property: JsonPropertyName("updatedAt"), Description("When its songs were last worked out.")] DateTimeOffset? UpdatedAt,
    [property: JsonPropertyName("definitionUpdatedAt")] DateTimeOffset DefinitionUpdatedAt,
    [property: JsonPropertyName("playlistId"), Description("The playlist's id for /tracks and other playlist routes.")] string PlaylistId,
    [property: JsonPropertyName("playlistLibraryId"), Description("The media server's id for the playlist, which /Playlists routes take.")] string PlaylistLibraryId,
    [property: JsonPropertyName("shortfall")] string? Shortfall)
{
    [JsonPropertyName("recipe"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("For kind recipe, a mix the listener designed: size, sources with their shares, and when it is made again.")]
    public V2MixRecipe? Recipe { get; init; }
}

public sealed record V2MixRecipe(
    [property: JsonPropertyName("size"), Description("10–100 songs.")] int Size,
    [property: JsonPropertyName("ingredients"), Description("One to six sources whose shares add up to 100.")] IReadOnlyList<V2MixRecipeIngredient> Ingredients,
    [property: JsonPropertyName("hour"), Description("Hour of the day it is made, 0–23, in timeZoneId.")] int Hour = 6,
    [property: JsonPropertyName("weekday"), Description("0 (Sunday) to 6, or null for every day.")] int? Weekday = null,
    [property: JsonPropertyName("broaden"), Description("Widen the sources when too few songs qualify; the rules are never loosened.")] bool Broaden = true);

public sealed record V2MixRecipeIngredient(
    [property: JsonPropertyName("source"), Description("followed, similar, rediscover, hearted, top or unplayed.")] string Source,
    [property: JsonPropertyName("share"), Description("Percent of the mix.")] int Share);

public sealed record V2SmartPlaylistInput(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("rules")] JsonElement? Rules,
    [property: JsonPropertyName("sort"), Description("A field, or several separated by commas; a leading - sorts that field descending. random is steady for a day.")] string? Sort = null,
    [property: JsonPropertyName("order"), Description("asc or desc; desc flips every sort field.")] string? Order = null,
    [property: JsonPropertyName("limit"), Description("1–1000 songs; at most 1000 when left out.")] int? Limit = null,
    [property: JsonPropertyName("inApps")] bool InApps = true,
    [property: JsonPropertyName("timeZoneId"), Description("The listener's zone for day boundaries; UTC when left out.")] string? TimeZoneId = null,
    [property: JsonPropertyName("expectedRevision"), Description("On update, the revision last read; a different stored revision returns 409.")] long? ExpectedRevision = null,
    [property: JsonPropertyName("recipe"), Description("Makes this a designed mix; rules then act as exclusions and may be left out.")] V2MixRecipe? Recipe = null);

public sealed record V2SmartPlaylistPreview(
    [property: JsonPropertyName("matched"), Description("Songs that meet the rules now, before the limit.")] int Matched,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("tracks"), Description("The first 50 songs in playlist order.")] IReadOnlyList<V2Track> Tracks,
    [property: JsonPropertyName("missing")] IReadOnlyList<string> Missing,
    [property: JsonPropertyName("shortfall")] string? Shortfall);

public sealed record V2SmartPlaylistTracks(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("updatedAt")] DateTimeOffset? UpdatedAt,
    [property: JsonPropertyName("tracks")] IReadOnlyList<V2Track> Tracks,
    [property: JsonPropertyName("missing")] IReadOnlyList<string> Missing);

public sealed record V2SmartPlaylistFields(
    [property: JsonPropertyName("fields")] IReadOnlyList<V2SmartPlaylistField> Fields,
    [property: JsonPropertyName("playlistOperators"), Description("Operators taking {\"id\": playlist id}: another smart playlist or a mix.")] IReadOnlyList<string> PlaylistOperators,
    [property: JsonPropertyName("sorts")] IReadOnlyList<string> Sorts,
    [property: JsonPropertyName("maximumLimit")] int MaximumLimit,
    [property: JsonPropertyName("maximumRules")] int MaximumRules)
{
    [JsonPropertyName("recipeSources")]
    public IReadOnlyList<string> RecipeSources { get; init; } = [];
}

public sealed record V2SmartPlaylistField(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("type"), Description("text, tags, number, date or boolean.")] string Type,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("operators")] IReadOnlyList<string> Operators,
    [property: JsonPropertyName("unit")] string? Unit);

public sealed record V2SmartPlaylistRefresh([property: JsonPropertyName("jobId")] Guid JobId);
