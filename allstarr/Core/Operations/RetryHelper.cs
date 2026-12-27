namespace allstarr.Core.Operations;

public static class RetryHelper
{
    private const string StatedWaitKey = "allstarr.stated-wait";
    private static readonly TimeSpan LongestStatedWait = TimeSpan.FromHours(1);

    /// <summary>How long the service asked to be left alone, when the refusal said so.</summary>
    internal static TimeSpan? StatedWait(HttpRequestException exception) => exception.Data[StatedWaitKey] as TimeSpan?;

    internal static HttpResponseMessage EnsureSuccessOrDispose(HttpResponseMessage response)
    {
        try
        {
            return response.EnsureSuccessStatusCode();
        }
        catch (HttpRequestException exception)
        {
            // The answer is gone once the exception is out, so the wait it named travels with the exception.
            var wait = response.Headers.RetryAfter?.Delta ?? response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero) exception.Data[StatedWaitKey] = wait > LongestStatedWait ? LongestStatedWait : wait.Value;
            response.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Asks again after a short outage. A rate limit is passed up at once: asking again seconds later only prolongs it,
    /// and whoever scheduled the work waits the time the service named.
    /// </summary>
    public static async Task<T> RetryWithBackoffAsync<T>(
        Func<Task<T>> action,
        ILogger logger,
        int maxRetries = 3,
        int initialDelayMs = 1000,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRetries, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(initialDelayMs);
        Exception? lastException = null;

        for (int attempt = 0; attempt < maxRetries; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                return await action();
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
            {
                lastException = ex;
                if (attempt < maxRetries - 1)
                {
                    var delay = initialDelayMs * (int)Math.Pow(2, attempt);
                    logger.LogWarning(
                        "Retry attempt {Attempt}/{MaxRetries} after {Delay}ms ({Message})",
                        attempt + 1, maxRetries, delay, ex.Message);
                    await Task.Delay(delay, cancellationToken);
                }
            }
        }

        throw lastException!;
    }

    public static Task RetryWithBackoffAsync(
        Func<Task> action,
        ILogger logger,
        int maxRetries = 3,
        int initialDelayMs = 1000,
        CancellationToken cancellationToken = default)
    {
        return RetryWithBackoffAsync(async () =>
        {
            await action();
            return true;
        }, logger, maxRetries, initialDelayMs, cancellationToken);
    }
}
