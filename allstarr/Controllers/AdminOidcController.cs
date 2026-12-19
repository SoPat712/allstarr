using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

[ApiController]
[Route("api/admin/auth/oidc")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed class AdminOidcController(
    AdminOidcOptions options,
    AdminOidcLinks links,
    AdminAuthSessionService sessions,
    IAntiforgery antiforgery,
    ILogger<AdminOidcController> logger,
    AdminPasswordSignInPolicy? passwordSignIn = null) : ControllerBase
{
    internal const string OnlyWayInMessage =
        "Password sign-in is off, so single sign-on is your only way in. Turn password sign-in back on before disconnecting.";
    private bool PasswordSignIn => passwordSignIn?.Allowed != false;

    [HttpGet("status")]
    public async Task<IActionResult> Status(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-cache, no-store";
        Response.Headers.Pragma = "no-cache";
        if (!options.Enabled) return Ok(new { enabled = false, passwordSignIn = true });
        var pending = await HttpContext.AuthenticateAsync(AdminOidcOptions.PendingScheme);
        var session = await sessions.GetValidSessionAsync(Request, cancellationToken);
        return Ok(new
        {
            enabled = true,
            displayName = options.DisplayName,
            loginUrl = Request.PathBase + "/api/admin/auth/oidc/login",
            linkPending = pending.Succeeded,
            linked = session != null && await links.IsLinkedAsync(session, cancellationToken),
            signedInWithSso = session?.OidcSecretReferenceId != null,
            passwordSignIn = PasswordSignIn,
            csrfToken = AdminFormToken.Issue(antiforgery, HttpContext)
        });
    }

    [HttpGet("login")]
    public async Task<IActionResult> Login()
    {
        if (!options.Enabled) return NotFound();
        if (!options.IsRequestAllowed(Request)) return BadRequest(new { error = "SSO requires HTTPS unless the public address uses private/local HTTP on the admin port." });
        await HttpContext.SignOutAsync(AdminOidcOptions.PendingScheme);
        return Challenge(new AuthenticationProperties
        {
            RedirectUri = options.PublicUrl + "/api/admin/auth/oidc/complete",
            IsPersistent = false
        }, AdminOidcOptions.Scheme);
    }

    [HttpGet("complete")]
    public async Task<IActionResult> Complete(CancellationToken cancellationToken)
    {
        if (!options.Enabled) return NotFound();
        if (!options.IsRequestAllowed(Request)) return BadRequest(new { error = "SSO requires HTTPS unless the public address uses private/local HTTP on the admin port." });
        var pending = await HttpContext.AuthenticateAsync(AdminOidcOptions.PendingScheme);
        var key = pending.Principal == null ? null : AdminOidcLinks.IdentityKey(pending.Principal, options.ClientId);
        if (key == null) return Redirect(options.PublicUrl + "/?oidc=failed");
        try
        {
            var session = await links.SignInAsync(key, cancellationToken);
            if (session == null) return Redirect(options.PublicUrl + "/?oidc=link");
            // A new sign-in always gets a new session, and whatever session this browser carried before ends.
            foreach (var previous in sessions.ReadSessionIds(Request))
                await sessions.RemoveSessionAsync(previous, cancellationToken);
            AdminSessionCookies.Write(HttpContext, session);
            await HttpContext.SignOutAsync(AdminOidcOptions.PendingScheme);
            return Redirect(options.PublicUrl + "/");
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("OIDC backend validation failed ({ExceptionType})", exception.GetType().Name);
            return Redirect(options.PublicUrl + "/?oidc=failed");
        }
    }

    [HttpDelete("link")]
    public async Task<IActionResult> Unlink(CancellationToken cancellationToken)
    {
        if (!options.Enabled) return NotFound();
        var session = await sessions.GetValidSessionAsync(Request, cancellationToken);
        if (session == null) return Unauthorized();
        if (!await antiforgery.IsRequestValidAsync(HttpContext)) return BadRequest(new { error = "Reload the page before disconnecting SSO." });
        if (!PasswordSignIn) return Conflict(new { error = OnlyWayInMessage, code = "sso_only_way_in" });
        await links.UnlinkAsync(session, cancellationToken);
        await HttpContext.SignOutAsync(AdminOidcOptions.PendingScheme);
        if (session.OidcSecretReferenceId != null) AdminSessionCookies.Delete(HttpContext);
        return Ok(new { success = true });
    }

    [HttpDelete("pending")]
    public async Task<IActionResult> Cancel()
    {
        if (!options.Enabled) return NotFound();
        if (!await antiforgery.IsRequestValidAsync(HttpContext)) return BadRequest();
        await HttpContext.SignOutAsync(AdminOidcOptions.PendingScheme);
        return Ok(new { success = true });
    }
}
