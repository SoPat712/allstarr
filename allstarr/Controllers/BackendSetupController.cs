using System.Text.Json;
using allstarr.Core.Configuration;
using allstarr.Core.Storage;
using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace allstarr.Controllers;

[ApiController]
[Route("api/admin/auth/setup")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed class BackendSetupController(BackendSetupService setup, DurableStorageState storage,
    IAntiforgery antiforgery, IHostApplicationLifetime lifetime, AdminSetupSignIn? signIn = null) : ControllerBase
{
    [HttpGet]
    public IActionResult Status()
    {
        Response.Headers.CacheControl = "no-cache, no-store";
        Response.Headers.Pragma = "no-cache";
        return Ok(new
        {
            configured = setup.IsConfigured,
            storageReady = storage.GetSnapshot().Readiness == DurableStorageReadiness.Ready,
            step = SetupGuide.Steps[0],
            csrfToken = setup.IsConfigured ? null : AdminFormToken.Issue(antiforgery, HttpContext)
        });
    }

    /// <summary>Media servers answering at the usual Docker addresses, offered only until setup is done.</summary>
    [HttpGet("discover")]
    public async Task<IActionResult> Discover([FromServices] BackendDiscovery discovery, CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (setup.IsConfigured)
            return NotFound(new { error = "A media server is already configured.", code = "backend_already_configured" });
        return Ok(new { candidates = await discovery.FindAsync(token) });
    }

    [HttpPost]
    [EnableRateLimiting(AdminSignInRateLimiting.PolicyName)]
    [RequestSizeLimit(8192)]
    public async Task<IActionResult> Save([FromBody] BackendSetupRequest request, CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (!await antiforgery.IsRequestValidAsync(HttpContext))
            return BadRequest(new { error = "Reload setup before saving the media server.", code = "setup_csrf_required" });
        try
        {
            var saved = await setup.SaveAsync(request, token);
            // The administrator just proved who they are; their session waits in storage for the restarted process.
            var session = signIn == null ? null : await signIn.SignInAsync(saved, request.Username, request.Password, token);
            if (session != null) AdminSessionCookies.Write(HttpContext, session);
            AdminProcessRestart.Schedule(HttpContext, lifetime);
            return Ok(new
            {
                saved = true,
                requiresRestart = true,
                signedIn = session != null,
                message = session != null
                    ? "The media server is saved. Allstarr will restart and keep you signed in."
                    : "The media server is saved. Allstarr will restart; sign in when it returns."
            });
        }
        catch (BackendSetupException error)
        {
            var status = error.Code switch
            {
                "backend_already_configured" => 409,
                "administrator_required" => 403,
                "storage_unavailable" => 503,
                _ => 400
            };
            return StatusCode(status, new { error = error.Message, code = error.Code });
        }
        catch (HttpRequestException)
        {
            // Inside a container the usual reason is an address that only works on the host itself.
            var message = Uri.TryCreate(request.Url, UriKind.Absolute, out var address) && address.IsLoopback
                ? $"Allstarr couldn't reach {address.Host}. In a container that address is Allstarr itself, so enter the address your media server has on your network."
                : "Allstarr couldn't reach a media server at that address. Check the address and that the server is running, then retry.";
            return StatusCode(503, new { error = message, code = "setup_unavailable" });
        }
        catch (Exception error) when (error is JsonException or IOException or InvalidOperationException)
        { return StatusCode(503, new { error = "Media-server verification or storage is unavailable. Check the server and data folder, then retry.", code = "setup_unavailable" }); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return StatusCode(503, new { error = "Media-server verification timed out. Check its address and retry.", code = "setup_timeout" }); }
        finally { request.Password = ""; }
    }
}
