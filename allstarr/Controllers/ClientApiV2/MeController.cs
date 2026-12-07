using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Intelligence;
using allstarr.Core.Music;
using allstarr.Core.Playback;
using allstarr.Services.Jellyfin;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers.ClientApiV2;

[Route("allstarr/v1/me")]
public sealed class MeController(V2MeEndpoints me, RecapArtworkReader artwork, JellyfinProxyService jellyfin, V2DatedPlays datedPlays) : ClientApiV2ControllerBase
{
    [HttpPost("plays")]
    [EndpointName("recordMyDatedPlaysV2")]
    [EndpointDescription("Records 1 to 50 plays the app heard while it could not report them, each dated when it was heard (session feature datedPlays). A play counts as a live one would and never changes what is playing now. Results follow the request order and are final: counted, tooShort (under 30 seconds, not kept), duplicate (this listener already sent or reported this playSessionId) or unknownTrack. Cannot be batched.")]
    [ProducesResponseType<V2DatedPlaysResponse>(200)]
    [RequestSizeLimit(65536)]
    public async Task<IActionResult> Plays([FromBody] V2DatedPlaysRequest request) =>
        Respond(await datedPlays.RecordAsync(HttpContext, Execution, request));

    [HttpPatch("plays/{playId}")]
    [EndpointName("editMyPlayV2")]
    [EndpointDescription("Corrects one play from this listener's history: the song it was (title, artist, album) or when it happened (session feature playEdits). Fields left out stay as recorded. A corrected song is matched again; stats and mixes follow. Cannot be batched.")]
    [ProducesResponseType<V2EditedPlay>(200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(404)]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> EditPlay(string playId, [FromBody] V2PlayEdit request, [FromServices] ListeningHistoryEdits plays)
    {
        if (!Guid.TryParseExact(playId, "N", out var id)) return Respond(new(404, null));
        try
        {
            var edited = await plays.EditAsync(Scope, id, new(request.Title, request.Artist, request.Album, request.PlayedAt),
                Execution.CancellationToken);
            return edited == null ? Respond(new(404, null)) : Respond(new(200, new V2EditedPlay(edited.Id.ToString("N"),
                edited.Title, edited.Artist, edited.Album, edited.PlayedAt, edited.Matched)));
        }
        catch (ArgumentException) { return Respond(new(400, null)); }
    }

    [HttpDelete("plays/{playId}")]
    [EndpointName("removeMyPlayV2")]
    [EndpointDescription("Removes one play from this listener's history (session feature playEdits); stats and mixes follow. Cannot be batched.")]
    [ProducesResponseType(204)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> RemovePlay(string playId, [FromServices] ListeningHistoryEdits plays) =>
        Respond(new(Guid.TryParseExact(playId, "N", out var id) && await plays.RemoveAsync(Scope, id, Execution.CancellationToken) ? 204 : 404, null));

    [HttpGet("listening-apps")]
    [EndpointName("getMyListeningAppsV2")]
    [EndpointDescription("Lists this listener's personal tokens for other players and scrobblers, which send plays to the ListenBrainz-compatible address /allstarr/listenbrainz (session feature listeningApps). Tokens are never shown again. Cannot be batched.")]
    [ProducesResponseType<V2ListeningApps>(200)]
    public async Task<IActionResult> ListeningApps([FromServices] ListeningIntakeTokenService tokens) =>
        Respond(new(200, new V2ListeningApps((await tokens.ListAsync(Scope, Execution.CancellationToken))
            .Select(app => new V2ListeningApp(app.Id.ToString("N"), app.RelayExternally, app.CreatedAt)).ToArray())));

    [HttpPost("listening-apps")]
    [EndpointName("createMyListeningAppV2")]
    [EndpointDescription("Makes a personal token another player or scrobbler sends plays with, as a ListenBrainz token, to /allstarr/listenbrainz. The token is in this answer only. A play Allstarr already heard within ten minutes is not counted twice. Cannot be batched.")]
    [ProducesResponseType<V2ListeningApp>(200)]
    [RequestSizeLimit(1024)]
    public async Task<IActionResult> CreateListeningApp([FromBody] V2ListeningAppRequest request, [FromServices] ListeningIntakeTokenService tokens)
    {
        var created = await tokens.CreateAsync(Scope, request.SendToConnectedServices, Execution.CancellationToken);
        return Respond(new(200, new V2ListeningApp(created.Id.ToString("N"), created.RelayExternally, created.CreatedAt) { Token = created.Token }));
    }

    [HttpDelete("listening-apps/{id}")]
    [EndpointName("revokeMyListeningAppV2")]
    [EndpointDescription("Revokes a personal token; the player using it can no longer send plays. Cannot be batched.")]
    [ProducesResponseType(204)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> RevokeListeningApp(string id, [FromServices] ListeningIntakeTokenService tokens) =>
        Respond(new(Guid.TryParseExact(id, "N", out var app) && await tokens.RevokeAsync(Scope, app, Execution.CancellationToken) ? 204 : 404, null));

    private IntelligenceScope Scope => new(Execution.RequireActor().EffectiveUserId!.Value,
        Execution.Protocol.ToString().ToLowerInvariant(), Execution.BackendInstanceId);

    [HttpGet("history")]
    [EndpointName("getMyHistoryV2")]
    [EndpointDescription("Reads this listener's qualified plays, newest first. Current songs use V2Track; unavailable songs retain their recorded facts with a null track. Can be batched.")]
    [ProducesResponseType<V2HistoryPage>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> History(
        [FromQuery, Range(1, 200), Description("Plays per page, from 1 to 200; defaults to 50.")] int limit = 50,
        [FromQuery, Description("Opaque next cursor from the previous page.")] string? before = null) =>
        Respond(await me.ReadAsync(HttpContext, Execution, "history"));

    [HttpGet("history/rows")]
    [EndpointName("getMyHistoryRowsV2")]
    [EndpointDescription("Reads this listener's qualified plays as light rows, newest first: each play's recorded facts with the track id, aliases and library item a track read gives the song, for apps that read listener facts through /tracks/facts (session feature historyRows). Unavailable songs have a null trackId. Uses the same cursor as /history. Can be batched.")]
    [ProducesResponseType<V2HistoryRows>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> HistoryRows(
        [FromQuery, Range(1, 200), Description("Plays per page, from 1 to 200; defaults to 50.")] int limit = 50,
        [FromQuery, Description("Opaque next cursor from the previous page.")] string? before = null) =>
        Respond(await me.ReadAsync(HttpContext, Execution, "history/rows"));

    [HttpGet("history/imports")]
    [EndpointName("getMyHistoryImportsV2")]
    [EndpointDescription("Reads this listener's latest 50 import previews, counts and job status without changing them. Can be batched.")]
    [ProducesResponseType<IReadOnlyList<ListeningHistoryImportPreviewResult>>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> Imports() => Respond(await me.ReadAsync(HttpContext, Execution, "history/imports"));

    [HttpGet("history/imports/recheck")]
    [EndpointName("getMyHistoryRecheckV2")]
    [EndpointDescription("Checks this listener's imported matches with the current matcher, without changing them. Examples include matched V2Track values when available. Can be batched.")]
    [ProducesResponseType<V2HistoryRecheck>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> Recheck(
        [FromQuery, Description("`false` returns the counts with an empty examples list, for apps that show only the counts.")] bool examples = true) =>
        Respond(await me.ReadAsync(HttpContext, Execution, "history/imports/recheck"));

    [HttpGet("stats")]
    [EndpointName("getMyStatsV2")]
    [EndpointDescription("Reads this listener's listening counts, timeline and ranked songs, artists and albums with artwork URLs. Can be batched.")]
    [ProducesResponseType<V2ListeningStats>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> Stats(
        [FromQuery, Description("7d, 30d (default), year or all. Cannot be combined with year.")] string? period = null,
        [FromQuery, Range(1, 9998), Description("A calendar year instead of period.")] int? year = null,
        [FromQuery, Description("Time zone for calendar boundaries, such as America/New_York.")] string? timeZoneId = null) =>
        Respond(await me.ReadAsync(HttpContext, Execution, "stats"));

    [HttpGet("sound")]
    [EndpointName("getMySoundV2")]
    [EndpointDescription("Reads this listener's sound traits from stored analysis. Returns 404 until enough songs have been analyzed. Can be batched.")]
    [ProducesResponseType<SoundProfile>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> Sound() => Respond(await me.ReadAsync(HttpContext, Execution, "sound"));

    [HttpGet("taste")]
    [EndpointName("getMyTasteV2")]
    [EndpointDescription("Reads this listener's recent and usual tastes, nudges, paused state and imported-history preference. Can be batched.")]
    [ProducesResponseType<V2TasteProfile>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> Taste() => Respond(await me.ReadAsync(HttpContext, Execution, "taste"));

    [HttpGet("preferences")]
    [EndpointName("getPreferencesV2")]
    [EndpointDescription("Reads this listener's heart button action, which defaults to keep, the music libraries their songs are picked from, and the artists they picked to start their mixes. Can be batched.")]
    [ProducesResponseType<V2Preferences>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> Preferences() => Respond(await me.ReadAsync(HttpContext, Execution, "preferences"));

    [HttpPatch("preferences")]
    [EndpointName("updatePreferencesV2")]
    [EndpointDescription("Changes this listener's heart button action (heart, keep or addToLibrary), their chosen music libraries, their starting artists (up to 10 names, session feature startingArtists), or several; fields left out stay as they are.")]
    [ProducesResponseType<V2Preferences>(200)]
    [ProducesResponseType(409)]
    [ProducesResponseType(503)]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> UpdatePreferences([FromBody] V2Preferences request) =>
        Respond(await me.UpdatePreferencesAsync(Execution, request));

    [HttpGet("stats/art")]
    [EndpointName("getMyStatsArtworkV2")]
    [EndpointDescription("Serves the artwork URL embedded in listening stats and history using the listener's sources. Cannot be batched.")]
    [ProducesResponseType(typeof(byte[]), 200, "image/png", "image/jpeg", "image/webp", "image/gif", "image/avif")]
    [ProducesResponseType(204)]
    public async Task<IActionResult> Art(
        [FromQuery, Required, StringLength(500), Description("Artist name from the listening entry.")] string artist,
        [FromQuery, StringLength(500), Description("Song title for song artwork.")] string? title = null,
        [FromQuery, StringLength(500), Description("Album title for album artwork.")] string? album = null,
        [FromQuery, Description("Library artist ID for artist artwork, copied from the response URL.")] string? libraryArtistId = null)
    {
        string? source = null;
        if (libraryArtistId != null)
        {
            if (!V2Ids.TryDecode(libraryArtistId, V2IdKind.Artist, out var decoded) || decoded.Source!.StartsWith("ext-", StringComparison.Ordinal))
                return Respond(new(400, null));
            source = decoded.Source;
            var (document, status) = await jellyfin.GetJsonAsync($"Users/{Uri.EscapeDataString(Execution.VerifiedBackendPrincipalId)}/Items/{Uri.EscapeDataString(source!)}",
                new(), Request.Headers, Execution.CancellationToken);
            using var visible = document;
            if (status is 400 or 401 or 403 or 404) return Respond(new(404, null));
            if (status != 200) return Respond(new(503, null));
            if (document == null || !document.RootElement.TryGetProperty("Type", out var type) || type.GetString() != "MusicArtist") return Respond(new(404, null));
        }
        try
        {
            var asset = await artwork.ReadAsync(Execution, artist, title, album, Execution.CancellationToken, source);
            Response.Headers.CacheControl = asset == null ? "private, max-age=3600" : "private, max-age=604800";
            return asset == null ? NoContent() : File(asset.Bytes, asset.ContentType);
        }
        catch (ArgumentException) { return Respond(new(400, null)); }
        catch (UnauthorizedAccessException) { return Respond(new(404, null)); }
    }
}
