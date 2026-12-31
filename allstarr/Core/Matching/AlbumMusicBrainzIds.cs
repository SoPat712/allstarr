using System.Text.Json;

namespace allstarr.Core.Matching;

/// <summary>The MusicBrainz release a library album's tags name, and the group that release belongs to when they say so.</summary>
internal sealed record AlbumMusicBrainzIds(string Release, string? Group)
{
    /// <summary>The ids a media server's album item carries, or null when it names no release.</summary>
    internal static AlbumMusicBrainzIds? Of(JsonElement album) =>
        album.TryGetProperty("ProviderIds", out var ids) && ids.ValueKind == JsonValueKind.Object
            ? Of(ids.EnumerateObject().Where(id => id.Value.ValueKind == JsonValueKind.String)
                .Select(id => new KeyValuePair<string, string>(id.Name, id.Value.GetString()!)).ToArray())
            : null;

    internal static AlbumMusicBrainzIds? Of(IReadOnlyCollection<KeyValuePair<string, string>> ids)
    {
        string? Named(string name) => ids.Where(id => id.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(id => Guid.TryParse(id.Value, out var parsed) && parsed != Guid.Empty ? parsed.ToString() : null).FirstOrDefault(id => id != null);
        return Named("MusicBrainzAlbum") is { } release ? new(release, Named("MusicBrainzReleaseGroup")) : null;
    }
}
