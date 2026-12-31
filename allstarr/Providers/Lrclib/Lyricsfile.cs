using allstarr.Providers.Contracts;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace allstarr.Providers.Lrclib;

/// <summary>Reads word times from a Lyricsfile, LRCLIB's own YAML format (https://lrclib.net/lyricsfile).</summary>
internal static class Lyricsfile
{
    private static readonly IDeserializer _yaml = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    /// <summary>The lines with their words, or null when the file can't be read; its line times still work then.</summary>
    internal static IReadOnlyList<ProviderLyricsTimedLine>? ReadLines(string yaml)
    {
        try
        {
            return _yaml.Deserialize<Document?>(yaml)?.Lines?
                .Where(line => line.StartMs != null && !string.IsNullOrWhiteSpace(line.Text))
                .Select(line => new ProviderLyricsTimedLine(line.Text!, Time(line.StartMs!.Value), Length(line.StartMs.Value, line.EndMs),
                    line.Words?.Select(word => new ProviderLyricsTimedSegment(word.Text ?? "", Time(word.StartMs), Length(word.StartMs, word.EndMs))).ToArray()))
                .ToArray();
        }
        catch (Exception error) when (error is YamlException or ArgumentException) { return null; }
    }

    private static TimeSpan Time(long milliseconds) => TimeSpan.FromMilliseconds(milliseconds);
    private static TimeSpan? Length(long start, long? end) => end > start ? Time(end.Value - start) : null;

    private sealed class Document
    {
        public List<Line>? Lines { get; set; }
    }

    private sealed class Line
    {
        public string? Text { get; set; }
        public long? StartMs { get; set; }
        public long? EndMs { get; set; }
        public List<Word>? Words { get; set; }
    }

    private sealed class Word
    {
        public string? Text { get; set; }
        public long StartMs { get; set; }
        public long? EndMs { get; set; }
    }
}
