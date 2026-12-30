using allstarr.Core.Configuration;
using allstarr.Core.ClientApi;
using allstarr.Core.Operations;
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
                availability.NoteTurnedAway();
                await ClientApiError.WriteAsync(context, 404);
                return;
            }
            await next(context);
            // Nobody reads an answer to a client that closed the connection (499), so none is written.
            if (context.Response.StatusCode >= 400 && context.Response.StatusCode != StatusCodes.Status499ClientClosedRequest &&
                !context.Response.HasStarted)
                await ClientApiError.WriteAsync(context, context.Response.StatusCode);
        }
        // A client that left before its answer is noted by the request log as having given up; nothing failed here.
        catch (Exception exception) when (RequestFailure.ClientLeft(context, exception) && !context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
        }
        // A request the server would not read, such as a body over the route's size limit, is the client's mistake and
        // will never succeed: it is answered as such (413 becomes 400), not as a failure to retry, and not logged as one.
        catch (BadHttpRequestException exception) when (!context.Response.HasStarted)
        {
            logger.LogDebug("Client request refused with {StatusCode}: {Reason}", exception.StatusCode, exception.Message);
            context.Response.Clear();
            await ClientApiError.WriteAsync(context, ClientApiError.NormalizeStatus(exception.StatusCode) == 503 ? 400 : exception.StatusCode);
        }
        // A time limit or a music service that is cooling down, rate limited or signed out clears by itself: the app
        // is told to try again later, and the log gets a warning without a stack rather than an error.
        catch (Exception exception) when (RequestFailure.ExpectedUnavailability(context, exception) && !context.Response.HasStarted)
        {
            logger.LogWarning("Client request {Path} could not be answered now: {Reason}",
                SafeOperationalText.Sanitize(context.Request.Path.Value), RequestFailure.Reason(exception));
            context.Response.Clear();
            await ClientApiError.WriteAsync(context, 503);
        }
        catch (Exception exception) when (!context.Response.HasStarted)
        {
            logger.LogError(exception, "Client request failed");
            context.Response.Clear();
            await ClientApiError.WriteAsync(context, 503);
        }
    }
}
