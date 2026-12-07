using allstarr.Core.Operations;
using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

/// <summary>A redacted archive an administrator can read part by part before attaching it to a bug report.</summary>
[ApiController]
[Route("api/admin/support-bundle")]
[ServiceFilter(typeof(AdminPortFilter), Order = -4000)]
public sealed class SupportBundleController(SupportBundleService bundle, IPlatformClock clock) : ControllerBase
{
    [HttpGet]
    public Task<IActionResult> Preview(CancellationToken token) => ExecuteAsync(async () => Ok(await bundle.PreviewAsync(token)));

    [HttpGet("parts/{name}")]
    public Task<IActionResult> Part(string name, CancellationToken token) => ExecuteAsync(async () =>
        SupportBundleService.IsPart(name)
            ? Content(await bundle.ReadPartAsync(name, token), name.EndsWith(".json", StringComparison.Ordinal) ? "application/json" : "text/plain")
            : NotFound(new { error = "That part is not in the support bundle." }));

    [HttpGet("download")]
    public Task<IActionResult> Download(CancellationToken token) => ExecuteAsync(async () =>
        File(await bundle.ArchiveAsync(token), "application/zip", $"allstarr-support-{clock.UtcNow:yyyyMMdd-HHmmss}.zip"));

    private async Task<IActionResult> ExecuteAsync(Func<Task<IActionResult>> action)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] is not AdminAuthSession session)
            return Unauthorized(new { error = "Sign in again to continue." });
        if (!session.IsAdministrator)
            return StatusCode(403, new { error = "Only an administrator can build a support bundle." });
        return await action();
    }
}
