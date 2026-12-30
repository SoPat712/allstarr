using allstarr.Core.Operations;

namespace allstarr.Tests;

internal sealed class TestClock(DateTimeOffset now) : IPlatformClock
{
    public DateTimeOffset UtcNow { get; set; } = now;
}
