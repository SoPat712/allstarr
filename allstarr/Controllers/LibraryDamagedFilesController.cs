using allstarr.Core.Music;
using allstarr.Core.Storage;
using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Controllers;

/// <summary>
/// Library files Allstarr found unreadable parts in. For administrators only, since it names files by their path; the
/// files themselves are never changed from here.
/// </summary>
[ApiController]
[Route("api/admin/library/damaged-files")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed class LibraryDamagedFilesController(LibraryFileDamage damage, IDbContextFactory<AllstarrDbContext> factory,
    IAntiforgery antiforgery) : ControllerBase
{
    private AdminAuthSession? Actor => HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] as AdminAuthSession;

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (await ServerAsync(token) is not { } server) return Forbidden();
        var files = await damage.ListAsync(server.Protocol, server.Instance, token);
        return Ok(new { files, csrfToken = AdminFormToken.Issue(antiforgery, HttpContext) });
    }

    [HttpPost("{id:guid}/check")]
    public async Task<IActionResult> Check(Guid id, CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (await ServerAsync(token) is not { } server) return Forbidden();
        if (!await antiforgery.IsRequestValidAsync(HttpContext)) return Expired();
        var job = await damage.CheckAgainAsync(server.Protocol, server.Instance, id, server.Administrator, token);
        if (job == null) return Changed();
        return job == Guid.Empty
            ? Conflict(new { error = "Your media-server account can't open this song, so Allstarr can't check it again for you." })
            : Accepted(new { jobId = job });
    }

    [HttpPost("{id:guid}/hide")]
    public Task<IActionResult> Hide(Guid id, CancellationToken token) => SetHiddenAsync(id, true, token);

    [HttpPost("{id:guid}/show")]
    public Task<IActionResult> Show(Guid id, CancellationToken token) => SetHiddenAsync(id, false, token);

    private async Task<IActionResult> SetHiddenAsync(Guid id, bool hidden, CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (await ServerAsync(token) is not { } server) return Forbidden();
        if (!await antiforgery.IsRequestValidAsync(HttpContext)) return Expired();
        return await damage.SetHiddenAsync(server.Protocol, server.Instance, id, hidden, token) ? Ok(new { hidden }) : Changed();
    }

    private ObjectResult Forbidden() => StatusCode(403, new { error = "Administrator access required." });
    private BadRequestObjectResult Expired() =>
        BadRequest(new { error = "Reload the damaged files list before changing it.", code = "damaged_files_csrf_required" });
    private NotFoundObjectResult Changed() => NotFound(new { error = "This file isn't marked as damaged any more. Reload the list." });

    // The media server this administrator signed in with; only its library is listed.
    private async Task<(string Protocol, string Instance, Guid Administrator)?> ServerAsync(CancellationToken token)
    {
        if (Actor is not { IsAdministrator: true, AllstarrUserId: { } userId }) return null;
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == userId && item.Enabled, token);
        return user == null ? null : (user.BackendType, user.BackendInstanceId, user.Id);
    }
}
