using System.Text.Json;
using allstarr.Models.Settings;
using Microsoft.AspNetCore.Http;

namespace allstarr.Services.Common;

/// <summary>
/// Shared rules for building injected Spotify playlists from a linked Jellyfin playlist.
/// </summary>
public static class SpotifyPlaylistMergeHelper
{
    private const string SyntheticServerId = "allstarr";

    // Query-string tokens some clients send instead of an auth header.
    private static readonly string[] ClientTokenQueryKeys = ["api_key", "ApiKey"];

    /// <summary>
    /// Returns the playlist name from the injection settings, or null when the link has no name.
    /// The matcher keys its caches by this name, so it is preferred over Jellyfin's own title.
    /// </summary>
    public static string? GetConfiguredPlaylistName(SpotifyImportSettings settings, string jellyfinPlaylistId)
    {
        var name = settings.GetPlaylistByJellyfinId(jellyfinPlaylistId)?.Name;
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    /// <summary>
    /// Builds the query for looking a playlist up in Jellyfin: the user id (recent Jellyfin rejects
    /// the item route without one for non-user callers) plus any token the client sent in its query.
    /// </summary>
    public static Dictionary<string, string> BuildPlaylistLookupQuery(string? userId, IQueryCollection? clientQuery)
    {
        var query = new Dictionary<string, string>();

        if (!string.IsNullOrWhiteSpace(userId))
        {
            query["userId"] = userId;
        }

        if (clientQuery != null)
        {
            foreach (var key in ClientTokenQueryKeys)
            {
                var value = clientQuery[key].ToString();
                if (!string.IsNullOrEmpty(value))
                {
                    query[key] = value;
                }
            }
        }

        return query;
    }

    /// <summary>
    /// A cached playlist may be reused only when the current Jellyfin signature was read and matches.
    /// An unreadable signature (null or empty) never matches, so a stale list cannot be served forever.
    /// </summary>
    public static bool IsCachedSignatureCurrent(string? currentSignature, string? cachedSignature)
    {
        return !string.IsNullOrEmpty(currentSignature) &&
               string.Equals(currentSignature, cachedSignature, StringComparison.Ordinal);
    }

    /// <summary>
    /// Adds the songs of the Jellyfin playlist that the Spotify-order walk did not place, in their
    /// Jellyfin order and without duplicates, at the front or the back as the playlist is configured.
    /// Returns how many songs were added.
    /// </summary>
    public static int AddUnplacedLocalItems(
        List<Dictionary<string, object?>> finalItems,
        IEnumerable<JsonElement> jellyfinItems,
        LocalTracksPosition position,
        Func<JsonElement, Dictionary<string, object?>> toDictionary)
    {
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in finalItems)
        {
            var id = GetString(item, "Id");
            if (!string.IsNullOrEmpty(id))
            {
                seenIds.Add(id);
            }
        }

        var unplaced = new List<Dictionary<string, object?>>();
        foreach (var item in jellyfinItems)
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("Id", out var idEl) ||
                idEl.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var id = idEl.GetString();
            if (string.IsNullOrEmpty(id) || IsSyntheticItem(item) || !seenIds.Add(id))
            {
                continue;
            }

            unplaced.Add(toDictionary(item));
        }

        if (unplaced.Count == 0)
        {
            return 0;
        }

        if (position == LocalTracksPosition.Last)
        {
            finalItems.AddRange(unplaced);
        }
        else
        {
            finalItems.InsertRange(0, unplaced);
        }

        return unplaced.Count;
    }

    // Allstarr's own stubs can sit in a Jellyfin playlist; they are not local songs.
    private static bool IsSyntheticItem(JsonElement item)
    {
        return item.TryGetProperty("ServerId", out var serverIdEl) &&
               serverIdEl.ValueKind == JsonValueKind.String &&
               string.Equals(serverIdEl.GetString(), SyntheticServerId, StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetString(IReadOnlyDictionary<string, object?> item, string key)
    {
        if (!item.TryGetValue(key, out var value) || value == null)
        {
            return null;
        }

        return value switch
        {
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null
        };
    }
}
