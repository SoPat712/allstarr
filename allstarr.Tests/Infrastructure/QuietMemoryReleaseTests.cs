using allstarr.Core.Operations;

namespace allstarr.Tests;

public sealed class QuietMemoryReleaseTests
{
    private const long Busy = QuietMemoryRelease.QuietBytesPerMinute * 4;
    private readonly QuietMemoryRelease _release = new();
    private long _allocated;
    private int _minute;

    [Fact]
    public void MemoryIsGivenBackOnceWorkIsOverAndNotAgainWithoutNewWork()
    {
        Assert.DoesNotContain(true, Minutes(20, Busy));
        Assert.Equal([false, true], Minutes(2, 0));
        Assert.DoesNotContain(true, Minutes(120, 0));

        // The next batch of work earns another one, at most every quarter of an hour.
        Assert.DoesNotContain(true, Minutes(10, Busy));
        Assert.Equal([false, true], Minutes(2, 0));
        Assert.DoesNotContain(true, Minutes(4, Busy));
        Assert.Equal(Enumerable.Repeat(false, 10).Append(true), Minutes(11, 0));
    }

    [Fact]
    public void ABusyServerIsNeverPaused() => Assert.DoesNotContain(true, Minutes(600, Busy));

    private bool[] Minutes(int count, long allocatedEach) => Enumerable.Range(0, count)
        .Select(_ => _release.IsDue(TimeSpan.FromMinutes(++_minute), _allocated += allocatedEach)).ToArray();
}
