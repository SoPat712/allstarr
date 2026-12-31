using allstarr.Core.Playback;

namespace allstarr.Tests;

public sealed class Mp4BoxHeaderTests
{
    [Theory]
    [InlineData("000000086D6F6F76", 8, 8)]
    [InlineData("FFFFFFFF6D646174", 4294967295, 8)]
    [InlineData("000000016D6461740000000000000010", 16, 16)]
    [InlineData("000000016D6461747FFFFFFFFFFFFFFF", long.MaxValue, 16)]
    public void ReadsShortAndLongSizesEvenPastTheBytesGiven(string box, long expectedSize, int expectedHeader)
    {
        Assert.True(Mp4BoxHeader.TryRead(Convert.FromHexString(box), out var size, out var header));
        Assert.Equal((expectedSize, expectedHeader), (size, header));
    }

    [Fact]
    public void ZeroMeansTheBoxRunsToTheEnd()
    {
        Assert.True(Mp4BoxHeader.TryRead(Convert.FromHexString("000000006D646174"), out var size, out var header));
        Assert.Equal((0, 8), (size, header));
    }

    [Theory]
    [InlineData("")]
    [InlineData("000000086D6F6F")]
    [InlineData("000000076D6F6F76")]
    [InlineData("000000016D64617400000000000000")]
    [InlineData("000000016D6461740000000000000000")]
    [InlineData("000000016D646174000000000000000F")]
    [InlineData("000000016D6461748000000000000000")]
    [InlineData("000000016D646174FFFFFFFFFFFFFFFF")]
    public void RefusesCutOffHeadersAndImpossibleSizes(string box) =>
        Assert.False(Mp4BoxHeader.TryRead(Convert.FromHexString(box), out _, out _));
}
