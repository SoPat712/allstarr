// Adapted from V1ck3s/octo-fiesta (octo-fiesta/Services/Common/TidalDashManifestParser.cs and
// Mp4DurationPatcher.cs), revision 7d7bd1a01a62538f752f1bb28cc64bf62f96b586, licensed under GPL-3.0.
using System.Buffers.Binary;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace allstarr.Core.Providers.Tidal;

/// <summary>
/// A Tidal DASH manifest flattened to its segment addresses. Hi-res FLAC arrives as fragmented MP4: the
/// initialization segment followed by every media segment forms one playable file.
/// </summary>
public sealed record TidalDashManifest(string? Codecs, string? MimeType, IReadOnlyList<string> Urls, double? DurationSeconds)
{
    public const int MaximumSegments = 4000;

    public static TidalDashManifest Parse(string xml)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024 };
        using var reader = XmlReader.Create(new StringReader(xml), settings);
        var root = XDocument.Load(reader).Root ?? throw new FormatException("The DASH manifest is empty.");
        var ns = root.GetDefaultNamespace();
        var adaptation = root.Descendants(ns + "AdaptationSet").FirstOrDefault();
        var representation = root.Descendants(ns + "Representation").FirstOrDefault()
                             ?? throw new FormatException("The DASH manifest has no representation.");
        var codecs = representation.Attribute("codecs")?.Value;
        var mime = adaptation?.Attribute("mimeType")?.Value ?? representation.Attribute("mimeType")?.Value;
        var duration = Duration(root, representation, ns);
        var template = representation.Element(ns + "SegmentTemplate") ?? adaptation?.Element(ns + "SegmentTemplate");
        IReadOnlyList<string> urls;
        if (template != null) urls = FromTemplate(template, ns, root);
        else if (representation.Element(ns + "SegmentList") is { } list) urls = FromList(list, ns);
        else if (representation.Element(ns + "BaseURL")?.Value is { Length: > 0 } baseUrl) urls = [baseUrl.Trim()];
        else throw new FormatException("The DASH manifest has no segments.");
        if (urls.Count is 0 or > MaximumSegments) throw new FormatException("The DASH manifest has an unusable segment count.");
        return new(codecs, mime, urls, duration);
    }

    /// <summary>Sample-accurate SegmentTimeline sum, falling back to the presentation duration.</summary>
    private static double? Duration(XElement root, XElement representation, XNamespace ns)
    {
        var template = representation.Element(ns + "SegmentTemplate");
        if (template?.Element(ns + "SegmentTimeline") is { } timeline && Integer(template, "timescale", 0) is var scale and > 0)
        {
            long units = 0;
            foreach (var segment in timeline.Elements(ns + "S"))
                units += Integer(segment, "d", 0) * (Integer(segment, "r", 0) + 1);
            if (units > 0) return (double)units / scale;
        }
        var presentation = IsoSeconds(root.Attribute("mediaPresentationDuration")?.Value);
        return presentation > 0 ? presentation : null;
    }

    private static List<string> FromTemplate(XElement template, XNamespace ns, XElement root)
    {
        var initialization = template.Attribute("initialization")?.Value ?? throw new FormatException("The DASH template has no initialization.");
        var media = template.Attribute("media")?.Value ?? throw new FormatException("The DASH template has no media.");
        var number = Integer(template, "startNumber", 1);
        var urls = new List<string> { initialization };
        if (template.Element(ns + "SegmentTimeline") is { } timeline)
        {
            foreach (var segment in timeline.Elements(ns + "S"))
            {
                var repeat = Integer(segment, "r", 0) + 1;
                if (repeat < 1 || urls.Count + repeat > MaximumSegments + 1) throw new FormatException("The DASH timeline is unbounded.");
                for (var index = 0; index < repeat; index++) urls.Add(Fill(media, number++));
            }
            return urls;
        }
        var duration = Integer(template, "duration", 0);
        var scale = Integer(template, "timescale", 1);
        var total = IsoSeconds(root.Attribute("mediaPresentationDuration")?.Value);
        if (duration <= 0 || scale <= 0 || total <= 0) return urls;
        var count = (long)Math.Ceiling(total / ((double)duration / scale));
        if (count > MaximumSegments) throw new FormatException("The DASH template is unbounded.");
        for (var index = 0; index < count; index++) urls.Add(Fill(media, number + index));
        return urls;
    }

    private static List<string> FromList(XElement list, XNamespace ns)
    {
        var urls = new List<string>();
        if (list.Element(ns + "Initialization")?.Attribute("sourceURL")?.Value is { Length: > 0 } initialization) urls.Add(initialization);
        urls.AddRange(list.Elements(ns + "SegmentURL").Select(item => item.Attribute("media")?.Value).OfType<string>().Where(item => item.Length > 0));
        return urls;
    }

    private static string Fill(string template, long number)
    {
        var result = template.Replace("$Number$", number.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        var start = result.IndexOf("$Number%", StringComparison.Ordinal);
        if (start < 0) return result;
        var end = result.IndexOf("d$", start + 8, StringComparison.Ordinal);
        if (end < 0 || !int.TryParse(result[(start + 8)..end].TrimStart('0'), NumberStyles.None, CultureInfo.InvariantCulture, out var width) || width > 20)
            return result;
        return result[..start] + number.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0') + result[(end + 2)..];
    }

    private static long Integer(XElement element, string name, long fallback) =>
        long.TryParse(element.Attribute(name)?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;

    // ISO-8601 durations such as PT4M22.347S.
    private static double IsoSeconds(string? value)
    {
        if (string.IsNullOrEmpty(value) || value[0] != 'P') return 0;
        var time = value.IndexOf('T');
        if (time < 0) return 0;
        double seconds = 0;
        var number = "";
        foreach (var character in value[(time + 1)..])
        {
            if (char.IsAsciiDigit(character) || character is '.' or ',') { number += character == ',' ? '.' : character; continue; }
            if (number.Length == 0 || !double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var part)) { number = ""; continue; }
            seconds += character switch { 'H' => part * 3600, 'M' => part * 60, 'S' => part, _ => 0 };
            number = "";
        }
        return seconds;
    }
}

/// <summary>
/// Fills the zero movie, track and media durations of a fragmented MP4 initialization segment with the known
/// length, so players that read only the header show the real length. Only fixed-size fields change.
/// </summary>
public static class TidalMp4Duration
{
    public static bool Patch(byte[] buffer, double seconds)
    {
        if (seconds <= 0 || !double.IsFinite(seconds) || !Find(buffer, 0, buffer.Length, "moov"u8, out var moov)) return false;
        var patched = false;
        uint movieScale = 0;
        if (Find(buffer, moov.Content, moov.End, "mvhd"u8, out var mvhd))
        {
            movieScale = Scale(buffer, mvhd);
            patched |= PatchVersioned(buffer, mvhd, seconds);
        }
        for (var offset = moov.Content; Find(buffer, offset, moov.End, "trak"u8, out var trak); offset = trak.End)
        {
            if (movieScale > 0 && Find(buffer, trak.Content, trak.End, "tkhd"u8, out var tkhd)) patched |= PatchTrack(buffer, tkhd, seconds, movieScale);
            if (Find(buffer, trak.Content, trak.End, "mdia"u8, out var mdia) && Find(buffer, mdia.Content, mdia.End, "mdhd"u8, out var mdhd))
                patched |= PatchVersioned(buffer, mdhd, seconds);
        }
        return patched;
    }

    private readonly record struct Box(int Offset, int Header, int Size)
    {
        public int Content => Offset + Header;
        public int End => Offset + Size;
    }

    private static bool Find(byte[] buffer, int start, int end, ReadOnlySpan<byte> type, out Box box)
    {
        box = default;
        for (var offset = start; offset + 8 <= end;)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(offset, 4));
            var header = 8;
            if (size == 1)
            {
                if (offset + 16 > end) return false;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(buffer.AsSpan(offset + 8, 8));
                header = 16;
            }
            else if (size == 0) size = end - offset;
            if (size < header || offset + size > end) return false;
            if (buffer.AsSpan(offset + 4, 4).SequenceEqual(type))
            {
                box = new(offset, header, (int)size);
                return true;
            }
            offset += (int)size;
        }
        return false;
    }

    // mvhd and mdhd after version and flags: v0 creation(4) modification(4) timescale(4) duration(4);
    // v1 creation(8) modification(8) timescale(4) duration(8).
    private static uint Scale(byte[] buffer, Box box)
    {
        var at = box.Content + (buffer[box.Content] == 1 ? 20 : 12);
        return at + 4 <= box.End ? BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(at, 4)) : 0;
    }

    private static bool PatchVersioned(byte[] buffer, Box box, double seconds)
    {
        var version = buffer[box.Content];
        var scale = Scale(buffer, box);
        if (scale == 0) return false;
        var units = Math.Round(seconds * scale);
        if (version == 1)
        {
            if (box.Content + 32 > box.End) return false;
            BinaryPrimitives.WriteUInt64BigEndian(buffer.AsSpan(box.Content + 24, 8), (ulong)units);
        }
        else
        {
            if (box.Content + 20 > box.End || units > uint.MaxValue) return false;
            BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(box.Content + 16, 4), (uint)units);
        }
        return true;
    }

    // tkhd after version and flags: v0 creation(4) modification(4) track(4) reserved(4) duration(4);
    // v1 creation(8) modification(8) track(4) reserved(4) duration(8).
    private static bool PatchTrack(byte[] buffer, Box box, double seconds, uint movieScale)
    {
        var units = Math.Round(seconds * movieScale);
        if (buffer[box.Content] == 1)
        {
            if (box.Content + 36 > box.End) return false;
            BinaryPrimitives.WriteUInt64BigEndian(buffer.AsSpan(box.Content + 28, 8), (ulong)units);
        }
        else
        {
            if (box.Content + 24 > box.End || units > uint.MaxValue) return false;
            BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(box.Content + 20, 4), (uint)units);
        }
        return true;
    }
}
