using System.Text.Json.Serialization;
using allstarr.Core.ClientApi;

namespace allstarr.Core.ClientApiV2;

public sealed record V2Mixes([property: JsonPropertyName("mixes")] IReadOnlyList<V2Mix> Mixes);

public sealed record V2Mix(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("state")] ClientMixState State,
    [property: JsonPropertyName("itemCount")] int ItemCount,
    [property: JsonPropertyName("durationMs")] long DurationMs,
    [property: JsonPropertyName("updatedAt")] DateTimeOffset? UpdatedAt,
    [property: JsonPropertyName("coverUrl")] string CoverUrl,
    [property: JsonPropertyName("inApps")] bool InApps,
    [property: JsonPropertyName("playlistId")] string? PlaylistId,
    [property: JsonPropertyName("section")] string Section,
    [property: JsonPropertyName("source")] string? Source,
    [property: JsonPropertyName("sourcePlaylistId")] string? SourcePlaylistId,
    [property: JsonPropertyName("appsUnavailableReason")] string? AppsUnavailableReason)
{
    [JsonPropertyName("playlistLibraryId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     System.ComponentModel.Description("The media server's id for the mix's playlist, which /Playlists routes take.")]
    public string? PlaylistLibraryId { get; init; }

    [JsonPropertyName("sourceName"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     System.ComponentModel.Description("The name to show for the source; present whenever the mix has one.")]
    public string? SourceName { get; init; }

    [JsonPropertyName("artworkUrls"), System.ComponentModel.Description("Covers of the mix's songs, for tiling when the mix has no cover of its own.")]
    public IReadOnlyList<string> ArtworkUrls { get; init; } = [];

    [JsonPropertyName("coverage"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     System.ComponentModel.Description("For a synced playlist: how many of its songs some source can play, of all its songs. The rest are on /me/wanted.")]
    public ClientMixCoverage? Coverage { get; init; }
}

public sealed record V2MixTracks(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("updatedAt")] DateTimeOffset? UpdatedAt,
    [property: JsonPropertyName("tracks")] IReadOnlyList<V2Track> Tracks,
    [property: JsonPropertyName("missing")] IReadOnlyList<string> Missing);
