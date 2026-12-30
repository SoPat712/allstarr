using allstarr.Core.Protocols;

namespace allstarr.Middleware;

/// <summary>Sorts failed requests into cases, so the exception handler and the client API agree on them.</summary>
internal static class RequestFailure
{
    /// <summary>The client closed the connection before its answer. Nothing failed, so it is noted as 499 at debug level.</summary>
    public static bool ClientLeft(HttpContext context, Exception exception) =>
        exception is OperationCanceledException && context.RequestAborted.IsCancellationRequested;

    /// <summary>The server ran out of time while the client was still waiting: a gateway timeout and a warning, not a fault.</summary>
    public static bool TimedOut(HttpContext context, Exception exception) =>
        (exception is OperationCanceledException or TimeoutException) && !context.RequestAborted.IsCancellationRequested;

    /// <summary>
    /// Something that clears by itself: a timeout, or a service that is cooling down, rate limited or signed out. A warning
    /// without a stack, not an error.
    /// </summary>
    public static bool ExpectedUnavailability(HttpContext context, Exception exception) =>
        TimedOut(context, exception) || exception is ProtocolProviderUnavailableException;

    /// <summary>The safe, short reason for an expected unavailability, for its log line.</summary>
    public static string Reason(Exception exception) => exception switch
    {
        ProtocolProviderUnavailableException unavailable => unavailable.Message,
        OperationCanceledException or TimeoutException => "timed out",
        _ => exception.GetType().Name
    };
}
