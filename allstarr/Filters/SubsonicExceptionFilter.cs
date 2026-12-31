using allstarr.Core.Playback;
using System.Net;
using allstarr.Core.Protocols;
using allstarr.Services.Subsonic;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace allstarr.Filters;

/// <summary>
/// Converts unhandled synthesized-route failures into safe Subsonic responses.
/// </summary>
public sealed class SubsonicExceptionFilter(
    SubsonicResponseBuilder responseBuilder,
    ILogger<SubsonicExceptionFilter> logger) : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is LocalCapacityException) LocalCapacityException.MarkResponse(context.HttpContext.Response);
        var error = Map(
            context.Exception,
            context.HttpContext.RequestAborted.IsCancellationRequested);
        (context.Exception as ProtocolProviderUnavailableException)?.MarkResponse(context.HttpContext.Response);
        // A source that is paused or a mistake in the request is no fault of the server.
        logger.Log(error.StatusCode < 500 || Middleware.RequestFailure.ExpectedUnavailability(context.HttpContext, context.Exception)
                ? LogLevel.Warning : LogLevel.Error,
            "Subsonic request failed safely ({ExceptionType}, code {ErrorCode})",
            context.Exception.GetType().Name,
            error.Code);

        var result = responseBuilder.CreateError(Format(context.HttpContext), error.Code, error.Message);
        switch (result)
        {
            case JsonResult json:
                json.StatusCode = error.StatusCode;
                break;
            case ContentResult content:
                content.StatusCode = error.StatusCode;
                break;
        }

        context.Result = result;
        context.ExceptionHandled = true;
    }

    internal static (int Code, string Message, int StatusCode) Map(
        Exception exception,
        bool requestAborted = false) => exception switch
        {
            LocalCapacityException busy => (0, busy.SafeMessage, StatusCodes.Status503ServiceUnavailable),
            ProtocolProviderAccountAccessException access =>
                (50, access.Message, StatusCodes.Status403Forbidden),
            ProtocolProviderUnavailableException unavailable =>
                (0, unavailable.Message, StatusCodes.Status503ServiceUnavailable),
            FileNotFoundException or KeyNotFoundException or
                HttpRequestException { StatusCode: HttpStatusCode.NotFound } =>
                (70, "Requested data was not found.", StatusCodes.Status404NotFound),
            BackendLibraryAccessException { Retryable: true } away =>
                (0, away.Message, StatusCodes.Status503ServiceUnavailable),
            UnauthorizedAccessException or
                HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } =>
                (50, "User is not authorized for this operation.", StatusCodes.Status403Forbidden),
            OperationCanceledException when requestAborted =>
                (0, "Request was canceled.", 499),
            TimeoutException or OperationCanceledException =>
                (0, "Request timed out.", StatusCodes.Status504GatewayTimeout),
            HttpRequestException { StatusCode: HttpStatusCode.BadRequest } =>
                (0, "Invalid byte range request.", StatusCodes.Status400BadRequest),
            HttpRequestException { StatusCode: HttpStatusCode.Conflict } =>
                (0, "The playback source changed. Try again.", StatusCodes.Status409Conflict),
            HttpRequestException { StatusCode: HttpStatusCode.RequestedRangeNotSatisfiable } =>
                (0, "The requested byte range is outside the available audio file.", StatusCodes.Status416RangeNotSatisfiable),
            HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } =>
                (0, "The requested service is temporarily unavailable.", StatusCodes.Status429TooManyRequests),
            NotSupportedException or InvalidOperationException =>
                (0, "The requested operation is unavailable.", StatusCodes.Status503ServiceUnavailable),
            HttpRequestException or IOException =>
                (0, "The requested service is temporarily unavailable.", StatusCodes.Status502BadGateway),
            ArgumentException =>
                (0, "Invalid request.", StatusCodes.Status400BadRequest),
            _ =>
                (0, "Request failed.", StatusCodes.Status500InternalServerError)
        };

    private static string Format(HttpContext context)
    {
        var requested = context.Items.TryGetValue(SubsonicAuthFilter.RequestParametersItemKey, out var value) &&
                        value is SubsonicRequestParameters parameters
            ? parameters.GetValueOrDefault("f", "xml")
            : context.Request.Query["f"].FirstOrDefault();
        return requested?.Equals("json", StringComparison.OrdinalIgnoreCase) == true ? "json" : "xml";
    }
}
