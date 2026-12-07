using allstarr.Core.ClientApi;
using allstarr.Core.ClientApiV2;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers.ClientApiV2;

[Route("allstarr/v1/artists/{id}/follow/rule")]
[RequestSizeLimit(8192)]
public sealed class ArtistFollowRuleController(V2LibraryEndpoints library) : ClientApiV2ControllerBase
{
    [HttpGet]
    [EndpointName("getV2ArtistFollowRule")]
    [EndpointDescription("Reads what happens to a followed artist's new releases for this listener (session feature followRules). An artist the listener does not follow returns 404.")]
    [ProducesResponseType<V2ArtistFollowRule>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> Get(string id) => Respond(await library.FollowRuleAsync(Execution, id));

    [HttpPut]
    [EndpointName("setV2ArtistFollowRule")]
    [EndpointDescription("Sets the follow's own rule, or with rule null returns it to the household default. Adding starts from now: releases dated before adding was switched on are never added. An artist the listener does not follow returns 404.")]
    [ProducesResponseType<V2ArtistFollowRule>(200)]
    public async Task<IActionResult> Set(string id, [FromBody] V2SetFollowRule request) =>
        Respond(await library.SetFollowRuleAsync(Execution, id, request));

    [HttpPost("preview")]
    [EndpointName("previewV2ArtistFollowRule")]
    [EndpointDescription("Lists what a rule (the body's, else the follow's current one) would have added from the artist's releases of the last year, and what it would have skipped and why. Reads the artist's service live; nothing is saved or added.")]
    [ProducesResponseType<V2FollowRulePreview>(200)]
    public async Task<IActionResult> Preview(string id, [FromBody] V2SetFollowRule? request) =>
        Respond(await library.PreviewFollowRuleAsync(Execution, id, request));
}
