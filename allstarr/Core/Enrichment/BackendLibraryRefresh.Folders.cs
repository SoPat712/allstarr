using System.Text.Json;

namespace allstarr.Core.Enrichment;

public sealed partial class JellyfinLibraryRefresher
{
    // A folder's new songs are listed within a second. Jellyfin passes over the folder of an artist whose songs are all
    // tagged with another artist's name, so a song that isn't there by now is looked for by scanning the library.
    private static readonly TimeSpan ShowsWithin = TimeSpan.FromSeconds(10);
    // Songs spread over more folders than this are found sooner by one scan of the library.
    private const int MaxFolders = 20;

    /// <summary>
    /// Has Jellyfin look only through the folders the new songs went into, and waits until it lists every song. False
    /// when it doesn't know a folder yet, turns the request down or doesn't list a song in time: the library is
    /// scanned then.
    /// </summary>
    private async Task<bool> RefreshFoldersAsync(string libraryId, IReadOnlyCollection<string> placed, CancellationToken cancellationToken)
    {
        // The media server may mount the music folder elsewhere, so paths are compared from the library's folder down.
        var songs = placed.Select(path => "/" + path.Replace('\\', '/').Trim('/')).Distinct(StringComparer.Ordinal).ToArray();
        try
        {
            var folders = await KnownFoldersAsync(libraryId, songs, cancellationToken);
            if (folders.Count == 0)
            {
                _logger?.LogInformation("Jellyfin scans the whole library for the new songs ({Songs}): it doesn't know the folder of each yet", songs.Length);
                return false;
            }
            foreach (var folder in folders)
            {
                using var message = Post(RefreshPath(folder));
                using var response = await _http.SendAsync(message, cancellationToken);
                response.EnsureSuccessStatusCode();
            }
            var asked = _time.GetTimestamp();
            for (var wait = TimeSpan.FromMilliseconds(250); ; wait = TimeSpan.FromSeconds(Math.Min(2, wait.TotalSeconds * 2)))
            {
                var listed = new List<Item>();
                foreach (var folder in folders)
                    listed.AddRange(await ItemsAsync(folder, "&Recursive=true&IncludeItemTypes=Audio", cancellationToken));
                var found = songs.Select(song => listed.Find(item => item.Path.EndsWith(song, StringComparison.Ordinal))).ToArray();
                var elapsed = _time.GetElapsedTime(asked);
                // Jellyfin lists a song before it has read the file; its title and artist are there once its length is.
                if (Array.TrueForAll(found, item => item is { Read: true }) || elapsed >= ShowsWithin)
                {
                    var missing = found.Count(item => item == null);
                    if (missing == 0) _logger?.LogInformation("Jellyfin listed the new songs ({Songs}) {Elapsed:0.0} seconds after it was sent to their folders", songs.Length, elapsed.TotalSeconds);
                    else _logger?.LogInformation("Jellyfin scans the whole library: it did not list all new songs in their folders ({Missing} of {Songs} missing)", missing, songs.Length);
                    return missing == 0;
                }
                await Task.Delay(wait, _time, cancellationToken);
            }
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
            error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            _logger?.LogInformation("Jellyfin scans the whole library: it did not refresh the new songs' folders ({ErrorType})", error.GetType().Name);
            return false;
        }
    }

    // For each song the album's folder, or the artist's when the album is new. None at all when the folder of any song
    // is new right under the library, since only a scan of the library finds that song.
    private async Task<HashSet<string>> KnownFoldersAsync(string libraryId, IEnumerable<string> songs, CancellationToken cancellationToken)
    {
        var listings = new Dictionary<string, List<Item>>(StringComparer.Ordinal);
        var all = new HashSet<string>(StringComparer.Ordinal);
        foreach (var directory in songs.Select(song => song[..song.LastIndexOf('/')]).Distinct(StringComparer.Ordinal))
        {
            var known = new HashSet<string>(StringComparer.Ordinal);
            // A library made of several folders can hold the same artist in more than one of them.
            List<string> level = [libraryId];
            var path = "";
            foreach (var name in directory.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                path += "/" + name;
                var next = new List<string>();
                foreach (var parent in level)
                {
                    if (!listings.TryGetValue(parent, out var children))
                        listings[parent] = children = await ItemsAsync(parent, "", cancellationToken);
                    var inside = children.Where(item => item.Path.EndsWith(path, StringComparison.Ordinal)).Select(item => item.Id).ToArray();
                    if (inside.Length > 0) next.AddRange(inside);
                    else known.Add(parent);
                }
                level = next;
                if (level.Count == 0) break;
            }
            known.UnionWith(level);
            known.Remove(libraryId);
            all.UnionWith(known);
            if (known.Count == 0 || all.Count > MaxFolders) return [];
        }
        return all;
    }

    private sealed record Item(string Id, string Path, bool Read);

    private async Task<List<Item>> ItemsAsync(string parentId, string filter, CancellationToken cancellationToken)
    {
        using var message = Request(HttpMethod.Get, $"Items?ParentId={Uri.EscapeDataString(parentId)}{filter}&Fields=Path&EnableImages=false&EnableUserData=false");
        using var response = await _http.SendAsync(message, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
        var items = new List<Item>();
        if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("Items", out var data) ||
            data.ValueKind != JsonValueKind.Array) return items;
        foreach (var item in data.EnumerateArray())
            if (item.TryGetProperty("Id", out var id) && id.ValueKind == JsonValueKind.String &&
                item.TryGetProperty("Path", out var path) && path.ValueKind == JsonValueKind.String)
                items.Add(new(id.GetString()!, path.GetString()!.Replace('\\', '/'),
                    item.TryGetProperty("RunTimeTicks", out var length) && length.ValueKind == JsonValueKind.Number));
        return items;
    }
}
