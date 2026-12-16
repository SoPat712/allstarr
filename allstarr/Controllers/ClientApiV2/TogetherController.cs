using allstarr.Core.ClientApiV2;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers.ClientApiV2;

[Route("allstarr/v1/me/preferences/together")]
public sealed class TogetherController(V2TogetherEndpoints together) : ClientApiV2ControllerBase
{
    [HttpGet]
    [EndpointName("getTogetherPreferencesV2")]
    [EndpointDescription("Lists the other listeners of the household and whether each of the two agreed to a shared mix (session feature togetherMixes). The mix, kind together-<listener id>, is made once both agreed. Can be batched.")]
    [ProducesResponseType<V2TogetherPreferences>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> Read() => Respond(await together.ReadAsync(Execution));

    [HttpPut("{listenerId}")]
    [EndpointName("setTogetherPreferenceV2")]
    [EndpointDescription("Agrees, or with enabled false stops agreeing, to a shared mix with another listener of the household. Stopping clears the mix for both. Changes only this listener's own agreement; a listener outside the household returns 404. Repeating the request has the same result.")]
    [ProducesResponseType<V2TogetherPreferences>(200)]
    [RequestSizeLimit(1024)]
    public async Task<IActionResult> Set(string listenerId, [FromBody] V2SetTogether request) =>
        Respond(await together.SetAsync(Execution, listenerId, request));
}
