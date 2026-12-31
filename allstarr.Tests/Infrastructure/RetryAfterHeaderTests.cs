using allstarr.Core.Operations;

namespace allstarr.Tests;

public sealed class RetryAfterHeaderTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 4, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("90", 90)]
    [InlineData("Mon, 04 May 2026 12:02:00 GMT", 120)]
    [InlineData("Mon, 04 May 2026 11:59:00 GMT", 0)]
    [InlineData("soon", null)]
    [InlineData(null, null)]
    public void ReadsSecondsAndDates(string? header, int? seconds)
    {
        using var response = new HttpResponseMessage();
        if (header != null) response.Headers.TryAddWithoutValidation("Retry-After", header);

        Assert.Equal(seconds is { } expected ? TimeSpan.FromSeconds(expected) : null, RetryAfterHeader.Read(response, Now));
    }

    [Fact]
    public void NeverWaitsLongerThanTheCallerAllows()
    {
        using var response = new HttpResponseMessage();
        response.Headers.RetryAfter = new(TimeSpan.FromDays(1));

        Assert.Equal(TimeSpan.FromHours(1), RetryAfterHeader.Read(response, Now, TimeSpan.FromHours(1)));
    }
}
