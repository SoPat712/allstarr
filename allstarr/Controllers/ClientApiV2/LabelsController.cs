using System.ComponentModel;
using allstarr.Core.ClientApiV2;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers.ClientApiV2;

[Route("allstarr/v1/labels")]
public sealed class LabelsController(V2LabelEndpoints labels) : ClientApiV2ControllerBase
{
    [HttpGet]
    [EndpointName("searchV2Labels")]
    [EndpointDescription("Searches MusicBrainz for record labels to follow (session feature labelFollows), saying which ones this listener follows. 503 when MusicBrainz does not answer. Cannot be batched.")]
    [ProducesResponseType<V2LabelSearch>(200)]
    public async Task<IActionResult> Search([FromQuery, Description("The label name to look for, up to 200 characters.")] string? query = null) =>
        Respond(await labels.SearchAsync(Execution, query));

    [HttpGet("followed")]
    [EndpointName("listV2FollowedLabels")]
    [EndpointDescription("Lists the record labels this listener follows for new releases (session feature labelFollows). Their releases arrive in /releases like a followed artist's. Can be batched.")]
    [ProducesResponseType<V2FollowedLabels>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> Followed() => Respond(await labels.FollowedAsync(Execution));

    [HttpPut("{id}/follow")]
    [EndpointName("followV2Label")]
    [EndpointDescription("Follows a record label by its MusicBrainz label id for this listener, with the name a label search returned. Repeating the request has the same result. A malformed id or a missing name returns 400.")]
    [ProducesResponseType<V2LabelFollow>(200)]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Follow(string id, [FromBody] V2FollowLabel request) => Respond(await labels.FollowAsync(Execution, id, request));

    [HttpDelete("{id}/follow")]
    [EndpointName("unfollowV2Label")]
    [EndpointDescription("Unfollows a record label for this listener; its releases leave the release inbox. Other listeners' follows are unchanged. Repeating the request has the same result.")]
    [ProducesResponseType<V2LabelFollow>(200)]
    public async Task<IActionResult> Unfollow(string id) => Respond(await labels.UnfollowAsync(Execution, id));
}
