using allstarr.Core.Matching;
using allstarr.Core.Storage;
using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Controllers;

/// <summary>
/// Duplicate songs in the media server's library. Every group is listed with the copy that is kept; copies Allstarr
/// placed can be moved to a hidden holding folder and put back, the rest come with what to do by hand.
/// </summary>
[ApiController]
[Route("api/admin/library/duplicates")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed class LibraryDuplicatesController(LibraryDuplicates duplicates, IDbContextFactory<AllstarrDbContext> factory,
    IAntiforgery antiforgery) : ControllerBase
{
    private AdminAuthSession? Actor => HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] as AdminAuthSession;

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (await ServerAsync(token) is not { } server) return Forbidden();
        var groups = await duplicates.FindAsync(server.Protocol, server.Instance, token);
        return Ok(new
        {
            groups,
            canQuarantine = groups.Sum(group => group.Copies.Count(copy => copy.Action == "quarantine")),
            leftForYou = groups.Sum(group => group.Copies.Count(copy => copy.Action == "manual")),
            csrfToken = antiforgery.GetAndStoreTokens(HttpContext).RequestToken
        });
    }

    [HttpGet("{key}")]
    public async Task<IActionResult> Preview(string key, CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (await ServerAsync(token) is not { } server) return Forbidden();
        var group = await duplicates.PreviewAsync(server.Protocol, server.Instance, key, token);
        return group == null ? NotFound(new { error = "This duplicate group has changed. Reload the list." }) : Ok(group);
    }

    [HttpPost("{key}/quarantine")]
    public async Task<IActionResult> Quarantine(string key, CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (await ServerAsync(token) is not { } server) return Forbidden();
        if (!await antiforgery.IsRequestValidAsync(HttpContext))
            return BadRequest(new { error = "Reload the duplicate list before moving copies.", code = "duplicates_csrf_required" });
        var result = await duplicates.QuarantineAsync(server.Protocol, server.Instance, key, Actor?.AllstarrUserId, token);
        return result == null ? NotFound(new { error = "This duplicate group has changed. Reload the list." }) : Ok(result);
    }

    [HttpGet("quarantine")]
    public async Task<IActionResult> Quarantined(CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (await ServerAsync(token) is not { } server) return Forbidden();
        return Ok(new
        {
            entries = await duplicates.ListQuarantineAsync(server.Protocol, server.Instance, token),
            csrfToken = antiforgery.GetAndStoreTokens(HttpContext).RequestToken
        });
    }

    [HttpPost("quarantine/{id:guid}/restore")]
    public async Task<IActionResult> Restore(Guid id, CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (await ServerAsync(token) is not { } server) return Forbidden();
        if (!await antiforgery.IsRequestValidAsync(HttpContext))
            return BadRequest(new { error = "Reload the holding folder list before putting a copy back.", code = "duplicates_csrf_required" });
        return await duplicates.RestoreAsync(server.Protocol, server.Instance, id, Actor?.AllstarrUserId, token) switch
        {
            null => NotFound(new { error = "This copy is not in the holding folder." }),
            false => Conflict(new { error = "Another file now has this copy's place in the library, or the held copy is missing." }),
            true => Ok(new { restored = true })
        };
    }

    private ObjectResult Forbidden() => StatusCode(403, new { error = "Administrator access required." });

    // The media server this administrator signed in with; duplicates are found on its library only.
    private async Task<(string Protocol, string Instance)?> ServerAsync(CancellationToken token)
    {
        if (Actor is not { IsAdministrator: true, AllstarrUserId: { } userId }) return null;
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == userId && item.Enabled, token);
        return user == null ? null : (user.BackendType, user.BackendInstanceId);
    }
}
