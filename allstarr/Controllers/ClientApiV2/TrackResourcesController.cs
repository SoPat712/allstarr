using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using allstarr.Providers.Contracts;
using allstarr.Core.ClientApi;
using allstarr.Core.ClientApiV2;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers.ClientApiV2;

[Route("allstarr/v1/tracks/{id}")]
public sealed class TrackResourcesController(V2TrackResources tracks, V2TrackShare share, V2TrackFeedbackEndpoints feedback) : ClientApiV2ControllerBase
{
    [HttpGet("lyrics")]
    [EndpointName("getTrackLyrics")]
    [EndpointDescription("Reads the track's lyrics alone, exactly as the lyrics view of a track read holds them, without reading the track (session feature trackLyrics). With sourceId, reads that version. Can also be read inside a batch.")]
    [ProducesResponseType<RichLyrics>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> Lyrics(string id,
        [FromQuery, Description("A version id from lyrics/sources; empty or absent reads the effective choice.")] string? sourceId = null) =>
        Respond(await tracks.LyricsAsync(HttpContext, Execution, id, sourceId ?? (Request.Query.ContainsKey("sourceId") ? "" : null)));

    [HttpGet("lyrics/sources")]
    [EndpointName("getTrackLyricsSources")]
    [EndpointDescription("Lists available lyrics versions, the effective choice and revision stamps. Can also be read inside a batch.")]
    [ProducesResponseType<ClientLyricsSources>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> LyricsSources(string id,
        [FromQuery, Description("Include each version's full rich lyrics.")] bool includeLyrics = false) =>
        Respond(await tracks.LyricsSourcesAsync(HttpContext, Execution, id, includeLyrics));

    [HttpPut("lyrics/source")]
    [EndpointName("chooseTrackLyricsSource")]
    [EndpointDescription("Chooses a lyrics version for this listener. Send the revision from the sources read; stale revisions return 409.")]
    [ProducesResponseType<ClientLyricsSelection>(200)]
    [ProducesResponseType(409)]
    public async Task<IActionResult> ChooseLyrics(string id, [FromBody] SetClientLyricsSourceRequest request) =>
        Respond(await tracks.ChooseLyricsAsync(HttpContext, Execution, id, request));

    [HttpDelete("lyrics/source")]
    [EndpointName("resetTrackLyricsSource")]
    [EndpointDescription("Clears this listener's lyrics choice, restoring the household choice or automatic selection. Send expectedRevision in the body; stale revisions return 409.")]
    [ProducesResponseType<ClientLyricsSelection>(200)]
    [ProducesResponseType(409)]
    public async Task<IActionResult> ResetLyrics(string id, [FromBody] ClearClientLyricsSourceRequest request) =>
        Respond(await tracks.ResetLyricsAsync(HttpContext, Execution, id, request));

    [HttpGet("match")]
    [EndpointName("getTrackMatch")]
    [EndpointDescription("Reads the effective match, the candidates to choose from and the revision. The candidates are the copies in the library and on the listener's own services, best first; a song that was only listed is looked up at its source first, so the first read can take a few seconds. Candidate ids are opaque choice handles. Inside a batch only what is already known is read.")]
    [ProducesResponseType<ClientItemMatch>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> Match(string id) => Respond(await tracks.MatchAsync(HttpContext, Execution, id));

    [HttpPut("match")]
    [EndpointName("chooseTrackMatch")]
    [EndpointDescription("Pins a match candidate for this listener. Send candidateId and expectedRevision from the match read; stale revisions return 409.")]
    [ProducesResponseType<ClientItemMatch>(200)]
    [ProducesResponseType(409)]
    public async Task<IActionResult> ChooseMatch(string id, [FromBody] SetClientMatchRequest request) =>
        Respond(await tracks.ChooseMatchAsync(HttpContext, Execution, id, request));

    [HttpDelete("match")]
    [EndpointName("resetTrackMatch")]
    [EndpointDescription("Clears this listener's match override, restoring the household or automatic match. Stale revisions return 409.")]
    [ProducesResponseType<ClientItemMatch>(200)]
    [ProducesResponseType(409)]
    public async Task<IActionResult> ResetMatch(string id,
        [FromQuery, Required, Description("Opaque revision from the match read.")] string expectedRevision) =>
        Respond(await tracks.ResetMatchAsync(HttpContext, Execution, id, expectedRevision));

    [HttpPost("match/reject")]
    [EndpointName("rejectTrackMatch")]
    [EndpointDescription("Rejects the effective match for this listener. Send expectedRevision from the match read; stale revisions return 409.")]
    [ProducesResponseType<ClientItemMatch>(200)]
    [ProducesResponseType(409)]
    public async Task<IActionResult> RejectMatch(string id, [FromBody] RejectClientMatchRequest request) =>
        Respond(await tracks.RejectMatchAsync(HttpContext, Execution, id, request));

    [HttpGet("appearances")]
    [EndpointName("getTrackAppearances")]
    [EndpointDescription("Lists this listener's mixes and synced playlists containing the track, with their resource ids. Can also be read inside a batch.")]
    [ProducesResponseType<V2TrackAppearances>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> Appearances(string id) => Respond(await tracks.AppearancesAsync(HttpContext, Execution, id));

    [HttpGet("share")]
    [EndpointName("getTrackShareLinks")]
    [EndpointDescription("Links to pass a song on, from the service copies Allstarr knows (session feature trackShare). A library song without one is looked up at the listener's first service, which can take a few seconds. Answers 404 with code no_link when no service with public links is known to have it. Can also be read inside a batch.")]
    [ProducesResponseType<V2TrackShareLinks>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> Share(string id) => Respond(await share.ReadAsync(HttpContext, Execution, id));

    [HttpGet("feedback")]
    [EndpointName("getTrackFeedback")]
    [EndpointDescription("What the listener said about this song: more like it, less of it, or nothing (session feature trackFeedback). Can also be read inside a batch.")]
    [ProducesResponseType<V2TrackFeedback>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> Feedback(string id) => Respond(await feedback.ReadAsync(HttpContext, Execution, id));

    [HttpPut("feedback")]
    [EndpointName("setTrackFeedback")]
    [EndpointDescription("Asks for more music like this song or less of it. Autoplay, mixes and the taste profile go by it at once, for this listener only. It is the same choice as in the dashboard, where it can be undone too.")]
    [ProducesResponseType<V2TrackFeedback>(200)]
    public async Task<IActionResult> SetFeedback(string id, [FromBody] V2SetTrackFeedback request) =>
        Respond(await feedback.SetAsync(HttpContext, Execution, id, request));

    [HttpDelete("feedback")]
    [EndpointName("clearTrackFeedback")]
    [EndpointDescription("Takes back what the read shows, and answers with what is left.")]
    [ProducesResponseType<V2TrackFeedback>(200)]
    public async Task<IActionResult> ClearFeedback(string id) => Respond(await feedback.ClearAsync(HttpContext, Execution, id));
}
