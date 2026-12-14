using allstarr.Core.ClientApi;
using allstarr.Core.ClientApiV2;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers.ClientApiV2;

[Route("allstarr/v1/smart-playlists")]
[RequestSizeLimit(65536)]
public sealed class SmartPlaylistsController(V2SmartPlaylistEndpoints playlists) : ClientApiV2ControllerBase
{
    [HttpGet]
    [EndpointName("listV2SmartPlaylists")]
    [EndpointDescription("Lists this listener's smart playlists with their rules and song counts (session feature smartPlaylists). Also available in batch.")]
    [ProducesResponseType<V2SmartPlaylists>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> List() => Respond(await playlists.ListAsync(Execution));

    [HttpGet("fields")]
    [EndpointName("getV2SmartPlaylistFields")]
    [EndpointDescription("The fields, operators and sorts smart playlist rules may use, for building an editor. Also available in batch.")]
    [ProducesResponseType<V2SmartPlaylistFields>(200)]
    [ProducesResponseType(304)]
    public IActionResult Fields() => Respond(V2SmartPlaylistEndpoints.Fields());

    [HttpPost("preview")]
    [EndpointName("previewV2SmartPlaylist")]
    [EndpointDescription("Works out a definition without saving it: how many songs match now and the first 50 in playlist order.")]
    [ProducesResponseType<V2SmartPlaylistPreview>(200)]
    public async Task<IActionResult> Preview([FromBody] V2SmartPlaylistInput input) => Respond(await playlists.PreviewAsync(HttpContext, Execution, input));

    [HttpPost]
    [EndpointName("createV2SmartPlaylist")]
    [EndpointDescription("Saves a smart playlist and works out its songs. A listener keeps at most 50. Invalid rules return 400 with the reason.")]
    [ProducesResponseType<V2SmartPlaylist>(201)]
    public async Task<IActionResult> Create([FromBody] V2SmartPlaylistInput input) => Respond(await playlists.CreateAsync(Execution, input));

    [HttpGet("{id}")]
    [EndpointName("getV2SmartPlaylist")]
    [EndpointDescription("Reads one of this listener's smart playlists. Also available in batch.")]
    [ProducesResponseType<V2SmartPlaylist>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> Get(string id) => Respond(await playlists.GetAsync(Execution, id));

    [HttpPut("{id}")]
    [EndpointName("updateV2SmartPlaylist")]
    [EndpointDescription("Replaces a smart playlist's definition and works out its songs again. With expectedRevision, a change saved elsewhere returns 409.")]
    [ProducesResponseType<V2SmartPlaylist>(200)]
    [ProducesResponseType<ClientApiError>(409)]
    public async Task<IActionResult> Update(string id, [FromBody] V2SmartPlaylistInput input) => Respond(await playlists.UpdateAsync(Execution, id, input));

    [HttpDelete("{id}")]
    [EndpointName("deleteV2SmartPlaylist")]
    [EndpointDescription("Deletes a smart playlist; it leaves the listener's apps.")]
    [ProducesResponseType(204)]
    public async Task<IActionResult> Delete(string id) => Respond(await playlists.DeleteAsync(Execution, id));

    [HttpGet("{id}/tracks")]
    [EndpointName("listV2SmartPlaylistTracks")]
    [EndpointDescription("Reads a smart playlist's songs from its last refresh, in order. Also available in batch.")]
    [ProducesResponseType<V2SmartPlaylistTracks>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> Tracks(string id) => Respond(await playlists.TracksAsync(HttpContext, Execution, id));

    [HttpPost("{id}/refresh")]
    [EndpointName("refreshV2SmartPlaylist")]
    [EndpointDescription("Queues working out a smart playlist's songs again; smartPlaylist.updated follows when they change. Within 5 minutes of the last refresh returns 409.")]
    [ProducesResponseType<V2SmartPlaylistRefresh>(202)]
    [ProducesResponseType<ClientApiError>(409)]
    public async Task<IActionResult> Refresh(string id) => Respond(await playlists.RefreshAsync(Execution, id));
}
