using allstarr.Core.Operations;

namespace allstarr.Tests;

public sealed class ExceptionOriginTests
{
    [Fact]
    public async Task Describe_NamesTheInnermostAllstarrMethodOfAnAsyncThrow()
    {
        var thrown = await Assert.ThrowsAsync<KeyNotFoundException>(() => ReadMissingAsync("absent"));

        var origin = ExceptionOrigin.Describe(thrown);

        Assert.StartsWith("KeyNotFoundException at ExceptionOriginTests.ReadMissingAsync", origin);
        Assert.DoesNotContain("absent", origin);
        Assert.DoesNotContain("/", origin);
    }

    [Fact]
    public void Describe_NamesTheTypeAloneForAnExceptionNeverThrown() =>
        Assert.Equal("InvalidOperationException", ExceptionOrigin.Describe(new InvalidOperationException("secret=value")));

    private static async Task<int> ReadMissingAsync(string key)
    {
        await Task.Yield();
        return new Dictionary<string, int>()[key];
    }
}
