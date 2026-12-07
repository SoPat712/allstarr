using System.Globalization;
using System.Text.Json;
using allstarr.Core.Matching;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Settings;
using Microsoft.Extensions.Options;

namespace allstarr.Services.Subsonic;

/// <summary>
/// A listener's stars on a Subsonic server, read and set with the credential they saved in Allstarr. The protocol has
/// no way to set a play count, so only stars follow a song to a new id; a listener without a saved credential is left
/// alone.
/// </summary>
public sealed class SubsonicListenerMarks : ILibraryListenerMarksBackend
{
    private readonly HttpClient _http;
    private readonly SubsonicSettings _settings;
    private readonly IBackendPlaylistAuthenticationResolver _authentication;

    public SubsonicListenerMarks(IHttpClientFactory clients, IOptions<SubsonicSettings> settings, IBackendPlaylistAuthenticationResolver authentication)
        : this(clients.CreateClient(SubsonicLibraryCatalogScanner.HttpClientName), settings.Value, authentication) { }

    public SubsonicListenerMarks(HttpClient http, SubsonicSettings settings, IBackendPlaylistAuthenticationResolver authentication) =>
        (_http, _settings, _authentication) = (http, settings, authentication);

    public ProtocolKind Protocol => ProtocolKind.Subsonic;
    public bool CarriesPlays => false;

    public async Task<IReadOnlyList<ListenerMark>?> ReadAsync(UserRecord listener, CancellationToken token)
    {
        var answer = await CallAsync(listener, "getStarred2", [], token);
        if (answer is not { } root) return null;
        var songs = root.TryGetProperty("starred2", out var starred) && starred.TryGetProperty("song", out var list) &&
            list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToArray() : [];
        return songs.Select(Read).OfType<ListenerMark>().ToArray();
    }

    public async Task<ListenerMark?> ReadItemAsync(UserRecord listener, string backendItemId, CancellationToken token)
    {
        var answer = await CallAsync(listener, "getSong", [new("id", backendItemId)], token);
        return answer is { } root && root.TryGetProperty("song", out var song) ? Read(song) : null;
    }

    public async Task<bool> WriteAsync(UserRecord listener, string backendItemId, ListenerMarkChange change, CancellationToken token) =>
        !change.Favorite || await CallAsync(listener, "star", [new("id", backendItemId)], token) != null;

    private static ListenerMark? Read(JsonElement song)
    {
        var id = song.TryGetProperty("id", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (string.IsNullOrWhiteSpace(id)) return null;
        var count = song.TryGetProperty("playCount", out var plays) && plays.TryGetInt32(out var number) ? Math.Max(0, number) : 0;
        DateTimeOffset? last = song.TryGetProperty("played", out var played) && played.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(played.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;
        return new(id, song.TryGetProperty("starred", out _), count, last);
    }

    // The answer's envelope when the server says "ok"; null when it refuses, fails or the listener has no credential.
    private async Task<JsonElement?> CallAsync(UserRecord listener, string endpoint, KeyValuePair<string, string>[] parameters,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(_settings.Url)) return null;
        BackendPlaylistAuthentication authentication;
        try { authentication = await _authentication.ResolveAsync(new(listener.BackendInstanceId, listener.BackendPrincipalId), token); }
        catch (Exception error) when (error is UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException) { return null; }
        var form = authentication.FormParameters.Where(pair => !pair.Key.Equals("f", StringComparison.OrdinalIgnoreCase))
            .Append(new("f", "json")).Concat(parameters).ToArray();
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(_settings.Url.TrimEnd('/') + "/"), $"rest/{endpoint}.view"))
        { Content = new FormUrlEncodedContent(form) };
        foreach (var header in authentication.Headers) message.Headers.TryAddWithoutValidation(header.Key, header.Value);
        using var response = await _http.SendAsync(message, token);
        if (!response.IsSuccessStatusCode) return null;
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        var envelope = document.RootElement.TryGetProperty("subsonic-response", out var inner) ? inner : document.RootElement;
        return envelope.TryGetProperty("status", out var status) && status.GetString() == "ok" ? envelope.Clone() : null;
    }
}
