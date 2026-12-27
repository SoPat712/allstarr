using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TagLib;
using AppleTag = TagLib.Mpeg4.AppleTag;
using Id3Tag = TagLib.Id3v2.Tag;
using XiphTag = TagLib.Ogg.XiphComment;

namespace allstarr.Core.Enrichment;

/// <summary>
/// The tags of another version of a library song that takes the song's place in its album. It keeps everything that
/// describes the album and the song's place in it, and nothing that describes the recording it replaces.
/// </summary>
internal static class SongReplacementTags
{
    private const string AppleNames = "com.apple.iTunes";
    private static readonly string[] RecordingKeys =
        ["isrc", "lyrics", "wordlyrics", "musicbrainz_recordingid", "advisory", "REPLAYGAIN_TRACK_GAIN", "REPLAYGAIN_TRACK_PEAK"];

    /// <summary>
    /// Gives the new file the original's tags, with <paramref name="recording"/> for what belongs to the new recording.
    /// The original is only read, and writing again gives the same file.
    /// </summary>
    public static void Write(string originalPath, string newPath, IReadOnlyDictionary<string, string> recording, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var original = TagLib.File.Create(originalPath);
        using var target = TagLib.File.Create(newPath);
        Fill(original, target, recording);
        cancellationToken.ThrowIfCancellationRequested();
        target.Save();
    }

    /// <summary>Whether the new file already holds what <see cref="Write"/> would give it.</summary>
    public static bool Matches(string originalPath, string newPath, IReadOnlyDictionary<string, string> recording)
    {
        using var original = TagLib.File.Create(originalPath);
        using var expected = TagLib.File.Create(newPath);
        using var actual = TagLib.File.Create(newPath);
        Fill(original, expected, recording);
        // What was filled in is compared as it would be read back, since saving rewrites some values.
        Tag asSaved = Native(expected) switch
        {
            XiphTag xiph => new XiphTag(xiph.Render(false)),
            Id3Tag id3 => new Id3Tag(id3.Render()),
            var other => other
        };
        return Contents(expected, asSaved).SequenceEqual(Contents(actual, Native(actual)), StringComparer.Ordinal);
    }

    /// <summary>What a file says about its own recording, under the keys <see cref="TagLibManagedTagFileMutator"/> writes.</summary>
    internal static IReadOnlyDictionary<string, string> ReadRecording(string path)
    {
        using var file = TagLib.File.Create(path, ReadStyle.PictureLazy);
        var values = RecordingKeys.ToDictionary(key => key, key => TagLibManagedTagFileMutator.ReadTag(file.Tag, key), StringComparer.Ordinal);
        // Some taggers keep a FLAC file's lyrics here, where the tag library doesn't look.
        if (values["lyrics"].Length == 0 && Native(file) is XiphTag xiph) values["lyrics"] = xiph.GetFirstField("UNSYNCEDLYRICS") ?? "";
        return values.Where(pair => pair.Value.Length > 0 && (!pair.Key.StartsWith("REPLAYGAIN_", StringComparison.Ordinal) ||
                TagLibManagedTagFileMutator.TryReplayGain(pair.Value, pair.Key.EndsWith("_GAIN", StringComparison.Ordinal), out _)))
            .ToDictionary(StringComparer.Ordinal);
    }

    private static void Fill(TagLib.File original, TagLib.File target, IReadOnlyDictionary<string, string> recording)
    {
        var from = Native(original);
        var to = Native(target);
        // A second kind of tag in the same file would go on describing the song as the service had it.
        target.RemoveTags(TagTypes.AllTags & ~to.TagTypes);
        to.Clear();
        if (to is Id3Tag cleared)
        {
            // The tag library remembers the instruments of the cleared artists, and would write them back.
            cleared.PerformersRole = [];
            cleared.Flags = TagLib.Id3v2.HeaderFlags.None;
        }

        var pictures = original.Tag.Pictures is { Length: > 0 } own ? own : from.Pictures;
        switch (from, to)
        {
            case (XiphTag source, XiphTag copy):
                foreach (var name in source.Where(name => !IsRecordings(name) && !IsPicture(name))) copy.SetField(name, source.GetField(name));
                target.Tag.Pictures = pictures;
                break;
            case (Id3Tag source, Id3Tag copy):
                CopyFrames(original, source, copy);
                break;
            case (AppleTag source, AppleTag copy):
                CopyAtoms(source, copy);
                break;
            default:
                WriteFields(to, ReadFields(original, from));
                TagLibManagedTagFileMutator.ApplyTags(to, Places(from));
                target.Tag.Pictures = pictures.Where(picture => picture.Type != PictureType.NotAPicture).ToArray();
                break;
        }
        TagLibManagedTagFileMutator.ApplyTags(target.Tag, recording);
    }

    /// <summary>The tag a kind of file is meant to have: a FLAC file may carry a stray ID3 tag beside its own.</summary>
    private static Tag Native(TagLib.File file)
    {
        var tags = TagLibManagedTagFileMutator.Components(file.Tag).Where(TagLibManagedTagFileMutator.HoldsText).ToArray();
        return tags.FirstOrDefault(tag => tag is not Id3Tag) ?? tags.FirstOrDefault() ?? file.GetTag(TagTypes.Id3v2, true) ??
            throw new UnsupportedFormatException("The file has no tags Allstarr can write.");
    }

    private static IEnumerable<string> Contents(TagLib.File file, Tag tag)
    {
        static string Digest(ByteVector data) => Convert.ToHexString(SHA256.HashData(data.Data));
        return tag switch
        {
            XiphTag xiph => xiph.Order(StringComparer.Ordinal).SelectMany(name => xiph.GetField(name).Select(value => $"{name}={value}"))
                .Concat(file.Tag.Pictures.Select(picture => Digest(new TagLib.Flac.Picture(picture).Render()))),
            Id3Tag id3 => id3.GetFrames().Select(frame => Digest(frame.Render(id3.Version))).Prepend($"ID3v2.{id3.Version}"),
            AppleTag apple => ((IEnumerable<TagLib.Mpeg4.Box>)apple).Select(box => Digest(box.Render())),
            _ => []
        };
    }

    // ---- What belongs to the old recording or file ----

    private static readonly HashSet<string> RecordingNames = new(StringComparer.Ordinal)
    {
        "ISRC", "ITUNESADVISORY", "EXPLICIT", "MUSICBRAINZTRACKID", "MUSICBRAINZRECORDINGID", "MUSICBRAINZRELEASETRACKID",
        "MUSICBRAINZTRMID", "MUSICIPPUID", "MUSICIPFINGERPRINT", "MUSICMAGICFINGERPRINT", "FINGERPRINT", "R128TRACKGAIN",
        "ITUNNORM", "ITUNSMPB", "ITUNPGAP", "ENCODER", "ENCODEDBY", "ENCODERSETTINGS", "ENCODEROPTIONS", "ENCODINGSETTINGS",
        "ENCODING", "ENCODINGTIME", "LENGTH", "WAVEFORMATEXTENSIBLECHANNELMASK"
    };

    private static readonly HashSet<string> RecordingFrames = new(StringComparer.Ordinal)
    {
        "TSRC", "USLT", "SYLT", "TSSE", "TENC", "TDEN", "TLEN", "TSIZ", "TFLT", "RVAD", "MLLT", "ASPI", "ETCO", "SYTC"
    };

    // "xid " spells out the store's recording code, and "cnID" is the store's number for the song itself.
    private static readonly HashSet<string> RecordingAtoms = new(StringComparer.Ordinal)
    {
        "\u00a9lyr", "\u00a9too", "\u00a9enc", "rtng", "pgap", "xid ", "cnID"
    };

    /// <summary>Whether a free text field describes the recording or the file. Taggers spell one name with spaces, underscores or neither.</summary>
    private static bool IsRecordings(string? name)
    {
        var plain = string.Concat((name ?? "").Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant();
        return RecordingNames.Contains(plain) || plain.Contains("LYRICS", StringComparison.Ordinal) || plain.StartsWith("ACOUSTID", StringComparison.Ordinal) ||
            plain.StartsWith("REPLAYGAINTRACK", StringComparison.Ordinal) || plain.StartsWith("MP3GAIN", StringComparison.Ordinal);
    }

    private static bool IsRecordings(TagLib.Id3v2.Frame frame) => frame switch
    {
        TagLib.Id3v2.UserTextInformationFrame text => IsRecordings(text.Description),
        TagLib.Id3v2.CommentsFrame comment => IsRecordings(comment.Description),
        TagLib.Id3v2.UniqueFileIdentifierFrame id => id.Owner == "http://musicbrainz.org",
        TagLib.Id3v2.RelativeVolumeFrame volume => !"album".Equals(volume.Identification, StringComparison.OrdinalIgnoreCase),
        _ => RecordingFrames.Contains(frame.FrameId.ToString())
    };

    // Pictures go across as pictures: a FLAC file keeps them outside its text fields and an Ogg file inside.
    private static bool IsPicture(string field) => field is "COVERART" or "METADATA_BLOCK_PICTURE";

    // ---- Between two files of one format ----

    private static void CopyFrames(TagLib.File file, Id3Tag from, Id3Tag to)
    {
        // The same version of the format writes the same bytes. Version 2.2 has no names for some of the fields.
        to.Version = Math.Max(from.Version, (byte)3);
        var whole = WholeTextFrames(file, from);
        foreach (var frame in from.GetFrames().Where(frame => !IsRecordings(frame)))
        {
            var id = frame.FrameId.ToString();
            if (whole.TryGetValue(id, out var fields)) to.AddFrame(new StoredFrame(frame.FrameId, fields));
            // The tag library drops the musicians' credits when it saves, unless they come to it as something else.
            else if (id == "TMCL") to.AddFrame(new StoredFrame(frame.FrameId, frame.Render(4).Mid(10)));
            else to.AddFrame(frame);
        }
    }

    /// <summary>
    /// The version 2.3 text fields with several values between zeros, as some taggers write them. The tag library keeps
    /// only the first value of those, so they are read from the file here.
    /// </summary>
    private static Dictionary<string, ByteVector> WholeTextFrames(TagLib.File file, Id3Tag tag)
    {
        var found = new Dictionary<string, ByteVector>(StringComparer.Ordinal);
        if (tag.Version != 3) return found;
        file.Mode = TagLib.File.AccessMode.Read;
        try
        {
            file.Seek(0);
            var header = file.ReadBlock(10);
            if (header.Count < 10 || !header.StartsWith("ID3") || header[3] != 3) return found;
            var data = file.ReadBlock((int)TagLib.Id3v2.SynchData.ToUInt(header.Mid(6, 4)));
            if ((header[5] & 0x80) != 0) TagLib.Id3v2.SynchData.ResynchByteVector(data);
            var position = (header[5] & 0x40) != 0 ? 4 + (long)data.Mid(0, 4).ToUInt() : 0;
            while (position + 10 < data.Count && data[(int)position] != 0)
            {
                var id = data.ToString(StringType.Latin1, (int)position, 4);
                var size = data.Mid((int)position + 4, 4).ToUInt();
                var start = (int)position + 10;
                position = start + size;
                // The second flag byte says the field is compressed, encrypted or grouped.
                if (size < 2 || position > data.Count || data[start - 1] != 0 || id == "TXXX" || (id != "IPLS" && id[0] != 'T')) continue;
                var fields = data.Mid(start, (int)size);
                if (Values(fields).Length > 1) found.TryAdd(id, fields);
            }
            return found;
        }
        finally { file.Mode = TagLib.File.AccessMode.Closed; }
    }

    private static string[] Values(ByteVector fields)
    {
        var values = fields.ToStrings((StringType)fields[0], 1);
        return values[..(Array.FindLastIndex(values, value => value.Length > 0) + 1)];
    }

    /// <summary>A frame written exactly as it was stored, under a name of its own until then so the tag library leaves it alone.</summary>
    private sealed class StoredFrame(ByteVector id, ByteVector fields) : TagLib.Id3v2.Frame("XSTO", 4)
    {
        public override ByteVector Render(byte version)
        {
            var hidden = header;
            header = new TagLib.Id3v2.FrameHeader(id, 4);
            try { return base.Render(version); }
            finally { header = hidden; }
        }

        protected override void ParseFields(ByteVector data, byte version) { }
        protected override ByteVector RenderFields(byte version) => new(fields);
    }

    private static void CopyAtoms(AppleTag from, AppleTag to)
    {
        foreach (var atom in from.GroupBy(AtomName).Where(atom => !RecordingAtoms.Contains(atom.Key)))
        {
            if (atom.Key != "----")
                to.SetData(Atom(atom.Key), atom.SelectMany(box => box.Children).OfType<TagLib.Mpeg4.AppleDataBox>().ToArray());
            else
                foreach (var box in atom.Where(box => !IsRecordings(DashName(box)))) AddDashBox(to, box.Children);
        }
    }

    private static ByteVector Atom(string name) => new(Encoding.Latin1.GetBytes(name));
    private static string AtomName(TagLib.Mpeg4.Box box) => box.BoxType.ToString(StringType.Latin1);
    private static string? DashName(TagLib.Mpeg4.Box box) => (box.GetChild("name") as TagLib.Mpeg4.AppleAdditionalInfoBox)?.Text;

    // The tag library writes a free text field with several values once for each of them, so the box is made with one
    // value under a name of its own and then given its real contents.
    private static void AddDashBox(AppleTag tag, IEnumerable<TagLib.Mpeg4.Box> children)
    {
        tag.SetDashBox(AppleNames, "allstarr-new-box", "-");
        var box = tag.Last();
        box.ClearChildren();
        foreach (var child in children) box.AddChild(child);
    }

    // ---- Between two formats, by way of the names FLAC and Ogg files use ----

    // A frame or atom has four characters; anything longer is the name of a free text field. No name means the same
    // name as in FLAC. The names are those MusicBrainz Picard documents.
    private static readonly (string Field, string? Id3, string? Mp4)[] Names =
    [
        ("TITLE", "TIT2", "\u00a9nam"), ("TITLESORT", "TSOT", "sonm"), ("SUBTITLE", "TIT3", null),
        ("ARTIST", "TPE1", "\u00a9ART"), ("ARTISTSORT", "TSOP", "soar"),
        ("ALBUM", "TALB", "\u00a9alb"), ("ALBUMSORT", "TSOA", "soal"),
        ("ALBUMARTIST", "TPE2", "aART"), ("ALBUMARTISTSORT", "TSO2", "soaa"),
        ("COMPOSER", "TCOM", "\u00a9wrt"), ("COMPOSERSORT", "TSOC", "soco"),
        ("CONDUCTOR", "TPE3", null), ("LYRICIST", "TEXT", null), ("REMIXER", "TPE4", null),
        ("ORIGINALARTIST", "TOPE", null), ("ORIGINALALBUM", "TOAL", null),
        ("GENRE", "TCON", "\u00a9gen"), ("GROUPING", "TIT1", "\u00a9grp"), ("COMMENT", null, "\u00a9cmt"),
        ("COPYRIGHT", "TCOP", "cprt"), ("LABEL", "TPUB", null), ("LANGUAGE", "TLAN", null), ("MOOD", "TMOO", null),
        ("INITIALKEY", "TKEY", "initialkey"), ("MEDIA", "TMED", null), ("DISCSUBTITLE", "TSST", null),
        ("BPM", "TBPM", "tmpo"), ("COMPILATION", "TCMP", "cpil"),
        ("MUSICBRAINZ_ARTISTID", "MusicBrainz Artist Id", "MusicBrainz Artist Id"),
        ("MUSICBRAINZ_ALBUMID", "MusicBrainz Album Id", "MusicBrainz Album Id"),
        ("MUSICBRAINZ_ALBUMARTISTID", "MusicBrainz Album Artist Id", "MusicBrainz Album Artist Id"),
        ("MUSICBRAINZ_RELEASEGROUPID", "MusicBrainz Release Group Id", "MusicBrainz Release Group Id"),
        ("MUSICBRAINZ_DISCID", "MusicBrainz Disc Id", "MusicBrainz Disc Id"),
        ("MUSICBRAINZ_WORKID", "MusicBrainz Work Id", "MusicBrainz Work Id"),
        ("RELEASECOUNTRY", "MusicBrainz Album Release Country", "MusicBrainz Album Release Country"),
        ("RELEASESTATUS", "MusicBrainz Album Status", "MusicBrainz Album Status"),
        ("RELEASETYPE", "MusicBrainz Album Type", "MusicBrainz Album Type")
    ];

    // Other names for the same thing, used when the field itself is missing.
    private static readonly (string Name, string Field)[] Aliases =
    [
        ("ALBUM ARTIST", "ALBUMARTIST"), ("PUBLISHER", "LABEL"), ("ORGANIZATION", "LABEL"), ("TEMPO", "BPM"), ("REMIXEDBY", "REMIXER"),
        ("MUSICBRAINZ_ALBUMSTATUS", "RELEASESTATUS"), ("MUSICBRAINZ_ALBUMTYPE", "RELEASETYPE")
    ];

    // ID3 keeps these people in one list of roles and names.
    private static readonly (string Field, string Role)[] Roles =
        [("PRODUCER", "producer"), ("ENGINEER", "engineer"), ("ARRANGER", "arranger"), ("MIXER", "mix"), ("DJMIXER", "DJ-mix")];

    // Written through the tag writer instead, which knows how each format stores numbers and dates.
    private static readonly HashSet<string> PlaceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "TRACKNUMBER", "TRACKTOTAL", "TOTALTRACKS", "DISCNUMBER", "DISCTOTAL", "TOTALDISCS", "DATE", "ORIGINALDATE"
    };

    private static Dictionary<string, string> Places(Tag from)
    {
        var values = new[] { "track", "totaltracks", "disc", "totaldiscs", "date", "originaldate" }
            .ToDictionary(key => key, key => TagLibManagedTagFileMutator.ReadTag(from, key), StringComparer.Ordinal);
        if (from is XiphTag xiph)
        {
            // Some taggers write only the other name of a total.
            if (values["totaltracks"].Length == 0) values["totaltracks"] = xiph.GetFirstField("TOTALTRACKS") ?? "";
            if (values["totaldiscs"].Length == 0) values["totaldiscs"] = xiph.GetFirstField("TOTALDISCS") ?? "";
        }
        return values.Where(pair => pair.Value.Length > 0).ToDictionary(StringComparer.Ordinal);
    }

    private static Dictionary<string, List<string>> ReadFields(TagLib.File file, Tag tag)
    {
        var fields = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var read = tag switch
        {
            XiphTag xiph => xiph.Where(name => !IsPicture(name)).Select(name => (Name: (string?)name, Values: (IEnumerable<string?>)xiph.GetField(name))),
            Id3Tag id3 => Id3Fields(file, id3),
            AppleTag apple => AppleFields(apple),
            _ => []
        };
        foreach (var (name, values) in read)
        {
            if (string.IsNullOrWhiteSpace(name) || IsRecordings(name) || PlaceNames.Contains(name)) continue;
            foreach (var value in values.OfType<string>().Where(value => !string.IsNullOrWhiteSpace(value)))
            {
                if (!fields.TryGetValue(name, out var list)) fields[name] = list = [];
                list.Add(value);
            }
        }
        foreach (var (name, field) in Aliases)
            if (!fields.ContainsKey(field) && fields.Remove(name, out var values)) fields[field] = values;
        return fields;
    }

    private static IEnumerable<(string? Name, IEnumerable<string?> Values)> Id3Fields(TagLib.File file, Id3Tag tag)
    {
        var whole = WholeTextFrames(file, tag);
        foreach (var frame in tag.GetFrames().Where(frame => !IsRecordings(frame)))
        {
            var id = frame.FrameId.ToString();
            switch (frame)
            {
                case TagLib.Id3v2.UserTextInformationFrame text:
                    var known = Names.FirstOrDefault(entry => entry.Id3 is { Length: > 4 } name && name.Equals(text.Description, StringComparison.OrdinalIgnoreCase));
                    yield return (known.Field ?? text.Description, text.Text);
                    break;
                case TagLib.Id3v2.CommentsFrame comment:
                    yield return (comment.Description is { Length: > 0 } description ? description : "COMMENT", [comment.Text]);
                    break;
                case TagLib.Id3v2.TextInformationFrame when id == "TCON":
                    yield return ("GENRE", tag.Genres);
                    break;
                case TagLib.Id3v2.TextInformationFrame text:
                    // Version 2.3 has no separator of its own: the tag library splits at every "/", also inside a name
                    // such as AC/DC, so the text goes across as the file has it.
                    var values = whole.TryGetValue(id, out var stored) ? Values(stored) : tag.Version < 4 ? [string.Join('/', text.Text)] : text.Text;
                    if (id is not ("TIPL" or "IPLS" or "TMCL")) yield return (Names.FirstOrDefault(entry => entry.Id3 == id).Field, values);
                    else
                        foreach (var credit in values.Chunk(2).Where(credit => credit.Length == 2))
                            yield return Roles.FirstOrDefault(entry => entry.Role.Equals(credit[0], StringComparison.OrdinalIgnoreCase)).Field is { } person
                                ? (person, [credit[1]])
                                : ("PERFORMER", [credit[0].Length == 0 ? credit[1] : $"{credit[1]} ({credit[0]})"]);
                    break;
            }
        }
    }

    private static IEnumerable<(string? Name, IEnumerable<string?> Values)> AppleFields(AppleTag tag)
    {
        foreach (var box in tag.Where(box => !RecordingAtoms.Contains(AtomName(box))))
        {
            var atom = AtomName(box);
            var values = box.Children.OfType<TagLib.Mpeg4.AppleDataBox>().Select(data => data.Text);
            var name = DashName(box);
            var field = Names.FirstOrDefault(entry => atom != "----" ? entry.Mp4 == atom
                : entry.Mp4 is { Length: > 4 } dash && dash.Equals(name, StringComparison.OrdinalIgnoreCase)).Field;
            yield return atom switch
            {
                "----" => (field ?? name, values),
                "tmpo" => (field, [tag.BeatsPerMinute is > 0 and var beats ? beats.ToString(CultureInfo.InvariantCulture) : null]),
                "cpil" => (field, [tag.IsCompilation ? "1" : null]),
                "gnre" => ("GENRE", tag.Genres),
                // Several people or genres share one atom, separated the way the tag library writes them.
                "\u00a9ART" or "soar" or "aART" or "soaa" or "\u00a9wrt" or "soco" or "\u00a9gen" =>
                    (field, values.SelectMany(value => (value ?? "").Split(';', StringSplitOptions.TrimEntries))),
                _ => (field, values)
            };
        }
    }

    private static void WriteFields(Tag tag, Dictionary<string, List<string>> fields)
    {
        // Only version 2.4 keeps several values of one field apart.
        if (tag is Id3Tag latest) latest.Version = 4;
        foreach (var (name, list) in fields)
        {
            var values = list.ToArray();
            var known = Names.FirstOrDefault(entry => entry.Field.Equals(name, StringComparison.OrdinalIgnoreCase));
            switch (tag)
            {
                case XiphTag xiph:
                    xiph.SetField(name.Replace('=', '-'), values);
                    break;
                case Id3Tag id3 when known.Field == "GENRE":
                    id3.Genres = values;
                    break;
                case Id3Tag id3 when known.Field == "COMMENT":
                    id3.Comment = string.Join('\n', values);
                    break;
                case Id3Tag id3 when Roles.FirstOrDefault(entry => entry.Field.Equals(name, StringComparison.OrdinalIgnoreCase)).Role is { } role:
                    var people = TagLib.Id3v2.TextInformationFrame.Get(id3, "TIPL", true);
                    people.Text = [.. people.Text, .. values.SelectMany(person => new[] { role, person })];
                    break;
                case Id3Tag id3 when known.Id3 is { Length: 4 } frame:
                    id3.SetTextFrame(frame, values);
                    break;
                case Id3Tag id3:
                    id3.AddFrame(new TagLib.Id3v2.UserTextInformationFrame(known.Id3 ?? name) { Text = values });
                    break;
                case AppleTag apple when known.Field == "BPM":
                    if (double.TryParse(values[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var beats) && beats is >= 1 and <= ushort.MaxValue)
                        apple.BeatsPerMinute = (uint)Math.Round(beats);
                    break;
                case AppleTag apple when known.Field == "COMPILATION":
                    apple.SetData(Atom("cpil"), new ByteVector(new[] { values[0] == "1" ? (byte)1 : (byte)0 }), (uint)TagLib.Mpeg4.AppleDataBox.FlagType.ForTempo);
                    break;
                case AppleTag apple when known.Mp4 is { Length: 4 } atom:
                    apple.SetData(Atom(atom), values.Select(TextBox).ToArray());
                    break;
                case AppleTag apple:
                    AddDashBox(apple, [
                        new TagLib.Mpeg4.AppleAdditionalInfoBox("mean", 0, 0) { Text = AppleNames },
                        new TagLib.Mpeg4.AppleAdditionalInfoBox("name", 0, 0) { Text = known.Mp4 ?? name },
                        .. values.Select(TextBox)]);
                    break;
            }
        }
    }

    private static TagLib.Mpeg4.AppleDataBox TextBox(string value) =>
        new(ByteVector.FromString(value, StringType.UTF8), (uint)TagLib.Mpeg4.AppleDataBox.FlagType.ContainsText);
}
