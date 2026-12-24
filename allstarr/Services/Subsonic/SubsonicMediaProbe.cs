using System.Net.Http.Headers;
using System.Text.Json;
using allstarr.Core.Matching;
using allstarr.Core.Playlists.Targets;
using allstarr.Models.Settings;
using Microsoft.Extensions.Options;

namespace allstarr.Services.Subsonic;

public sealed record SubsonicMediaProbeResult(bool Success, string Code, string Message);

/// <summary>
/// Checks the saved Subsonic server for the setup guide: a song's details, its cover and the start of its audio, with
/// the sign-in the administrator let Allstarr keep. Nothing it does counts as a play.
/// </summary>
public sealed class SubsonicMediaProbe
{
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(15);
    private readonly HttpClient _http;
    private readonly SubsonicSettings _settings;
    private readonly IBackendPlaylistAuthenticationResolver _authentication;

    public SubsonicMediaProbe(IHttpClientFactory clients, IOptions<SubsonicSettings> settings, IBackendPlaylistAuthenticationResolver authentication)
        : this(clients.CreateClient(SubsonicLibraryCatalogScanner.HttpClientName), settings.Value, authentication) { }

    public SubsonicMediaProbe(HttpClient http, SubsonicSettings settings, IBackendPlaylistAuthenticationResolver authentication) =>
        (_http, _settings, _authentication) = (http, settings, authentication);

    public async Task<SubsonicMediaProbeResult> CheckAsync(string backendInstanceId, string principalId, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(_settings.Url)) return new(false, "server_not_set", "No media server is saved yet.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(AnswerLimit);
        try
        {
            BackendPlaylistAuthentication access;
            try { access = await _authentication.ResolveAsync(new(backendInstanceId, principalId), limit.Token); }
            catch (Exception error) when (error is UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException)
            {
                // Without a sign-in a Subsonic server still says who it is, though it refuses everything else.
                using var greeting = await AskAsync(BackendPlaylistAuthentication.None, "ping", [], limit.Token);
                return Envelope(await ReadAsync(greeting, limit.Token)) == null ? NoAnswer()
                    : new(false, "access_not_allowed", "Your media server answers. To check its songs too, choose Allow Subsonic access in Sources › Accounts.");
            }

            using var songs = await AskAsync(access, "getRandomSongs", [new("size", "25")], limit.Token);
            if (Envelope(await ReadAsync(songs, limit.Token)) is not { } answer) return NoAnswer();
            if (Text(answer, "status") != "ok")
                return new(false, "sign_in_refused", "Your media server refused the saved sign-in. Choose Allow Subsonic access again in Sources › Accounts.");
            var found = answer.TryGetProperty("randomSongs", out var list) && list.TryGetProperty("song", out var items) &&
                items.ValueKind == JsonValueKind.Array ? items.EnumerateArray().Where(item => Text(item, "id") != null).ToArray() : [];
            if (found.Length == 0)
                return new(false, "no_songs", "Your media server answers, but it lists no songs yet. Add some music and let it scan, then test again.");

            var song = found.FirstOrDefault(item => Text(item, "coverArt") != null);
            var covered = song.ValueKind == JsonValueKind.Object;
            if (!covered) song = found[0];
            if (covered && !await DeliversAsync(access, "getCoverArt", [new("id", Text(song, "coverArt")!), new("size", "300")], "image/", limit.Token))
                return new(false, "artwork_probe_failed", "Song details work, but Allstarr could not load a cover from your media server.");
            if (!await DeliversAsync(access, "stream", [new("id", Text(song, "id")!), new("format", "raw")], null, limit.Token))
                return new(false, "stream_probe_failed", "Song details work, but Allstarr could not play a song from your media server.");
            return new(true, "media_pipeline_healthy", covered
                ? "Song details, artwork and playback all work through Allstarr."
                : "Song details and playback work through Allstarr. None of the songs it looked at has a cover.");
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException ||
            error is OperationCanceledException && !token.IsCancellationRequested)
        {
            return NoAnswer();
        }
    }

    private static SubsonicMediaProbeResult NoAnswer() =>
        new(false, "server_unreachable", "Your media server didn't answer. Check that it is running and that its address is right.");

    // A refusal comes as a normal answer in JSON or XML, so the kind of answer says whether it is the picture or the song.
    private async Task<bool> DeliversAsync(BackendPlaylistAuthentication access, string endpoint, KeyValuePair<string, string>[] parameters,
        string? kind, CancellationToken token)
    {
        using var response = await AskAsync(access, endpoint, parameters, token, new RangeHeaderValue(0, 65535));
        var type = response.Content.Headers.ContentType?.MediaType ?? "";
        if (!response.IsSuccessStatusCode || type.EndsWith("json", StringComparison.OrdinalIgnoreCase) || type.EndsWith("xml", StringComparison.OrdinalIgnoreCase) ||
            kind != null && !type.StartsWith(kind, StringComparison.OrdinalIgnoreCase)) return false;
        await using var body = await response.Content.ReadAsStreamAsync(token);
        return await body.ReadAsync(new byte[1024], token) > 0;
    }

    private async Task<HttpResponseMessage> AskAsync(BackendPlaylistAuthentication access, string endpoint, KeyValuePair<string, string>[] parameters,
        CancellationToken token, RangeHeaderValue? range = null)
    {
        var form = access.FormParameters.Where(pair => !pair.Key.Equals("f", StringComparison.OrdinalIgnoreCase)).Append(new("f", "json")).Concat(parameters);
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(_settings.Url!.TrimEnd('/') + "/"), $"rest/{endpoint}.view"))
        { Content = new FormUrlEncodedContent(form) };
        message.Headers.Range = range;
        foreach (var header in access.Headers) message.Headers.TryAddWithoutValidation(header.Key, header.Value);
        return await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
    }

    private static async Task<JsonDocument?> ReadAsync(HttpResponseMessage response, CancellationToken token) =>
        response.IsSuccessStatusCode ? JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token)) : null;

    private static JsonElement? Envelope(JsonDocument? document)
    {
        using (document)
            return document?.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("subsonic-response", out var envelope)
                ? envelope.Clone() : null;
    }

    private static string? Text(JsonElement item, string name) => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;
}
