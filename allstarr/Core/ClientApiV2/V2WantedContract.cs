using System.ComponentModel;
using System.Text.Json.Serialization;

namespace allstarr.Core.ClientApiV2;

public sealed record V2WantedList([property: JsonPropertyName("songs")] IReadOnlyList<V2WantedSong> Songs);

public sealed record V2WantedSong(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("kind"), Description("`playlist` for a synced playlist's song no service can play; `addition` for a library addition that stopped.")] string Kind,
    [property: JsonPropertyName("cause"), Description("`noMatch`, `needsReview`, `rejected` or `unavailable` for a playlist's song; `additionFailed` or `additionNeedsLook` for an addition.")] string Cause,
    [property: JsonPropertyName("reason"), Description("The cause as a sentence to show.")] string Reason,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("artist")] string Artist,
    [property: JsonPropertyName("attempts"), Description("How many times it was tried again.")] int Attempts,
    [property: JsonPropertyName("firstSeenAt")] DateTimeOffset FirstSeenAt,
    [property: JsonPropertyName("nextTryAt"), Description("When it is tried again: at once, then 4 hours, 24 hours and 7 days after each try, then weekly.")] DateTimeOffset NextTryAt)
{
    [JsonPropertyName("album"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Album { get; init; }

    [JsonPropertyName("lastTriedAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LastTriedAt { get; init; }

    [JsonPropertyName("waitingOn"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("Set when its last turn waited for a failing service (that service's id) or for the media server (`library`) instead of counting as a try.")]
    public string? WaitingOn { get; init; }

    [JsonPropertyName("mixId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("For a playlist's song: the synced playlist, as it is listed under /mixes.")]
    public string? MixId { get; init; }

    [JsonPropertyName("playlistName"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PlaylistName { get; init; }

    [JsonPropertyName("additionId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("For an addition: its id on /library/additions.")]
    public Guid? AdditionId { get; init; }

    [JsonPropertyName("trackId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TrackId { get; init; }
}
