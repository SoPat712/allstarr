using allstarr.Core.ClientApiV2;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers.ClientApiV2;

[Route("allstarr/v1/me/wanted")]
public sealed class WantedController(V2WantedEndpoints wanted) : ClientApiV2ControllerBase
{
    [HttpGet]
    [EndpointName("getV2Wanted")]
    [EndpointDescription("Lists the songs Allstarr could not play or add for this listener, newest first: songs of synced playlists no service " +
        "can play now and library additions that stopped. Each says why and when it is tried again. A song leaves the list when it plays or is " +
        "added, announced by wanted.updated. Also available in batch.")]
    [ProducesResponseType<V2WantedList>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> List() => Respond(await wanted.ListAsync(Execution));

    [HttpPost("{id}/retry")]
    [EndpointName("retryV2Wanted")]
    [EndpointDescription("Tries one wanted song again now instead of at its next turn. Another listener's id returns 404.")]
    [ProducesResponseType<V2WantedSong>(200)]
    public async Task<IActionResult> Retry(string id) => Respond(await wanted.RetryAsync(Execution, id));
}
