using allstarr.Core.Protocols;

namespace allstarr.Middleware;

/// <summary>
/// Sorts a request that ended in an exception into the cases the error answer and its log line depend on, so the
/// exception handler and the client API agree on them.
/// </summary>
internal static class RequestFailure
{
    /// <summary>
    /// The client closed the connection before its answer, so a cancellation reached the request. Nothing failed on
    /// the server and nobody is left to read an answer: it is noted as 499 at debug level, never as a server error.
    /// </summary>
    public static bool ClientLeft(HttpContext context, Exception exception) =>
        exception is OperationCanceledException && context.RequestAborted.IsCancellationRequested;

    /// <summary>
    /// A cancellation or timeout the server raised itself while the client was still waiting, such as an outgoing
    /// call's time limit. The request ran out of time rather than hitting a fault, so it is answered as a gateway
    /// timeout and logged as a warning.
    /// </summary>
    public static bool TimedOut(HttpContext context, Exception exception) =>
        (exception is OperationCanceledException or TimeoutException) && !context.RequestAborted.IsCancellationRequested;

    /// <summary>
    /// A condition a listener can meet on a healthy server and that clears by itself: a timeout, or a music service
    /// that is cooling down, rate limited or signed out. It is a warning without a stack, not an error.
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
