using allstarr.Services.Admin;

namespace allstarr.Tests;

public sealed class AdminHelperServiceTests
{
    [Theory]
    [InlineData(null, 0, "(not set)")]
    [InlineData("", 8, "(not set)")]
    [InlineData("short", 0, "***")]
    [InlineData("a-long-example-secret", 0, "***")]
    [InlineData("eight888", 8, "***")]
    [InlineData("a-long-example-secret", 8, "***e-secret")]
    public void AMaskedSecretShowsOnlyTheCharactersAskedFor(string? secret, int showLast, string expected) =>
        Assert.Equal(expected, AdminHelperService.MaskValue(secret, showLast));
}
