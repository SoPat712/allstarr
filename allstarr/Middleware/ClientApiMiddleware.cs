using allstarr.Core.Configuration;
using allstarr.Core.ClientApi;
using allstarr.Models.Settings;

namespace allstarr.Middleware;

public sealed class ClientApiMiddleware(RequestDelegate next, BackendSelectionAuthority backend,
    ClientApiAvailability availability, ILogger<ClientApiMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/allstarr"))
        {
            await next(context);
            return;
        }

        if (context.Connection.LocalPort != 8080 || backend.Type != BackendType.Jellyfin)
        {
            await ClientApiError.WriteAsync(context, 404);
            return;
        }

        try
        {
            if (!await availability.IsEnabledAsync(context))
            {
                await ClientApiError.WriteAsync(context, 404);
                return;
            }
            await next(context);
            if (context.Response.StatusCode >= 400 && !context.Response.HasStarted)
                await ClientApiError.WriteAsync(context, context.Response.StatusCode);
        }
        // A client that left before its answer is noted by the request log as having given up; nothing failed here.
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested && !context.Response.HasStarted) { }
        // A request the server would not read, such as a body over the route's size limit, is the client's mistake and
        // will never succeed: it is answered as such (413 becomes 400), not as a failure to retry, and not logged as one.
        catch (BadHttpRequestException exception) when (!context.Response.HasStarted)
        {
            logger.LogDebug("Client request refused with {StatusCode}: {Reason}", exception.StatusCode, exception.Message);
            context.Response.Clear();
            await ClientApiError.WriteAsync(context, ClientApiError.NormalizeStatus(exception.StatusCode) == 503 ? 400 : exception.StatusCode);
        }
        catch (Exception exception) when (!context.Response.HasStarted)
        {
            logger.LogError(exception, "Client request failed");
            context.Response.Clear();
            await ClientApiError.WriteAsync(context, 503);
        }
    }
}
