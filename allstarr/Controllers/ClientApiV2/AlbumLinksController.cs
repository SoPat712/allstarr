using allstarr.Core.ClientApiV2;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers.ClientApiV2;

[Route("allstarr/v1/albums/{libraryAlbumId}/links")]
public sealed class AlbumLinksController(V2AlbumLinkEndpoints links) : ClientApiV2ControllerBase
{
    private const string Ids = " Ids may be `alb_` album ids or the older media server and `ext-` album ids.";

    [HttpGet]
    [EndpointName("getAlbumLinks")]
    [EndpointDescription("The service albums shown as this library album, tied by their songs or by a person's answer, the ones someone said are another album, and the ones it could be." + Ids)]
    [ProducesResponseType<V2AlbumLinksResponse>(200)]
    public async Task<IActionResult> Get(string libraryAlbumId) =>
        Respond(await links.ReadAsync(HttpContext, Execution, libraryAlbumId));

    [HttpPut("{serviceAlbumId}")]
    [EndpointName("setAlbumLink")]
    [EndpointDescription("Says whether a service album is the same album as this library album. An administrator's answer covers the household; " +
        "a listener's covers only them and wins over the household's for them. Album pages follow at once." + Ids)]
    [ProducesResponseType<V2AlbumLinksResponse>(200)]
    public async Task<IActionResult> Put(string libraryAlbumId, string serviceAlbumId, [FromBody] V2AlbumLinkRequest request) =>
        Respond(await links.SetAsync(HttpContext, Execution, libraryAlbumId, serviceAlbumId, request.Same));

    [HttpDelete("{serviceAlbumId}")]
    [EndpointName("clearAlbumLink")]
    [EndpointDescription("Takes back this person's answer, so the songs decide again. An administrator can take back a household answer. A listener cannot take back the household's answer (403); " +
        "they can give their own answer for themselves instead." + Ids)]
    [ProducesResponseType<V2AlbumLinksResponse>(200)]
    public async Task<IActionResult> Delete(string libraryAlbumId, string serviceAlbumId) =>
        Respond(await links.SetAsync(HttpContext, Execution, libraryAlbumId, serviceAlbumId, null));
}
