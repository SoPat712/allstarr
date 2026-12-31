using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.Providers;
using allstarr.Models.Domain;
using allstarr.Models.Lyrics;
using allstarr.Providers.Contracts;

namespace allstarr.Tests;

public sealed class LyricsTimingAgreementTests
{
    [Fact]
    public void AVersionTheOtherSourcesContradictComesAfterTheirs()
    {
        var assessed = Assess(("lrcmux", 3000, true), ("lrclib", 0, false), ("spotify", 150, false));

        Assert.Equal("lrclib", assessed.MaxBy(item => item.Assessment)!.SourceId);
        var late = Assert.Single(assessed, item => item.Assessment!.Reasons.Contains("timing_differs"));
        Assert.Equal("lrcmux", late.SourceId);
        Assert.Equal(0.65, late.Assessment!.Score, 6);
        Assert.Equal(late.Assessment, LyricsQuality.WithPickBonus(late.Assessment, 0.02));
        Assert.False(late.Lyrics!.TimingConfirmed);
        Assert.True(assessed[1].Lyrics!.TimingConfirmed);
    }

    [Fact]
    public void NobodyIsMarkedDownWithoutAMajority()
    {
        Assert.DoesNotContain(Assess(("lrcmux", 3000, true), ("lrclib", 0, false)), Marked);
        Assert.DoesNotContain(Assess(("lrcmux", 3000, true), ("neteaselyrics", 3000, true), ("lrclib", 0, false), ("spotify", 0, false)), Marked);
        Assert.DoesNotContain(Assess(("lrcmux", 600, true), ("lrclib", 0, false), ("spotify", 0, false)), Marked);

        static bool Marked(ProtocolLyricsCandidate item) => item.Assessment!.Reasons.Contains("timing_differs");
    }

    [Fact]
    public void ASourcesLyricsAreJudgedBesideWhatTheOthersSentForTheSong()
    {
        var sent = new Dictionary<string, LyricsInfo?>
        {
            ["lrcred"] = Sung("lrcred", 0, true, backing: true),
            ["lrcmux"] = Sung("lrcmux", 0, true),
            ["lrclib"] = Sung("lrclib", 0, false),
            ["qqlyrics"] = Sung("qqlyrics", 2500, true),
            ["genius"] = null
        };

        var quality = ProviderCoverageRunner.CompareLyrics(sent, 120);

        Assert.Equal([("lrclib", 0.6), ("lrcmux", 0.9), ("lrcred", 1.0), ("qqlyrics", 0.55)],
            quality.OrderBy(item => item.Key, StringComparer.Ordinal).Select(item => (item.Key, item.Value)));
    }

    private static IReadOnlyList<ProtocolLyricsCandidate> Assess(params (string Source, int Late, bool Words)[] versions) =>
        ProtocolLyricsResolver.Assess(versions.Select(version => new ProtocolLyricsCandidate(version.Source,
            Sung(version.Source, version.Late, version.Words))), new Song { Duration = 120 });

    internal static LyricsInfo Sung(string source, int late, bool words, bool backing = false)
    {
        var lines = Enumerable.Range(0, 10).Select(index =>
        {
            var start = TimeSpan.FromMilliseconds(10_000 + index * 10_000 + late);
            return new ProviderLyricsTimedLine($"Invented line {(char)('a' + index)}", start, TimeSpan.FromSeconds(2),
                words ? [new("Invented ", start), new($"line {(char)('a' + index)}", start + TimeSpan.FromSeconds(1))] : null,
                isBackground: backing && index == 9 ? true : null);
        }).ToArray();
        return new() { Source = source, SyncedLyrics = "[00:10]Invented line a", TimedLines = lines };
    }
}
