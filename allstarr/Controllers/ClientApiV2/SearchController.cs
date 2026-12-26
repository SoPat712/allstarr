using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using allstarr.Core.Artwork;
using allstarr.Core.ClientApiV2;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers.ClientApiV2;

[Route("allstarr/v1/search")]
public sealed class SearchController(V2SearchEndpoints search) : ClientApiV2ControllerBase
{
    [HttpGet]
    [EndpointName("search")]
    [EndpointDescription("Streams complete ranked snapshots as newline-delimited JSON. Each revision replaces the previous snapshot. " +
        "Songs use the native track shape; albums, artists and playlists are typed resources. Top also appears in its section. " +
        "The first snapshot waits for the preferred provider and another answer, or 400 ms; later snapshots are at least 250 ms apart. " +
        "The final snapshot has done=true and late provider ids. Provider work has a 2.75 second budget and final publishing a 3 second budget. " +
        "Streaming search is excluded from batch.")]
    [ProducesResponseType<V2SearchSnapshot>(200, "application/x-ndjson")]
    public Task<IActionResult> Get(
        [FromQuery, Description("Search text, from 1 to 200 characters after trimming.")] string? q,
        [FromQuery, Range(1, 200), Description("Maximum mixed results and results per section; defaults to 40.")] int limit = 40,
        [FromQuery, Description("Comma-separated songs, albums, artists and playlists; defaults to all four.")] string? types = null,
        [FromQuery, Description("Comma-separated service ids to ask, at most 20, as in providers and source; the library has its own id. Nothing else is searched. An id that is unknown or off adds nothing. Defaults to every service and the library.")] string? sources = null) =>
        search.StreamAsync(HttpContext, Execution, q, limit, types, sources);

    [HttpGet("lyrics")]
    [EndpointName("searchLyricsV2")]
    [EndpointDescription("Searches stored lyrics visible to this listener, with matching lines and highlight offsets. Every result includes a native track. Supports conditional reads and batch.")]
    [ProducesResponseType<V2LyricsSearchResponse>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> Lyrics(
        [FromQuery, Description("Lyrics text, from 2 to 200 characters after trimming.")] string? q,
        [FromQuery, Range(1, 50), Description("Maximum results, from 1 to 50; defaults to 20.")] int limit = 20) =>
        Respond(await search.LyricsAsync(HttpContext, Execution, q, limit));

    [HttpGet("lyrics/services")]
    [EndpointName("searchLyricsServicesV2")]
    [EndpointDescription("Asks lyrics services (NetEase, QQ Music) for songs with this lyric line and matches each to a playable song, preferring the library copy. Slower than /search/lyrics, so call both together. Supports conditional reads and batch.")]
    [ProducesResponseType<V2ServiceLyricsSearchResponse>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> LyricsServices(
        [FromServices] V2ServiceLyricsSearch services,
        [FromQuery, Description("Lyrics text, from 2 to 200 characters after trimming.")] string? q,
        [FromQuery, Range(1, 20), Description("Maximum results, from 1 to 20; defaults to 10.")] int limit = 10,
        [FromQuery, Description("False returns the services' hits at once without tracks; defaults to true.")] bool resolve = true) =>
        Respond(await services.SearchAsync(HttpContext, Execution, q, limit, resolve));

    [HttpGet("lyrics/services/art/{key}")]
    [EndpointName("getLyricsServiceArtworkV2")]
    [EndpointDescription("Serves a lyrics service's cover named by a result's artwork url, resized to w. 404 when the service has no such picture; 503 with Retry-After when it failed or was too slow. Cannot be batched.")]
    [ProducesResponseType(typeof(byte[]), 200, "image/jpeg", "image/png", "image/webp")]
    [ProducesResponseType(304)]
    public async Task<IActionResult> LyricsServiceArt(
        [FromServices] V2ServiceLyricsArtwork artwork,
        string key,
        [FromQuery, Description("Width in pixels, clamped to 32–2,048; defaults to 600.")] string? w = null)
    {
        var read = await artwork.ReadAsync(key, w, Execution.CancellationToken);
        if (read.State == V2ServiceLyricsArtwork.State.Unavailable)
        {
            Response.Headers.RetryAfter = "5";
            return Respond(new(503, null));
        }
        if (read.Asset is not { } asset) return Respond(new(404, null));
        var etag = ImageConditionalRequestHelper.ComputeStrongETag(asset.Bytes);
        Response.Headers.ETag = etag;
        // The url names one picture, so it never shows another.
        Response.Headers.CacheControl = "private, max-age=604800";
        return ImageConditionalRequestHelper.MatchesIfNoneMatch(Request.Headers, etag) ? StatusCode(304) : File(asset.Bytes, asset.ContentType);
    }
}
