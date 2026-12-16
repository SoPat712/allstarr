using System.ComponentModel;
using allstarr.Core.ClientApiV2;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers.ClientApiV2;

[Route("allstarr/v1")]
[RequestSizeLimit(8192)]
public sealed class ConcertsController(V2ConcertEndpoints concerts) : ClientApiV2ControllerBase
{
    [HttpGet("concerts")]
    [EndpointName("listV2Concerts")]
    [EndpointDescription("Lists upcoming concerts of the artists this listener follows, from Ticketmaster (session feature concerts). Artists looked up in the last hours are answered from memory; a few of the others are looked up now and pending counts the rest, so ask again while pending is above zero. Call it when a person opens a page that shows concerts, never on a timer.")]
    [ProducesResponseType<V2FollowedConcerts>(200)]
    public async Task<IActionResult> List(
        [FromQuery, Description("How many artists that are not in memory may be looked up now, 0 to 10 (default 10). 0 answers at once with what is known.")] int? lookups) =>
        Respond(await concerts.FollowedAsync(Execution, lookups));

    [HttpGet("artists/{id}/concerts")]
    [EndpointName("getV2ArtistConcerts")]
    [EndpointDescription("Lists one artist's upcoming concerts from Ticketmaster: those near the listener's place, and the artist's other dates. The artist is matched by exact name; an artist Ticketmaster does not list under that name has state notFound. Accepts native or older artist ids.")]
    [ProducesResponseType<V2ArtistConcerts>(200)]
    public async Task<IActionResult> Artist(string id) => Respond(await concerts.ArtistAsync(HttpContext, Execution, id));

    [HttpGet("concerts/place")]
    [EndpointName("getV2ConcertPlace")]
    [EndpointDescription("Reads where near is for this listener's concerts: the household's place and the listener's own, when they set one.")]
    [ProducesResponseType<V2ConcertPlaces>(200)]
    public async Task<IActionResult> Place() => Respond(await concerts.PlaceAsync(Execution));

    [HttpPut("concerts/place")]
    [EndpointName("setV2ConcertPlace")]
    [EndpointDescription("Saves this listener's own place for concerts, used instead of the household's. Other listeners are unchanged.")]
    [ProducesResponseType<V2ConcertPlaces>(200)]
    public async Task<IActionResult> SetPlace([FromBody] V2SetConcertPlace request) => Respond(await concerts.SetPlaceAsync(Execution, request));

    [HttpDelete("concerts/place")]
    [EndpointName("clearV2ConcertPlace")]
    [EndpointDescription("Removes this listener's own place, so the household's is used again. Repeating the request is safe.")]
    [ProducesResponseType<V2ConcertPlaces>(200)]
    public async Task<IActionResult> ClearPlace() => Respond(await concerts.SetPlaceAsync(Execution, null));
}
