using allstarr.Core.Operations;
using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

/// <summary>The running version, the newest one meant for it, and "Not now" for the notice on Home. Administrators only.</summary>
[ApiController]
[Route("api/admin/new-version")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed class NewVersionController(NewVersionCheck check) : ControllerBase
{
    public sealed record HideBody(string? Version);

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken token) =>
        RequireAdministrator() is { } refused ? refused : Ok(await check.StatusAsync(token));

    /// <summary>Hides this version from Home for good. A later version shows again.</summary>
    [HttpPost("hide")]
    public async Task<IActionResult> Hide([FromBody] HideBody body, CancellationToken token)
    {
        if (RequireAdministrator() is { } refused) return refused;
        return await check.HideAsync(body.Version, Session()?.AllstarrUserId, token)
            ? Ok(await check.StatusAsync(token))
            : BadRequest(new { error = "That version isn't one Allstarr knows about." });
    }

    private AdminAuthSession? Session() =>
        HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] as AdminAuthSession;

    private IActionResult? RequireAdministrator() => Session() switch
    {
        null => Unauthorized(new { error = "Authentication required" }),
        { IsAdministrator: false } => StatusCode(StatusCodes.Status403Forbidden, new { error = "Administrator permissions required" }),
        _ => null
    };
}
