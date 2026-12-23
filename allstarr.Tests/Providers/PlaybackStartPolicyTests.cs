using allstarr.Core.Capabilities;
using allstarr.Core.Health;
using allstarr.Core.Music;
using allstarr.Core.Providers.Qobuz;

namespace allstarr.Tests;

public sealed class PlaybackStartPolicyTests
{
    private static readonly ProviderMediaFormat Cd = new("audio/flac", "flac", "flac", sampleRate: 44100, bitDepth: 16);
    private static readonly ProviderMediaFormat High = new("audio/flac", "flac", "flac", sampleRate: 96000, bitDepth: 24);
    private static readonly ProviderMediaFormat Mp3 = new("audio/mpeg", "mp3", "mp3", bitrate: 320000);

    [Theory]
    [InlineData("FLAC_24_HIGH", 192000)]
    [InlineData("FLAC_24_LOW", 96000)]
    public void ConfiguredLosslessTiersRetainTheirDeclaredSampleRate(string configured, int rate)
    {
        using var http = new HttpClient();
        var source = new QobuzStreamingCapabilityAdapter(http, null!, null!, configured);
        Assert.Equal(rate, source.PreferredFormat(ProviderAudioQuality.Any)!.SampleRate);
        Assert.Equal(48000, ProviderDeclaredAudio.Parse("alac-24-48")!.SampleRate);
    }

    [Theory]
    [InlineData("MP3_128", "mp3", 128000, null)]
    [InlineData("AAC 256 kbps", "aac", 256000, null)]
    [InlineData("FLAC lossless", "flac", null, 16)]
    [InlineData("alac-24-96", "alac", null, 24)]
    [InlineData("best Best Audio Opus/M4A audio direct from the service", "opus", null, null)]
    [InlineData("AAC, original quality", "aac", null, null)]
    public void DeclaredFormatsSupplyUnprobedRankingFacts(string declaration, string codec, int? bitrate, int? depth)
    {
        var media = ProviderDeclaredAudio.Parse(declaration);
        Assert.Equal(codec, media!.Codec);
        Assert.Equal(bitrate, media.Bitrate);
        Assert.Equal(depth, media.BitDepth);
    }

    [Fact]
    public void DeclaredKindsDistinguishOpaqueLosslessOptionsAndExcludeSpatialAudio()
    {
        Assert.Equal("flac", ProviderDeclaredAudio.Parse("best", "lossless")!.Codec);
        Assert.Null(ProviderDeclaredAudio.Parse("lossless spatial", "spatial"));
        Assert.Null(ProviderDeclaredAudio.Parse("best Best Audio"));
        Assert.Equal("aac", ProviderDeclaredAudio.Parse("AAC 256; lossless unavailable", "lossy")!.Codec);
    }

    [Theory]
    [InlineData("Balanced", 0)]
    [InlineData("BestQuality", 0)]
    [InlineData("FastStart", 0)]
    public void ABetterFormatAtTheCachedSourceRemainsEligible(string mode, int expected) =>
        Assert.Equal(expected, PlaybackStartPolicy.Order(mode,
        [
            new(0, new("audio/mpeg", "mp3", "mp3", 128000), TimeSpan.FromSeconds(2), IsCached: true, AvailableMedia: High),
            new(1, Cd, TimeSpan.FromSeconds(5))
        ])[0]);

    [Theory]
    [InlineData("Balanced")]
    [InlineData("BestQuality")]
    public void LimitedLossySourceStaysBehindABetterDownloadSource(string mode) =>
        Assert.Equal(1, PlaybackStartPolicy.Order(mode,
        [
            new(0, new("audio/mpeg", "mp3", "mp3", 128000, 44100), TimeSpan.FromMilliseconds(1)),
            new(1, new("audio/mp4", "m4a", "aac", 256000, 44100), TimeSpan.FromSeconds(5))
        ])[0]);

    [Fact]
    public void FastStartUsesMeasuredSpeedForReliableLowBitrateAudio() =>
        Assert.Equal([0, 1], PlaybackStartPolicy.Order("FastStart",
        [
            new(0, new("audio/mpeg", "mp3", "mp3", 128000), TimeSpan.FromMilliseconds(120)),
            new(1, Cd, TimeSpan.FromSeconds(4))
        ]));

    [Fact]
    public void LimitedLossySourceRemainsTheLastFallback() =>
        Assert.Equal([0, 2, 1], PlaybackStartPolicy.Order("Balanced",
        [
            new(0, Cd, TimeSpan.FromMilliseconds(10)),
            new(1, new("audio/mpeg", "mp3", "mp3", 128000), TimeSpan.FromMilliseconds(1)),
            new(2, Mp3, TimeSpan.FromSeconds(1))
        ]));

    [Theory]
    [InlineData("Balanced", false)]
    [InlineData("BestQuality", false)]
    [InlineData("FastStart", true)]
    public void LowerCachedQualityCannotWinWhileTheBetterSourceIsStillStarting(string mode, bool expected)
    {
        var low = new ProviderMediaFormat("audio/mpeg", "mp3", "mp3", 128000);
        Assert.Equal(expected, PlaybackStartPolicy.ShouldHedge(mode, Cd, new(1, low, null, IsCached: true)));
        Assert.False(PlaybackStartPolicy.ShouldHedge(mode, Cd, new(1, low, null)));
        Assert.True(PlaybackStartPolicy.ShouldHedge(mode, Cd, new(1, Cd, null, IsCached: true)));
    }

    [Theory]
    [InlineData("Balanced", 1)]
    [InlineData("BestQuality", 1)]
    [InlineData("FastStart", 0)]
    public void LowBitrateCacheDoesNotDisplaceABetterLossySource(string mode, int expected) =>
        Assert.Equal(expected, PlaybackStartPolicy.Order(mode,
        [
            new(0, new("audio/mpeg", "mp3", "mp3", 128000, 44100), null, IsCached: true),
            new(1, new("audio/mp4", "m4a", "aac", 256000, 44100), null)
        ])[0]);

    [Theory]
    [InlineData("Balanced")]
    [InlineData("BestQuality")]
    public void CachedLossySampleRateDoesNotOutrankBitrate(string mode) =>
        Assert.Equal(1, PlaybackStartPolicy.Order(mode,
        [
            new(0, new("audio/mpeg", "mp3", "mp3", 128000, 48000, 16), null, IsCached: true),
            new(1, new("audio/mp4", "m4a", "aac", 256000, 44100), null)
        ])[0]);

    [Theory]
    [InlineData("FastStart")]
    [InlineData("Balanced")]
    [InlineData("BestQuality")]
    public void EqualLossyCacheStartsWithoutWaiting(string mode) =>
        Assert.Equal(0, PlaybackStartPolicy.Order(mode,
        [new(0, Mp3, null, IsCached: true), new(1, Mp3, TimeSpan.FromMilliseconds(10))])[0]);

    [Theory]
    [InlineData("FastStart", 7, 0)]
    [InlineData("Balanced", 7, 2)]
    [InlineData("Balanced", 3, 1)]
    [InlineData("BestQuality", 7, 1)]
    public void ChoosesQualityOnlyWithinTheSelectedStartBudget(string mode, int highSeconds, int expected)
    {
        var ordered = PlaybackStartPolicy.Order(mode,
        [
            new(0, Mp3, TimeSpan.FromMilliseconds(100)),
            new(1, High, TimeSpan.FromSeconds(highSeconds)),
            new(2, Cd, TimeSpan.FromMilliseconds(400))
        ]);
        Assert.Equal(expected, ordered[0]);
        Assert.Equal(3, ordered.Distinct().Count());
    }

    [Theory]
    [InlineData("FastStart")]
    [InlineData("Balanced")]
    [InlineData("BestQuality")]
    public void ReplayUsesAnAlreadyCachedHigherQualityRecording(string mode)
    {
        Assert.Equal(1, PlaybackStartPolicy.Order(mode,
        [
            new(0, Cd, TimeSpan.FromMilliseconds(400)),
            new(1, High, TimeSpan.FromSeconds(12), IsCached: true)
        ])[0]);
    }

    [Theory]
    [InlineData("Balanced", 2400, 600, 1)]
    [InlineData("BestQuality", 2400, 600, 1)]
    [InlineData("Balanced", 600, 2400, 0)]
    [InlineData("Balanced", null, 600, 1)]
    [InlineData("Balanced", 2400, null, 0)]
    [InlineData("Balanced", null, null, 0)]
    public void SourcesOfTheSameQualityStartFromTheOneThatHasBeenStartingSoonest(string mode, int? firstStart, int? secondStart, int expected)
    {
        static TimeSpan? Start(int? milliseconds) => milliseconds is { } value ? TimeSpan.FromMilliseconds(value) : null;
        Assert.Equal(expected, PlaybackStartPolicy.Order(mode, [new(0, Cd, Start(firstStart)), new(1, Cd, Start(secondStart))])[0]);
    }

    [Fact]
    public void AFasterSourceOfLowerQualityDoesNotDisplaceABetterOneThatStartsInTime() =>
        Assert.Equal(0, PlaybackStartPolicy.Order("Balanced",
            [new(0, High, TimeSpan.FromMilliseconds(2400)), new(1, Cd, TimeSpan.FromMilliseconds(600))])[0]);

    [Fact]
    public void MissingMeasurementsPreserveSourcePriorityWithoutInventingLosslessFacts()
    {
        Assert.Equal([0, 1], PlaybackStartPolicy.Order("Balanced", [new(0, null, null), new(1, null, null)]));
        Assert.Equal([0, 1], PlaybackStartPolicy.Order("FastStart",
            [new(0, Mp3, TimeSpan.FromMilliseconds(10)), new(1, Cd, null)]));
        Assert.Equal(TimeSpan.FromSeconds(2), PlaybackStartPolicy.HedgeDelay("Balanced"));
        Assert.Equal(TimeSpan.FromSeconds(2), PlaybackStartPolicy.HedgeDelay("FastStart"));
        Assert.Equal(TimeSpan.FromSeconds(6), PlaybackStartPolicy.HedgeDelay("BestQuality"));
    }

    [Theory]
    [InlineData("Balanced", 10)]
    [InlineData("BestQuality", 10)]
    [InlineData("FastStart", 2)]
    public void KnownLossySourcesCannotRaceASlowerLosslessStart(string mode, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), PlaybackStartPolicy.HedgeDelay(mode, ProviderAudioQuality.Lossless, Mp3));

    // A start that is itself lossy has no lossless copy to wait for, so a lossy source that has the song races it after
    // the usual delay rather than the lossless patience.
    [Theory]
    [InlineData("Balanced", 2)]
    [InlineData("BestQuality", 6)]
    public void LossyStartsAreRacedByLossySourcesAfterTheUsualDelay(string mode, int seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), PlaybackStartPolicy.HedgeDelay(mode, ProviderAudioQuality.Lossless, Mp3, Mp3));
        Assert.Equal(TimeSpan.FromSeconds(10), PlaybackStartPolicy.HedgeDelay(mode, ProviderAudioQuality.Lossless, Mp3, Cd));
    }

    [Fact]
    public void LosslessFallbacksComeBeforeKnownLossySources() =>
        Assert.Equal([2, 1, 0], PlaybackStartPolicy.Order("Balanced",
        [
            new(0, Mp3, TimeSpan.FromMilliseconds(100)),
            new(1, Cd, TimeSpan.FromSeconds(5)),
            new(2, Cd, TimeSpan.FromSeconds(4))
        ]));

    [Theory]
    [InlineData(ProviderAudioQuality.Any, "CdLossless", ProviderAudioQuality.Lossless)]
    [InlineData(ProviderAudioQuality.HighResolution, "CdLossless", ProviderAudioQuality.Lossless)]
    [InlineData(ProviderAudioQuality.Lossy, "CdLossless", ProviderAudioQuality.Lossy)]
    [InlineData(ProviderAudioQuality.Any, "BestAvailable", ProviderAudioQuality.Any)]
    [InlineData(ProviderAudioQuality.HighResolution, "BestAvailable", ProviderAudioQuality.HighResolution)]
    public void TheConfiguredQualityIsACeiling(ProviderAudioQuality requested, string step, ProviderAudioQuality expected) =>
        Assert.Equal(expected, AudioQualityPolicy.Limit(requested, step));

    [Theory]
    [InlineData("CdLossless", null, "CdLossless")]
    [InlineData("CdLossless", "High", "High")]
    [InlineData("CdLossless", "BestAvailable", "CdLossless")]
    public void PersonalLimitsOnlyLowerTheHouseholdLimit(string household, string? personal, string expected) =>
        Assert.Equal(expected, AudioQualityPolicy.Lower(household, personal));

    // Sources in quality and speed order, and what real plays say about each: P proven, W usually fails, ? unknown.
    [Theory]
    [InlineData("WP", "cd cd", "Balanced", "10")]
    [InlineData("WWP", "cd cd cd", "Balanced", "201")]
    [InlineData("WWP", "cd cd mp3", "Balanced", "012")]
    [InlineData("WWP", "cd cd mp3", "FastStart", "201")]
    [InlineData("W?P", "high cd cd", "Balanced", "120")]
    [InlineData("??P", "cd cd cd", "Balanced", "021")]
    [InlineData("??P", "cd cd mp3", "Balanced", "012")]
    [InlineData("P?W", "cd cd cd", "Balanced", "012")]
    [InlineData("WW", "cd cd", "BestQuality", "01")]
    [InlineData("WP", "cd cd", "BestQuality", "10")]
    [InlineData("W?P", "high cd cd", "BestQuality", "012")]
    [InlineData("W", "cd", "Balanced", "0")]
    [InlineData("WP", "unsaid mp3", "Balanced", "10")]
    [InlineData("W?", "unsaid mp3", "Balanced", "10")]
    [InlineData("?P", "unsaid mp3", "Balanced", "01")]
    [InlineData("WWP", "cd unsaid mp3", "Balanced", "021")]
    public void SourcesThatUsuallyFailGoBehindOnesThatDeliver(string trust, string media, string mode, string expected)
    {
        var formats = media.Split(' ').Select(name => name switch { "cd" => Cd, "high" => High, "mp3" => Mp3, _ => null }).ToArray();
        var order = PlaybackStartPolicy.ByTrust(mode, Enumerable.Range(0, trust.Length).ToArray(),
            index => new(index, formats[index], null),
            index => trust[index] switch { 'P' => PlaybackTrust.Proven, 'W' => PlaybackTrust.Weak, _ => PlaybackTrust.Unproven });
        Assert.Equal(expected, string.Concat(order));
    }

    [Theory]
    [InlineData("Balanced", null, null, 4)]
    [InlineData("Balanced", 0.5, 1.0, 4)]
    [InlineData("Balanced", 2.0, 3.0, 6)]
    [InlineData("Balanced", 4.0, 7.0, 10)]
    [InlineData("Balanced", 14.0, 15.0, 2)]
    [InlineData("BestQuality", null, null, 10)]
    [InlineData("BestQuality", 14.0, 15.0, 10)]
    public void ABetterCopyIsWaitedForAsLongAsItUsuallyNeeds(string mode, double? median, double? upper, int expected) =>
        Assert.Equal(TimeSpan.FromSeconds(expected), PlaybackStartPolicy.PatienceFor(mode, median is { } half
            ? new(TimeSpan.FromSeconds(half), Cd) { UpperStart = TimeSpan.FromSeconds(upper!.Value) } : null));

    [Fact]
    public void ASongAlreadySavedIsPlayedFromThereWhateverItsSourceDidLately() =>
        Assert.Equal([0, 1], PlaybackStartPolicy.ByTrust("Balanced", [0, 1],
            index => new(index, Cd, null, IsCached: index == 0), index => index == 0 ? PlaybackTrust.Weak : PlaybackTrust.Proven));
}
