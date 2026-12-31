namespace allstarr.Core.Operations;

internal static class RetryAfterHeader
{
    /// <summary>
    /// How long a service asked to be left alone: seconds or a date, zero when that has passed already. Null when the
    /// header is missing or can't be read.
    /// </summary>
    public static TimeSpan? Read(HttpResponseMessage response, DateTimeOffset now, TimeSpan? maximum = null)
    {
        var header = response.Headers.RetryAfter;
        if ((header?.Delta ?? header?.Date - now) is not { } wait) return null;
        if (wait < TimeSpan.Zero) return TimeSpan.Zero;
        return wait > maximum ? maximum : wait;
    }
}
