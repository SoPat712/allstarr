using System.Text.Json;
using allstarr.Core.ClientApi;
using allstarr.Core.Playlists;

namespace allstarr.Core.ClientEvents;

public interface IClientEventPublisher
{
    void Publish(Guid userId, ClientEvent value, string? deviceId = null);
}

public sealed record ClientEvent(string Type, string Key, string Json)
{
    public static ClientEvent Keep(string itemId, string state, double? progress = null, DateTimeOffset? waitingUntil = null) =>
        Create("keep.updated", itemId, waitingUntil is { } until ? new { itemId, state, waitingUntil = until } :
            progress is { } value && double.IsFinite(value)
            ? new { itemId, state, progress = Math.Clamp(value, 0, 1) } : (object)new { itemId, state });
    public static ClientEvent Match(string itemId, string state) => Create("match.updated", itemId, new { itemId, state });
    public static ClientEvent Lyrics(string itemId, object revision) => Create("lyrics.updated", itemId, new { itemId, revision });
    // The mix's Jellyfin playlist id comes along so apps that read mixes as playlists can refresh them.
    public static ClientEvent Mix(Guid mixId) => Create("mix.updated", mixId.ToString("D"),
        new { mixId, playlistId = PlaylistVirtualizationService.CreateProtocolId(mixId) });
    // A listener's smart playlist or designed mix holds different songs, or is gone.
    public static ClientEvent SmartPlaylist(Guid id) => Create("smartPlaylist.updated", id.ToString("D"),
        new { smartPlaylistId = "sp_" + id.ToString("N"), playlistId = PlaylistVirtualizationService.CreateProtocolId(id) });
    public static ClientEvent Releases(int count) => Create("releases.updated", "inbox", new { count });
    public static ClientEvent Preferences(string field) => Create("preferences.updated", field, new { field });
    public static ClientEvent Playback(string itemId) => Create("playback.updated", itemId, new { itemId });
    // A song's measured loudness or transitions were stored, so apps can level and blend it during its first play.
    public static ClientEvent Loudness(string itemId, IReadOnlyList<string>? changed = null) =>
        Create("loudness.updated", itemId, new { itemId, changed = changed ?? ["loudness"] });
    public static ClientEvent LibraryAddition(ClientLibraryAddition value) => Create("libraryAddition.updated", value.Id.ToString("D"), value);
    public static ClientEvent LibraryRequest(ClientLibraryAddition value) => Create("libraryRequest.updated", value.Id.ToString("D"), value);
    // A song joined the wanted list or changed there (`wanted`), became playable or added (`resolved`), or left it (`removed`).
    public static ClientEvent Wanted(Guid id, string kind, string state) => Create("wanted.updated", id.ToString("D"), new { id, kind, state });
    internal static ClientEvent Create(string type, string key, object data) => new(type, key,
        JsonSerializer.Serialize(data, ClientApiContract.JsonOptions));
}

public sealed class ClientEventOptions
{
    public int Capacity { get; init; } = 64;
    public int ConnectionsPerUser { get; init; } = 8;
    public int MaximumConnections { get; init; } = 256;
    public int EventsPerSecond { get; init; } = 10;
    public TimeSpan CoalesceWindow { get; init; } = TimeSpan.FromMilliseconds(100);
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(25);
}
