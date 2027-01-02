using System.Text.Json.Serialization;
using allstarr.Core.Favorites;
using allstarr.Core.Music;

namespace allstarr.Core.ClientApi;

public sealed record ItemDetailsResponse(
    [property: JsonPropertyName("items")] IReadOnlyList<ItemDetails> Items,
    [property: JsonPropertyName("missing")] IReadOnlyList<string> Missing)
{
    /// <summary>A read asked to leave out match summaries left some out; a full read may show other matches.</summary>
    internal bool MatchesLeftOut { get; init; }
}

public sealed record ItemDetails(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("isExternal")] bool IsExternal,
    [property: JsonPropertyName("canonicalRecordingId")] string? CanonicalRecordingId,
    [property: JsonPropertyName("isrc")] string? Isrc,
    [property: JsonPropertyName("provider")] ItemDetailsProvider? Provider,
    [property: JsonPropertyName("audio")] ItemDetailsAudio? Audio,
    [property: JsonPropertyName("explicit")] bool? Explicit,
    [property: JsonPropertyName("saved")] bool Saved,
    [property: JsonPropertyName("keep")] ItemDetailsKeep Keep,
    [property: JsonPropertyName("match")] ItemDetailsMatch? Match,
    [property: JsonPropertyName("lyrics")] ItemDetailsLyrics Lyrics)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? PlayCount { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DateTimeOffset? LastPlayedAt { get; init; }

    /// <summary>The song's recording is linked to one service, the one named as its provider, and to no file of the listener's.</summary>
    internal bool OnlyAtProvider { get; init; }

    /// <summary>Artists a library song's file leaves out and its services name.</summary>
    internal IReadOnlyList<SongGuest> Guests { get; init; } = [];
}

public sealed record ItemDetailsProvider(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("iconUrl")] string? IconUrl,
    [property: JsonPropertyName("glyphUrl")] string? GlyphUrl = null);

public sealed record ItemDetailsAudio(
    [property: JsonPropertyName("codec")] string? Codec,
    [property: JsonPropertyName("bitDepth")] int? BitDepth,
    [property: JsonPropertyName("sampleRate")] int? SampleRate,
    [property: JsonPropertyName("bitrate")] int? Bitrate);

public sealed record ItemDetailsKeep(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("progress")] double? Progress)
{
    /// <summary>When a keep whose download waits its turn, or waits for a paused service, starts again.</summary>
    [JsonPropertyName("waitingUntil"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? WaitingUntil { get; init; }

    internal static ItemDetailsKeep For(FavoriteActionRecord? action) => new(action?.State switch
    {
        FavoriteActionState.Pending or FavoriteActionState.Running => "inProgress",
        FavoriteActionState.Failed => "failed",
        _ => "none"
    }, null)
    { WaitingUntil = action?.State == FavoriteActionState.Pending ? action.WaitingUntil : null };
}

public sealed record ItemDetailsMatch(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("confidence")] double? Confidence,
    [property: JsonPropertyName("authority")] string Authority);

public sealed record ItemDetailsLyrics(
    [property: JsonPropertyName("available")] bool Available,
    [property: JsonPropertyName("format")] string? Format,
    [property: JsonPropertyName("source")] string? Source);
