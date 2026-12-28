namespace allstarr.Models.Subsonic;

/// <summary>One word or syllable of a line: its time and its inclusive UTF-8 byte range in the line text (OpenSubsonic songLyrics 2).</summary>
public sealed record SubsonicLyricCue(long StartMilliseconds, long? EndMilliseconds, int ByteStart, int ByteEnd, string Text);

/// <summary>
/// A line of a song. <paramref name="Vocals"/> has what each voice sings of it, with its own words, when that isn't
/// simply the whole line sung by one of them.
/// </summary>
public sealed record SubsonicLyricLine(long StartMilliseconds, string Text, IReadOnlyList<SubsonicLyricCue>? Cues = null,
    string? AgentId = null, IReadOnlyList<SubsonicLyricLine>? Vocals = null);

/// <summary>Who sings: <c>main</c>, another <c>voice</c>, or <c>bg</c> for the background (OpenSubsonic songLyrics 2).</summary>
public sealed record SubsonicLyricAgent(string Id, string Role, string? Name = null);

public sealed record SubsonicStructuredLyrics(
    string DisplayArtist,
    string DisplayTitle,
    string Language,
    long OffsetMilliseconds,
    bool Synced,
    IReadOnlyList<SubsonicLyricLine> Lines,
    IReadOnlyList<SubsonicLyricAgent>? Agents = null);
