namespace allstarr.Providers.Extensions;

/// <summary>The service asked for a pause, and the call ended because of it.</summary>
/// <param name="wait">What was left of the pause.</param>
internal sealed class ExtensionRateLimitedException(TimeSpan wait, Exception? inner = null)
    : InvalidOperationException($"rate_limited retry_after_seconds={Math.Clamp((int)Math.Ceiling(wait.TotalSeconds), 1, 3600)}", inner)
{
    public TimeSpan Wait => wait;
}
