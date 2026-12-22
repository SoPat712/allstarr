using System.Diagnostics;
using allstarr.Core.Operations;
using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.WebUtilities;
using allstarr.Services.Admin;

namespace allstarr.Middleware;

/// <summary>
/// Global exception handler that returns errors in the request protocol.
/// </summary>
public class GlobalExceptionHandler : IExceptionHandler
{
    private readonly ILogger<GlobalExceptionHandler> _logger;

    public GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger)
    {
        _logger = logger;
    }

    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        // A client that closed the connection is not a server failure: nobody reads an answer, and a 500 here would
        // count against the server's health. 499 is the conventional status for it.
        if (RequestFailure.ClientLeft(httpContext, exception))
        {
            _logger.LogDebug("Client closed the connection before {Path} was answered",
                SafeOperationalText.Sanitize(httpContext.Request.Path.Value));
            if (!httpContext.Response.HasStarted) httpContext.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
            return true;
        }

        if (httpContext.Request.Path.StartsWithSegments("/allstarr"))
        {
            // The client API answers every temporary condition as 503 (its contract has no 504), but only a fault is
            // an error worth a stack.
            if (RequestFailure.ExpectedUnavailability(httpContext, exception))
                _logger.LogWarning("Client request {Path} could not be answered now: {Reason}",
                    SafeOperationalText.Sanitize(httpContext.Request.Path.Value), RequestFailure.Reason(exception));
            else
                _logger.LogError(exception, "Client request failed");
            if (!httpContext.Response.HasStarted)
                await allstarr.Core.ClientApi.ClientApiError.WriteAsync(httpContext, 503);
            return true;
        }

        if (exception is AdminBackendSessionUnavailableException &&
            httpContext.Connection.LocalPort == 5275 &&
            (httpContext.Request.Path.Value?.StartsWith("/api/admin", StringComparison.OrdinalIgnoreCase) == true))
        {
            _logger.LogWarning("Administrator backend session validation is temporarily unavailable");
            httpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            httpContext.Response.ContentType = "application/json";
            await httpContext.Response.WriteAsJsonAsync(new
            {
                error = "Backend temporarily unavailable",
                message = "The media backend is temporarily unavailable. Try again."
            }, cancellationToken);
            return true;
        }

        var endpoint = httpContext.Features.Get<IExceptionHandlerFeature>()?.Endpoint ?? httpContext.GetEndpoint();
        var protocol = httpContext.GetProtocolExecutionContext()?.Protocol;
        var subsonic = protocol == ProtocolKind.Subsonic || protocol == null &&
            (httpContext.Request.Path.StartsWithSegments("/rest", StringComparison.OrdinalIgnoreCase) ||
             endpoint?.Metadata.GetMetadata<ControllerActionDescriptor>()?.ControllerName == "Subsonic");
        var jellyfin = !subsonic && httpContext.Connection.LocalPort != 5275;
        var (statusCode, subsonicErrorCode, errorMessage) = MapExceptionToResponse(exception);
        if (jellyfin && exception is UnauthorizedAccessException) statusCode = StatusCodes.Status403Forbidden;
        if (exception is LocalCapacityException) LocalCapacityException.MarkResponse(httpContext.Response);
        (exception as ProtocolProviderUnavailableException)?.MarkResponse(httpContext.Response);
        var routePattern = (endpoint as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
        // An answer in the 400s blames the request, a gateway timeout means the request ran out of time rather than hit
        // a fault, and a paused source recovers by itself, so all are warnings. The log keeps no stack, so the line names
        // the code it came from.
        _logger.Log(
            statusCode < 500 || RequestFailure.ExpectedUnavailability(httpContext, exception) ? LogLevel.Warning : LogLevel.Error,
            exception,
            "Unhandled {ErrorKind} on route {RoutePattern}; returning {StatusCode} (from {Origin})",
            exception.GetType().Name,
            routePattern,
            statusCode,
            ExceptionOrigin.Frame(exception) ?? "unknown");

        httpContext.Response.StatusCode = statusCode;
        if (jellyfin)
        {
            var problem = new ProblemDetails
            {
                Type = "about:blank",
                Title = ReasonPhrases.GetReasonPhrase(statusCode),
                Status = statusCode
            };
            problem.Extensions["traceId"] = Activity.Current?.Id ?? httpContext.TraceIdentifier;
            await httpContext.Response.WriteAsJsonAsync(problem, options: null,
                contentType: "application/problem+json", cancellationToken: cancellationToken);
        }
        else
        {
            httpContext.Response.ContentType = "application/json";
            var response = CreateSubsonicErrorResponse(subsonicErrorCode, errorMessage);
            await httpContext.Response.WriteAsJsonAsync(response, cancellationToken);
        }

        return true;
    }

    /// <summary>
    /// Maps exception types to HTTP status codes and Subsonic error codes
    /// </summary>
    private (int statusCode, int subsonicErrorCode, string message) MapExceptionToResponse(Exception exception)
    {
        return exception switch
        {
            // A body over the route's size limit, or a malformed request the server refused to read.
            Microsoft.AspNetCore.Http.BadHttpRequestException bad => (bad.StatusCode, 10,
                bad.StatusCode == StatusCodes.Status413PayloadTooLarge ? "Request body too large" : "Invalid request"),

            // Allstarr itself is full for the moment (503)
            LocalCapacityException busy => (503, 0, busy.SafeMessage),

            // Not Found errors (404)
            FileNotFoundException => (404, 70, "Resource not found"),
            DirectoryNotFoundException => (404, 70, "Directory not found"),

            // Authentication errors (401)
            UnauthorizedAccessException => (401, 40, "Wrong username or password"),

            // Bad Request errors (400)
            ArgumentNullException => (400, 10, "Required parameter is missing"),
            ArgumentException => (400, 10, "Invalid request"),
            FormatException => (400, 10, "Invalid format"),
            InvalidOperationException => (400, 10, "Operation not valid"),

            // A source that is paused, signed out or rate limited (503), as playback and the client API answer it
            ProtocolProviderUnavailableException unavailable => (503, 0, unavailable.Message),

            // External service errors (502)
            HttpRequestException => (502, 0, "External service unavailable"),
            // A client that left is answered before this, so a cancellation here is an internal time limit, such as
            // an outgoing call's timeout, while the client still waits.
            TimeoutException or OperationCanceledException => (504, 0, "Request timeout"),

            // Generic server error (500)
            _ => (500, 0, "An internal server error occurred")
        };
    }

    /// <summary>
    /// Creates a Subsonic-compatible error response
    /// Subsonic error codes:
    /// 0 = Generic error
    /// 10 = Required parameter missing
    /// 20 = Incompatible Subsonic REST protocol version
    /// 30 = Incompatible Subsonic REST protocol version (server)
    /// 40 = Wrong username or password
    /// 50 = User not authorized
    /// 60 = Trial period for the Subsonic server is over
    /// 70 = Requested data was not found
    /// </summary>
    private object CreateSubsonicErrorResponse(int code, string message)
    {
        return new Dictionary<string, object>
        {
            ["subsonic-response"] = new
            {
                status = "failed",
                version = "1.16.1",
                error = new { code, message }
            }
        };
    }
}
