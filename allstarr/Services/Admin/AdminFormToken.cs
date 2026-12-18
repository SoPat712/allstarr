using Microsoft.AspNetCore.Antiforgery;

namespace allstarr.Services.Admin;

/// <summary>Issues the dashboard's form token for a response.</summary>
public static class AdminFormToken
{
    /// <summary>
    /// A response carrying a form token must not be cached, so antiforgery sets these headers itself and logs a warning
    /// each time it has to replace another value. Setting them first keeps that warning for a response that really
    /// asked to be cached.
    /// </summary>
    public static string? Issue(IAntiforgery antiforgery, HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-cache, no-store";
        context.Response.Headers.Pragma = "no-cache";
        return antiforgery.GetAndStoreTokens(context).RequestToken;
    }
}
