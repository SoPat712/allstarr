using allstarr.Core.Matching;
using allstarr.Core.Storage;
using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Controllers;

/// <summary>
/// Better copies of library songs. Every proposal is only a proposal: a song changes only when the listener who added it
/// (an administrator for the media server's own songs) approves it here. Listeners see their own songs' proposals;
/// administrators see the household's. While the feature is frozen (<see cref="LibraryBetterCopies.Offered"/>) every route
/// answers 404.
/// </summary>
[ApiController]
[Route("api/admin/library/better-copies")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed class LibraryBetterCopiesController(LibraryBetterCopies copies, IDbContextFactory<AllstarrDbContext> factory,
    IAntiforgery antiforgery) : ControllerBase, IActionFilter
{
    private const int MaxBatch = 200;

    void IActionFilter.OnActionExecuting(ActionExecutingContext context)
    {
        if (!LibraryBetterCopies.Offered) context.Result = NotFound();
    }

    void IActionFilter.OnActionExecuted(ActionExecutedContext context) { }

    public sealed record BatchRequest(Guid[]? Ids);

    private AdminAuthSession? Actor => HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] as AdminAuthSession;

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] bool all, CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (await ViewerAsync(token) is not { } viewer) return Forbidden();
        var proposals = await copies.ListAsync(viewer, all, token);
        return Ok(new
        {
            proposals,
            counts = new
            {
                proposed = proposals.Count(item => item.State == "proposed"),
                canApprove = proposals.Count(item => item.CanApprove),
                notReplaceable = proposals.Count(item => item.State == "proposed" && !item.Replaceable),
                inProgress = proposals.Count(item => item.State is "approved" or "replacing"),
                failed = proposals.Count(item => item.State == "failed")
            },
            scan = await copies.ScanStatusAsync(token),
            canScan = viewer.IsAdministrator,
            csrfToken = antiforgery.GetAndStoreTokens(HttpContext).RequestToken
        });
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (await ViewerAsync(token) is not { } viewer) return Forbidden();
        return await copies.GetAsync(viewer, id, token) is { } copy ? Ok(copy) : NotFound(new { error = "This proposal is not on your list." });
    }

    [HttpPost("scan")]
    public async Task<IActionResult> Scan(CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (await ViewerAsync(token) is not { IsAdministrator: true } viewer) return Forbidden("Administrator access required.");
        if (!await antiforgery.IsRequestValidAsync(HttpContext)) return CsrfRequired();
        var job = await copies.ScanNowAsync(viewer, token);
        return Accepted(new { jobId = job, scan = await copies.ScanStatusAsync(token) });
    }

    [HttpPost("{id:guid}/approve")]
    public Task<IActionResult> Approve(Guid id, CancellationToken token) =>
        DecideOneAsync((viewer, ids) => copies.ApproveAsync(viewer, ids, token), id, token);

    [HttpPost("approve")]
    public Task<IActionResult> ApproveMany([FromBody] BatchRequest request, CancellationToken token) =>
        DecideManyAsync((viewer, ids) => copies.ApproveAsync(viewer, ids, token), request, token);

    [HttpPost("{id:guid}/dismiss")]
    public Task<IActionResult> Dismiss(Guid id, CancellationToken token) =>
        DecideOneAsync((viewer, ids) => copies.DismissAsync(viewer, ids, token), id, token);

    [HttpPost("dismiss")]
    public Task<IActionResult> DismissMany([FromBody] BatchRequest request, CancellationToken token) =>
        DecideManyAsync((viewer, ids) => copies.DismissAsync(viewer, ids, token), request, token);

    [HttpPost("{id:guid}/restore")]
    public Task<IActionResult> Restore(Guid id, CancellationToken token) =>
        DecideOneAsync(async (viewer, _) => [await copies.RestoreAsync(viewer, id, token)], id, token);

    private async Task<IActionResult> DecideOneAsync(
        Func<LibraryBetterCopyViewer, Guid[], Task<IReadOnlyList<LibraryBetterCopyDecision>>> decide, Guid id, CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (await ViewerAsync(token) is not { } viewer) return Forbidden();
        if (!await antiforgery.IsRequestValidAsync(HttpContext)) return CsrfRequired();
        var result = (await decide(viewer, [id])).Single();
        return result.Code switch
        {
            null => Ok(result.Copy),
            "not_found" => NotFound(new { error = result.Error, code = result.Code }),
            "not_yours" => StatusCode(403, new { error = result.Error, code = result.Code }),
            _ => Conflict(new { error = result.Error, code = result.Code })
        };
    }

    private async Task<IActionResult> DecideManyAsync(
        Func<LibraryBetterCopyViewer, Guid[], Task<IReadOnlyList<LibraryBetterCopyDecision>>> decide, BatchRequest request,
        CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (await ViewerAsync(token) is not { } viewer) return Forbidden();
        if (!await antiforgery.IsRequestValidAsync(HttpContext)) return CsrfRequired();
        var ids = request.Ids?.Where(item => item != Guid.Empty).Distinct().ToArray() ?? [];
        if (ids.Length is 0 or > MaxBatch)
            return BadRequest(new { error = $"Choose between 1 and {MaxBatch} proposals.", code = "better_copies_batch_invalid" });
        var results = await decide(viewer, ids);
        return Ok(new
        {
            done = results.Where(item => item.Done).Select(item => item.Copy).ToArray(),
            refused = results.Where(item => !item.Done).Select(item => new { id = item.Id, code = item.Code, error = item.Error }).ToArray()
        });
    }

    private ObjectResult Forbidden(string error = "A linked user is required.") => StatusCode(403, new { error });

    private BadRequestObjectResult CsrfRequired() =>
        BadRequest(new { error = "Reload the better copies list before changing it.", code = "better_copies_csrf_required" });

    // The media server this person signed in with; proposals are for its library only.
    private async Task<LibraryBetterCopyViewer?> ViewerAsync(CancellationToken token)
    {
        if (Actor is not { AllstarrUserId: { } userId } session) return null;
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == userId && item.Enabled, token);
        return user == null ? null : new(user.Id, session.IsAdministrator, user.BackendType, user.BackendInstanceId);
    }
}
