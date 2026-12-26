using allstarr.Core.Providers.ArtistGrid;
using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

/// <summary>
/// The stored copy of ArtistGrid's lists that lets a search by song title alone find their songs. For administrators
/// only: building it asks a volunteer-run service for every list, so it starts only from here. A build is stopped like
/// any other job, with <c>POST api/admin/jobs/{jobId}/cancel</c>.
/// </summary>
[ApiController]
[Route("api/admin/artistgrid/index")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed class ArtistGridIndexController(ArtistGridIndexService index, IAntiforgery antiforgery) : ControllerBase
{
    private Guid? Administrator => HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey]
        is AdminAuthSession { IsAdministrator: true, AllstarrUserId: { } userId } ? userId : null;

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (Administrator == null) return Forbidden();
        return Ok(new
        {
            status = await index.StatusAsync(cancellationToken),
            csrfToken = AdminFormToken.Issue(antiforgery, HttpContext)
        });
    }

    /// <summary>Builds the index, or goes on with a build that stopped: only lists that aren't stored yet are fetched.</summary>
    [HttpPost("build")]
    public Task<IActionResult> Build(CancellationToken cancellationToken) => StartAsync(refresh: false, cancellationToken);

    /// <summary>Asks for every list again. The present index stays in use until the new one is complete.</summary>
    [HttpPost("refresh")]
    public Task<IActionResult> Refresh(CancellationToken cancellationToken) => StartAsync(refresh: true, cancellationToken);

    [HttpDelete]
    public async Task<IActionResult> Delete(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (Administrator == null) return Forbidden();
        if (!await antiforgery.IsRequestValidAsync(HttpContext)) return Expired();
        try
        {
            if (!await index.DeleteAsync(cancellationToken))
                return Conflict(new { error = "Stop the build before deleting the index.", code = "artistgrid_index_building" });
        }
        catch (UnauthorizedAccessException)
        {
            return Conflict(new
            {
                error = "Allstarr can't delete the index folder: it is a link, or its files belong to someone else.",
                code = ArtistGridIndexJobHandler.FolderCode
            });
        }
        return Ok(new { status = await index.StatusAsync(cancellationToken) });
    }

    private async Task<IActionResult> StartAsync(bool refresh, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (Administrator is not { } administrator) return Forbidden();
        if (!await antiforgery.IsRequestValidAsync(HttpContext)) return Expired();
        var jobId = await index.StartAsync(administrator, refresh, cancellationToken);
        return Accepted(new { jobId, status = await index.StatusAsync(cancellationToken) });
    }

    private ObjectResult Forbidden() => StatusCode(403, new { error = "Administrator access required." });

    private BadRequestObjectResult Expired() =>
        BadRequest(new { error = "Reload the page before changing the ArtistGrid index.", code = "artistgrid_index_csrf_required" });
}
