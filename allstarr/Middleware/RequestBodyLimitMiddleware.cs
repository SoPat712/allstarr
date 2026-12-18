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
}

/// <summary>
/// Kestrel takes bodies of any size here, since a proxy in front may set its own limit. Without one, an anonymous
/// request could make a route that reads its whole body hold any amount of memory. Each request gets its route's
/// limit ([RequestSizeLimit] or [DisableRequestSizeLimit]) or the default, and a declared length over it is refused
/// with 413 before anything is read.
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
