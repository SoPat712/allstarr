using allstarr.Core.Wanted;
using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

/// <summary>The dashboard's view of the wanted list: the signed-in listener's own, or any listener's for an administrator.</summary>
[ApiController]
[Route("api/admin/wanted")]
[ListenerAccess]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed class WantedSongsController(WantedSongs wanted) : ControllerBase
{
    [HttpGet]
    public Task<IActionResult> List([FromQuery] Guid? userId, CancellationToken token) =>
        ExecuteAsync(userId, async owner => Ok(new { songs = await wanted.ListAsync(owner, token) }));

    [HttpPost("{id:guid}/retry")]
    public Task<IActionResult> Retry(Guid id, [FromQuery] Guid? userId, CancellationToken token) =>
        ExecuteAsync(userId, async owner => Ok(await wanted.RetryNowAsync(owner, id, token)));

    private async Task<IActionResult> ExecuteAsync(Guid? userId, Func<Guid, Task<IActionResult>> action)
    {
        if (HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] is not AdminAuthSession session) return Unauthorized();
        if (session.AllstarrUserId is not { } self) return StatusCode(403, new { error = "A linked user is required." });
        if (userId is { } other && other != self && !session.IsAdministrator)
            return StatusCode(403, new { error = "Only an administrator can see another listener's wanted songs." });
        try { return await action(userId ?? self); }
        catch (KeyNotFoundException) { return NotFound(new { error = "That wanted song is no longer on the list." }); }
    }
}
