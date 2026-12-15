using allstarr.Core.Providers.Tidal;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

public sealed partial class ProviderAccountsController
{
    /// <summary>
    /// Sends the signed-in dashboard user to Tidal's own sign-in page as the web player client. The address
    /// Tidal returns to is pasted into the account form, which exchanges it within ten minutes.
    /// </summary>
    [HttpGet("tidal/sign-in")]
    public IActionResult StartTidalSignIn([FromQuery] string? clientId = null)
    {
        if (!TryGetSession(out var session, out var error)) return error!;
        if (GetManagementAccessError(session) is { } accessError) return accessError;
        if (session.AllstarrUserId is not { } userId) return ManagementForbidden();
        if (HttpContext?.RequestServices?.GetService(typeof(TidalSignIn)) is not TidalSignIn signIn) return NotFound();
        Response.Headers.CacheControl = "no-store";
        return Redirect(signIn.Start(userId, clientId));
    }

    private async Task<(byte[]? Secret, string? Error)> NormalizeTidalSecretAsync(
        Guid? userId, byte[] supplied, CancellationToken cancellationToken)
    {
        if (HttpContext?.RequestServices?.GetService(typeof(TidalSignIn)) is not TidalSignIn signIn)
            return (null, "Tidal is not available on this server.");
        var result = await signIn.CompleteAsync(userId, supplied, cancellationToken);
        return (result.Secret, result.Error);
    }
}
