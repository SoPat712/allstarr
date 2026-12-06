namespace allstarr.Middleware;

/// <summary>
/// Temporary: the client API used to live at /allstarr/v2 and now lives at /allstarr/v1. Apps built before the move
/// still call /allstarr/v2, so this serves those requests, and the paths inside their batch reads, from the /allstarr/v1
/// endpoints. It runs first, so every later step (request log, client API checks, sign-in, compression, routing) sees
/// only the current path. Remove this file, its registration in Program.cs and its use in V2BatchDispatcher once those
/// apps have moved to /allstarr/v1.
/// </summary>
public sealed class LegacyClientApiPathMiddleware(RequestDelegate next)
{
    private static readonly PathString Legacy = "/allstarr/v2";
    private static readonly PathString Current = "/allstarr/v1";

    public Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Path.StartsWithSegments(Legacy, StringComparison.OrdinalIgnoreCase, out var rest))
            context.Request.Path = Current.Add(rest);
        return next(context);
    }

    /// <summary>The current path for a batch entry written against /allstarr/v2; any other path is returned unchanged.</summary>
    public static string Canonical(string path) =>
        path.StartsWith(Legacy.Value + "/", StringComparison.Ordinal) ? Current.Value + path[Legacy.Value!.Length..] : path;
}
