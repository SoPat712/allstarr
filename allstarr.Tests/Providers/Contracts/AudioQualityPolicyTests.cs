using allstarr.Core.Playback;
using allstarr.Core.Capabilities;
using Microsoft.AspNetCore.Http;

namespace allstarr.Tests;

public sealed class AudioQualityPolicyTests
{
    [Theory]
    [InlineData("DataSaver", ProviderAudioQuality.DataSaver)]
    [InlineData("High", ProviderAudioQuality.Lossy)]
    [InlineData("CdLossless", ProviderAudioQuality.Lossless)]
    [InlineData("HiResLossless", ProviderAudioQuality.HighResolution)]
    [InlineData("BestAvailable", ProviderAudioQuality.HighResolution)]
    public void RequestedQuality_MapsEverySharedStep(
        string step,
        ProviderAudioQuality expected) =>
        Assert.Equal(expected, AudioQualityPolicy.RequestedQuality(step));

    [Theory]
    [InlineData("128", ProviderAudioQuality.DataSaver)]
    [InlineData("191", ProviderAudioQuality.DataSaver)]
    [InlineData("192", ProviderAudioQuality.Lossy)]
    [InlineData("320", ProviderAudioQuality.Lossy)]
    [InlineData("0", ProviderAudioQuality.Any)]
    [InlineData(null, ProviderAudioQuality.Any)]
    public void SubsonicBandwidthCap_CanOnlyLowerPlaybackQuality(
        string? maxBitRate, ProviderAudioQuality expected) =>
        Assert.Equal(expected, StreamQualityHelper.FromSubsonicMaxBitRate(maxBitRate));

    [Theory]
    [InlineData("AudioCodec", "aac")]
    [InlineData("AudioCodec", "flac,aac")]
    [InlineData("TranscodingContainer", "m4a")]
    public void JellyfinLossyRequest_OutranksBroadDeviceBandwidth(
        string key,
        string value)
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = QueryString.Create(
            new KeyValuePair<string, string?>[]
            {
                new("MaxStreamingBitrate", "140000000"),
                new(key, value)
            });

        Assert.Equal(StreamQuality.High,
            StreamQualityHelper.ParseFromQueryString(context.Request.Query));
    }
}
