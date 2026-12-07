using allstarr.Core.ClientApi;

namespace allstarr.Middleware;

/// <summary>
/// Refuses a request path that would not mean the same thing to the media server as it does here. A relayed
/// address is put together from the decoded path, where a backslash folds like a slash, a decoded "?" or "#"
/// ends the path early and a decoded "%" is decoded a second time. A path the music-only policy read as one
/// route could then reach another. No client sends these characters in a path.
/// </summary>
public sealed class RequestPathGuardMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        return IsSafe(context.Request.Path.Value) ? next(context)
            : ClientApiError.WriteAsync(context, StatusCodes.Status400BadRequest);
    }

    public static bool IsSafe(string? path)
    {
        if (string.IsNullOrEmpty(path)) return true;
        for (var index = 0; index < path.Length; index++)
        {
            var character = path[index];
            if (character is '\\' or '?' or '#' || char.IsControl(character)) return false;
            // Only an encoded slash arrives still encoded; any other "%" before two hex digits was sent as "%25"
            // and would be decoded a second time upstream. A lone "%" in a name is harmless.
            if (character == '%' && index + 2 < path.Length && char.IsAsciiHexDigit(path[index + 1]) &&
                char.IsAsciiHexDigit(path[index + 2]) && !(path[index + 1] == '2' && path[index + 2] is 'F' or 'f'))
                return false;
        }
        return true;
    }
}
