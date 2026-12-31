using System.IO.Compression;
using System.Text.Json;
using allstarr.Core.Caching;

namespace allstarr.Core.Protocols.Jellyfin;

/// <summary>
/// What is known about a playlist's songs between visits. A long playlist is too big for one cache entry, and an entry per
/// song would push out everything else, so its songs share a few compressed ones.
/// </summary>
internal sealed class PlaylistSongStore<T>(IApplicationCache? cache, string scope) where T : class
{
    private const int Pieces = 16;
    private static readonly TimeSpan KeptFor = TimeSpan.FromDays(30);

    public async Task<Dictionary<string, T>> LoadAsync(IEnumerable<string> ids)
    {
        var known = new Dictionary<string, T>(StringComparer.Ordinal);
        if (cache?.IsEnabled != true) return known;
        foreach (var piece in ids.GroupBy(PieceOf))
        {
            var kept = await ReadAsync(piece.Key);
            foreach (var id in piece)
                if (kept.TryGetValue(id, out var song)) known[id] = song;
        }
        return known;
    }

    /// <summary>Adds what was found. Songs that aren't among the playlist's members any more are dropped.</summary>
    public async Task SaveAsync(IEnumerable<KeyValuePair<string, T>> found, IReadOnlySet<string> members)
    {
        if (cache?.IsEnabled != true) return;
        foreach (var piece in found.GroupBy(song => PieceOf(song.Key)))
        {
            // Read again: another page of the same playlist may have been saved meanwhile.
            var kept = (await ReadAsync(piece.Key)).Where(song => members.Contains(song.Key)).ToDictionary(StringComparer.Ordinal);
            foreach (var (id, song) in piece) kept[id] = song;
            await cache.SetPackedAsync(Key(piece.Key), kept, KeptFor);
        }
    }

    private async Task<Dictionary<string, T>> ReadAsync(int piece) =>
        await cache!.GetPackedAsync<Dictionary<string, T>>(Key(piece)) ?? new(StringComparer.Ordinal);

    // A string's own hash code is another one after every restart, and these entries outlive one.
    private static int PieceOf(string id) => (int)(id.Aggregate(0u, (hash, character) => hash * 31 + character) % Pieces);

    private string Key(int piece) => $"protocol:metadata:v2:playlist-songs:{scope}:{piece}";
}

/// <summary>Cache entries that are mostly repeated property names: compressed, a long playlist fits in one.</summary>
internal static class PackedCacheEntries
{
    public static async Task<T?> GetPackedAsync<T>(this IApplicationCache cache, string key) where T : class
    {
        if (await cache.GetStringAsync(key) is not { } packed) return null;
        try
        {
            using var unpacked = new GZipStream(new MemoryStream(Convert.FromBase64String(packed)), CompressionMode.Decompress);
            return JsonSerializer.Deserialize<T>(unpacked);
        }
        catch (Exception error) when (error is FormatException or InvalidDataException or JsonException) { return null; }
    }

    public static Task<bool> SetPackedAsync<T>(this IApplicationCache cache, string key, T value, TimeSpan expiry) where T : class
    {
        using var packed = new MemoryStream();
        using (var packing = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true)) JsonSerializer.Serialize(packing, value);
        return cache.SetStringAsync(key, Convert.ToBase64String(packed.GetBuffer(), 0, (int)packed.Length), expiry);
    }
}
