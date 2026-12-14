using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

[ApiController]
[Route("api/admin/stats/art")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed class RecapArtworkController(AdminProtocolExecutionContextFactory contexts, RecapArtworkReader artwork) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] string? artist, [FromQuery] string? title = null, [FromQuery] string? album = null, CancellationToken token = default, [FromQuery] string? libraryArtistId = null)
    {
        if (HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] is not AdminAuthSession session) return Unauthorized();
        if (string.IsNullOrWhiteSpace(artist) || artist.Length > 500 || title?.Length > 500 || album?.Length > 500) return BadRequest();
        var protocol = await contexts.CreateAsync(session, HttpContext.TraceIdentifier, token);
        if (libraryArtistId != null && (protocol.Protocol != ProtocolKind.Jellyfin || string.IsNullOrWhiteSpace(libraryArtistId) ||
            libraryArtistId.Length > 500 || libraryArtistId.Any(char.IsControl))) return BadRequest();
        // The dashboard signs in with a cookie, so the media server is asked with the session's own token.
        var headers = protocol.Protocol == ProtocolKind.Jellyfin && !string.IsNullOrWhiteSpace(session.JellyfinAccessToken)
            ? new HeaderDictionary { ["X-Emby-Token"] = session.JellyfinAccessToken } : null;
        var asset = await artwork.ReadAsync(protocol, artist, title, album, token, libraryArtistId, headers);
        Response.Headers.CacheControl = asset != null ? "private, max-age=604800" : "private, max-age=3600";
        return asset != null ? File(asset.Bytes, asset.ContentType) : NoContent();
    }
}
