using System.Net;
using System.Text.Json;
using allstarr.Core.Identity;
using allstarr.Models.Settings;
using Microsoft.Extensions.Options;

namespace allstarr.Core.Enrichment;

/// <summary>A library song's places in one of the media server's playlists, counted from 0, and who can open that playlist.</summary>
public sealed record SongPlaylistPlaces(string PlaylistId, string[] UserIds, int[] Positions);

/// <summary>
/// The media server's own playlists a library song is in. Jellyfin drops the entries of an item whose file is gone, so a song
/// that becomes another item is put back in its places by whoever replaced the file.
/// </summary>
public interface ISongPlaylists
{
    /// <summary>Every listener's playlists with this item. Throws when the media server doesn't answer.</summary>
    Task<SongPlaylistPlaces[]> FindAsync(string itemId, CancellationToken cancellationToken);

    /// <summary>Puts the item in these places, except where it already stands. Throws when the media server doesn't answer.</summary>
    Task PutAsync(string itemId, IReadOnlyCollection<SongPlaylistPlaces> playlists, CancellationToken cancellationToken);
}

public sealed class JellyfinSongPlaylists(HttpClient http, JellyfinSettings settings, ILogger<JellyfinSongPlaylists>? logger = null) : ISongPlaylists
{
    private const string Plain = "&EnableImages=false&EnableUserData=false";

    public JellyfinSongPlaylists(IHttpClientFactory clients, IOptions<JellyfinSettings> settings, ILogger<JellyfinSongPlaylists>? logger = null)
        : this(clients.CreateClient(JellyfinLibraryRefresher.HttpClientName), settings.Value, logger) { }

    public async Task<SongPlaylistPlaces[]> FindAsync(string itemId, CancellationToken cancellationToken)
    {
        // A shared playlist shows for several people, and only some of them may change it.
        var readers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var user in Ids(await ReadAsync("Users", cancellationToken)))
            foreach (var playlist in Ids(Items(await ReadAsync($"Items?userId={Escape(user)}&IncludeItemTypes=Playlist&Recursive=true{Plain}", cancellationToken))))
                (readers.TryGetValue(playlist, out var known) ? known : readers[playlist] = []).Add(user);
        var found = new List<SongPlaylistPlaces>();
        foreach (var (playlist, users) in readers)
        {
            var places = (await SongsAsync(playlist, users[0], cancellationToken))?.Select((id, place) => (id, place))
                .Where(item => item.id == itemId).Select(item => item.place).ToArray() ?? [];
            if (places.Length > 0) found.Add(new(playlist, [.. users], places));
        }
        return [.. found];
    }

    public async Task PutAsync(string itemId, IReadOnlyCollection<SongPlaylistPlaces> playlists, CancellationToken cancellationToken)
    {
        foreach (var playlist in playlists)
        {
            // Null when the playlist was deleted in the meantime.
            if (playlist.UserIds is not [var reader, ..] || await SongsAsync(playlist.PlaylistId, reader, cancellationToken) is not { } songs) continue;
            foreach (var place in playlist.Positions.Order().Skip(songs.Count(id => id == itemId)))
                if (!await AddAsync(playlist, itemId, place, cancellationToken))
                {
                    logger?.LogWarning("A replaced song could not be put back in a playlist, because the media server lets nobody who sees it change it");
                    break;
                }
        }
    }

    private async Task<bool> AddAsync(SongPlaylistPlaces playlist, string itemId, int place, CancellationToken cancellationToken)
    {
        foreach (var user in playlist.UserIds)
        {
            using var answer = await SendAsync(HttpMethod.Post,
                $"Playlists/{Escape(playlist.PlaylistId)}/Items?ids={Escape(itemId)}&position={place}&userId={Escape(user)}", cancellationToken);
            if (answer.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound) continue;
            answer.EnsureSuccessStatusCode();
            return true;
        }
        return false;
    }

    private async Task<List<string>?> SongsAsync(string playlist, string user, CancellationToken cancellationToken) =>
        await ReadAsync($"Playlists/{Escape(playlist)}/Items?userId={Escape(user)}{Plain}", cancellationToken) is { } answer ? Ids(Items(answer)) : null;

    private async Task<JsonElement?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        using var answer = await SendAsync(HttpMethod.Get, path, cancellationToken);
        if (answer.StatusCode == HttpStatusCode.NotFound) return null;
        answer.EnsureSuccessStatusCode();
        try { return JsonSerializer.Deserialize<JsonElement>(await answer.Content.ReadAsByteArrayAsync(cancellationToken)); }
        catch (JsonException error) { throw new HttpRequestException("The media server's playlist answer could not be read.", error); }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.Url) || string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new HttpRequestException("Jellyfin is not configured.");
        using var request = new HttpRequestMessage(method, new Uri(new Uri(settings.Url.TrimEnd('/') + "/"), path));
        request.Headers.TryAddWithoutValidation("Authorization",
            AuthHeaderHelper.CreateAuthHeader(settings.ApiKey, "Allstarr", "Server", "allstarr-server", AppVersion.Version));
        try { return await http.SendAsync(request, cancellationToken); }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("The media server took too long to answer.", error);
        }
    }

    private static JsonElement? Items(JsonElement? answer) =>
        answer is { ValueKind: JsonValueKind.Object } page && page.TryGetProperty("Items", out var items) ? items : null;

    private static List<string> Ids(JsonElement? items) => items is { ValueKind: JsonValueKind.Array } list
        ? [.. list.EnumerateArray().Select(item => item.TryGetProperty("Id", out var id) ? id.GetString() : null).OfType<string>()] : [];

    private static string Escape(string value) => Uri.EscapeDataString(value);
}
