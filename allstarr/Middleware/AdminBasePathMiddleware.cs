using allstarr.Services.Admin;

namespace allstarr.Middleware;

/// <summary>Removes the configured URL prefix on the dashboard's port, whether or not a reverse proxy already did.</summary>
public sealed class AdminBasePathMiddleware
{
    private const int AdminPort = 5275;

    private readonly RequestDelegate _next;
    private readonly AdminBasePath _basePath;

    public AdminBasePathMiddleware(RequestDelegate next, AdminBasePath basePath)
    {
        _next = next;
        _basePath = basePath ?? throw new ArgumentNullException(nameof(basePath));
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Connection.LocalPort != AdminPort || _basePath.Value.Length == 0)
        {
            await _next(context);
            return;
        }

        var configuredPrefix = _basePath.Value;
        var requestPath = context.Request.Path.Value ?? "/";

        if (string.Equals(requestPath, configuredPrefix, StringComparison.Ordinal))
        {
            // Without the trailing slash the page's relative asset addresses would miss the prefix.
            context.Response.StatusCode = StatusCodes.Status308PermanentRedirect;
            context.Response.Headers.Location = configuredPrefix + "/" + context.Request.QueryString;
            return;
        }

        if (requestPath.StartsWith(configuredPrefix + "/", StringComparison.Ordinal))
        {
            context.Request.PathBase = configuredPrefix;
            context.Request.Path = requestPath[configuredPrefix.Length..];
        }
        else
        {
            // The proxy removed the prefix; PathBase keeps it for generated addresses and cookie paths.
            context.Request.PathBase = configuredPrefix;
        }

        await _next(context);
    }
}
