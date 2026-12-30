using allstarr.Providers.Contracts;
using allstarr.Core.Protocols.Subsonic;
using allstarr.Models.Domain;
using allstarr.Models.Lyrics;
using allstarr.Models.Subsonic;

namespace allstarr.Tests;

public sealed class SubsonicLyricsProtocolAdapterTests
{
    private static readonly Song Song = new()
    {
        Artist = "Fixture Artist",
        Title = "Fixture Title"
    };

    [Fact]
    public void StructuredMapper_ParsesRepeatedTimestampsFractionsAndStableOrder()
    {
        var lyrics = new LyricsInfo
        {
            SyncedLyrics = "[00:02.5]second\n[00:01.25][00:03.125]shared"
        };

        var result = SubsonicStructuredLyricsMapper.Map(Song, lyrics);

        Assert.NotNull(result);
        Assert.True(result.Synced);
        Assert.Collection(
            result.Lines,
            line => Assert.Equal((1_250L, "shared"), (line.StartMilliseconds, line.Text)),
            line => Assert.Equal((2_500L, "second"), (line.StartMilliseconds, line.Text)),
            line => Assert.Equal((3_125L, "shared"), (line.StartMilliseconds, line.Text)));
    }

    [Fact]
    public void StructuredMapper_UsesPlainLyricsWithoutInventingTimestamps()
    {
        var lyrics = new LyricsInfo { PlainLyrics = "first\r\nsecond" };

        var result = SubsonicStructuredLyricsMapper.Map(Song, lyrics);

        Assert.NotNull(result);
        Assert.False(result.Synced);
        Assert.All(result.Lines, line => Assert.Equal(0, line.StartMilliseconds));
        Assert.Equal(["first", "second"], result.Lines.Select(line => line.Text));
    }

    // Some sources give each voice its own part, others mark the background words among a line's words.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StructuredMapper_GivesEachVoiceItsOwnWordsAndSaysWhoSings(bool ownParts)
    {
        ProviderLyricsTimedSegment[] lead = [Word("first ", 1_000, 500), Word("words ", 1_500, 1_000)], background = [Word("(oh ", 2_000, 250, true), Word("yes)", 2_250, 750, true)];
        ProviderLyricsTimedLine[] parts =
        [
            new("(oh yes)", TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1), background, true, "v1"),
            new("first words", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), lead, voice: "v1")
        ];
        var result = SubsonicStructuredLyricsMapper.Map(Song, new LyricsInfo
        {
            SyncedLyrics = "[00:01.000]first words (oh yes)\n[00:05.000]next line",
            TimedLines =
            [
                new("first words (oh yes)", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), [.. lead, .. background], voice: "v1", vocalParts: ownParts ? parts : null),
                new("next line", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), [Word("next ", 5_000, 500), Word("line", 5_500, 500)], voice: "v2", singer: "Second Singer")
            ]
        })!;

        Assert.Equal(["first words (oh yes)", "next line"], result.Lines.Select(line => line.Text));
        Assert.Equal([new SubsonicLyricAgent("v1", "main"), new SubsonicLyricAgent("v2", "voice", "Second Singer"), new SubsonicLyricAgent("v1-bg", "bg")], result.Agents!);
        Assert.Equal([("v1", "first words", 1_000L), ("v1-bg", "(oh yes)", 2_000L)],
            result.Lines[0].Vocals!.Select(vocal => (vocal.AgentId!, vocal.Text, vocal.StartMilliseconds)));
        Assert.Equal([new SubsonicLyricCue(2_000, 2_250, 0, 3, "(oh "), new SubsonicLyricCue(2_250, 3_000, 4, 7, "yes)")], result.Lines[0].Vocals![1].Cues!);
        Assert.Equal("v2", result.Lines[1].AgentId);
    }

    [Fact]
    public void StructuredMapper_FillsAMissingWordEndAndKeepsWordsFromOverlapping()
    {
        var result = SubsonicStructuredLyricsMapper.Map(Song, new LyricsInfo
        {
            SyncedLyrics = "[00:01.000]first words\n[00:03.000]next",
            TimedLines =
            [
                new("first words", TimeSpan.FromSeconds(1), segments: [Word("first ", 1_000, 600), Word("words", 1_400, null)]),
                new("next", TimeSpan.FromSeconds(3), segments: [Word("next", 3_000, 500)])
            ]
        })!;

        Assert.Equal([1_400L, 3_000L], result.Lines[0].Cues!.Select(cue => cue.EndMilliseconds!.Value));
        Assert.Null(result.Agents);
    }

    [Fact]
    public void StructuredMapper_LeavesTheLastWordOpenWhenTheSourceTimesNoEnds()
    {
        var result = SubsonicStructuredLyricsMapper.Map(Song, new LyricsInfo { SyncedLyrics = "[00:01.00]<00:01.00>first <00:01.40>words\n[00:03.00]next" })!;
        Assert.Null(result.Lines[0].Cues![^1].EndMilliseconds);
    }

    private static ProviderLyricsTimedSegment Word(string text, int start, int? duration, bool? background = null) =>
        new(text, TimeSpan.FromMilliseconds(start), duration is { } length ? TimeSpan.FromMilliseconds(length) : null, background);

    [Fact]
    public void StructuredMapper_FallsBackToPlainWhenSyncedDocumentHasNoTimedLines()
    {
        var lyrics = new LyricsInfo
        {
            SyncedLyrics = "[ar:Fixture Artist]",
            PlainLyrics = "plain fallback"
        };

        var result = SubsonicStructuredLyricsMapper.Map(Song, lyrics);

        Assert.NotNull(result);
        Assert.False(result.Synced);
        Assert.Equal("plain fallback", Assert.Single(result.Lines).Text);
    }
}
