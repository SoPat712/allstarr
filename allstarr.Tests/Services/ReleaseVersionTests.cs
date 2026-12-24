using allstarr.Core.Operations;

namespace allstarr.Tests;

public sealed class ReleaseVersionTests
{
    [Fact]
    public void PreReleasesCountUpAndComeBeforeTheFinishedVersion()
    {
        string[] ordered =
        [
            "2.0.5", "3.0.0-alpha", "3.0.0-alpha.1", "3.0.0-beta.2", "3.0.0-beta.9", "3.0.0-beta.10", "3.0.0-rc.1",
            "3.0.0-rc.2", "3.0.0", "3.0.1-beta.1", "3.0.1", "3.0.10", "3.1.0", "10.0.0"
        ];

        for (var left = 0; left < ordered.Length; left++)
            for (var right = 0; right < ordered.Length; right++)
                Assert.Equal(left > right, ReleaseVersion.IsNewer(ordered[left], ordered[right]));
        Assert.Equal(ordered, ordered.Reverse().Select(ReleaseVersion.Parse).Order().Select(item => item!.Text));
    }

    [Theory]
    [InlineData("v3.0.0-beta.10", "3.0.0-beta.10", true)]
    [InlineData(" V3.0.0 ", "3.0.0", false)]
    [InlineData("3.0.0+build.5", "3.0.0", false)]
    [InlineData("3.0", "3.0", false)]
    public void ATagNamesItsVersion(string tag, string text, bool preRelease)
    {
        var version = ReleaseVersion.Parse(tag);
        Assert.Equal((text, preRelease), (version!.Text, version.IsPreRelease));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("v")]
    [InlineData("3")]
    [InlineData("latest")]
    [InlineData("nightly-3.0.0")]
    [InlineData("3..0")]
    [InlineData("3.0.0-")]
    [InlineData("3.0.0-beta..1")]
    [InlineData("3.0.0-<b>")]
    [InlineData("99999999999.0.0")]
    public void AnythingElseIsNoVersionAndNeverNewer(string? value)
    {
        Assert.Null(ReleaseVersion.Parse(value));
        Assert.False(ReleaseVersion.IsNewer(value, "1.0.0"));
        Assert.False(ReleaseVersion.IsNewer("1.0.0", value));
    }

    [Fact]
    public void TheRunningVersionIsOne() => Assert.Equal(AppVersion.Version, ReleaseVersion.Parse(AppVersion.Version)?.Text);
}
