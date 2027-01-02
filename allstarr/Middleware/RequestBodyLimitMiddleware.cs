using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;

namespace allstarr.Middleware;

/// <summary>Request body sizes for routes that read the whole body into memory.</summary>
public static class RequestBodyLimits
{
    /// <summary>Every route without a limit of its own; Kestrel's usual default.</summary>
    public const long Default = 30_000_000;

    /// <summary>A sign-in is a username and a password.</summary>
    public const long SignIn = 64 * 1024;

    /// <summary>A playback report can carry the client's whole queue.</summary>
    public const long PlaybackReport = 4 * 1024 * 1024;

    /// <summary>The sign-in can be in the body, so it's read from anybody. The ids of 100,000 songs fit.</summary>
    public const long SubsonicRequest = 4 * 1024 * 1024;
}

/// <summary>
/// Kestrel takes bodies of any size here, so this gives each request its route's limit ([RequestSizeLimit] or
/// [DisableRequestSizeLimit]) or the default, and refuses a larger declared length with 413 before reading anything.
/// </summary>
public sealed class RequestBodyLimitMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        var metadata = context.GetEndpoint()?.Metadata.GetMetadata<IRequestSizeLimitMetadata>();
        var limit = metadata == null ? RequestBodyLimits.Default : metadata.MaxRequestBodySize;
        if (limit is { } maximum && context.Request.ContentLength > maximum)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return Task.CompletedTask;
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
            feature.MaxRequestBodySize = limit;
        return next(context);
    }
}
