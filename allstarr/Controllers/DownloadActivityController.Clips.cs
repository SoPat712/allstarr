using allstarr.Core.Music;
using allstarr.Core.Playback;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

public partial class DownloadActivityController
{
    [HttpGet("clip/{itemId}")]
    public async Task<IActionResult> Clip(string itemId, [FromServices] LibrarySongClips clips, CancellationToken cancellationToken)
    {
        var session = HttpContext.Items.TryGetValue(AdminAuthSessionService.HttpContextSessionItemKey, out var value) ? value as AdminAuthSession : null;
        if (session?.AllstarrUserId is not { } listener) return NotFound();
        // The same rule as the song's cover: a listener who hides explicit songs doesn't hear them here either.
        if (!await AllowsDisplayAsync(session, itemId, null, cancellationToken) &&
            !await AllowsDisplayAsync(session, itemId, (await _libraryAccess.ResolveUserAsync(listener, cancellationToken)).Context, cancellationToken))
            return NotFound();
        try
        {
            if (await clips.OpenAsync(listener, itemId, cancellationToken) is not { } clip) return NotFound();
            Response.Headers.CacheControl = "private, max-age=3600";
            return File(clip, LibrarySongClips.ContentType, enableRangeProcessing: true);
        }
        catch (LocalCapacityException)
        {
            LocalCapacityException.MarkResponse(Response);
            return StatusCode(503, new { error = "Allstarr is at capacity. Try again shortly.", reasonCode = LocalCapacityException.Code });
        }
    }
}
