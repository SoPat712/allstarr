using allstarr.Core.Artwork;
using Microsoft.AspNetCore.Http;

namespace allstarr.Tests;

public class ImageConditionalRequestHelperTests
{
    [Fact]
    public void ComputeStrongETag_SamePayload_ReturnsStableQuotedHash()
    {
        var payload = new byte[] { 1, 2, 3, 4 };

        var first = ImageConditionalRequestHelper.ComputeStrongETag(payload);
        var second = ImageConditionalRequestHelper.ComputeStrongETag(payload);

        Assert.Equal(first, second);
        Assert.StartsWith("\"", first);
        Assert.EndsWith("\"", first);
    }

    [Theory]
    [InlineData("\"ABC123\"", true)]
    [InlineData("\"stale\", \"ABC123\"", true)]
    [InlineData("*", true)]
    [InlineData("\"XYZ789\"", false)]
    public void MatchesIfNoneMatch_ComparesEveryListedValue(string sent, bool matches) =>
        Assert.Equal(matches, ImageConditionalRequestHelper.MatchesIfNoneMatch(
            new HeaderDictionary { ["If-None-Match"] = sent }, "\"ABC123\""));
}
