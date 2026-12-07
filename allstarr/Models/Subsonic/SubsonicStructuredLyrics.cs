namespace allstarr.Models.Subsonic;

/// <summary>One word or syllable of a line: its time and its inclusive UTF-8 byte range in the line text (OpenSubsonic songLyrics 2).</summary>
public sealed record SubsonicLyricCue(long StartMilliseconds, long? EndMilliseconds, int ByteStart, int ByteEnd, string Text);

public sealed record SubsonicLyricLine(long StartMilliseconds, string Text, IReadOnlyList<SubsonicLyricCue>? Cues = null);

public sealed record SubsonicStructuredLyrics(
    string DisplayArtist,
    string DisplayTitle,
    string Language,
    long OffsetMilliseconds,
    bool Synced,
    IReadOnlyList<SubsonicLyricLine> Lines);
