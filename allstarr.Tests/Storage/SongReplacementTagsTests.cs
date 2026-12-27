using allstarr.Core.Enrichment;
using TagLib;
using AppleTag = TagLib.Mpeg4.AppleTag;
using IOFile = System.IO.File;
using Id3Tag = TagLib.Id3v2.Tag;
using XiphTag = TagLib.Ogg.XiphComment;

namespace allstarr.Tests.Storage;

public sealed class SongReplacementTagsTests : IDisposable
{
    private const string AppleNames = "com.apple.iTunes";
    private static readonly byte[] Cover = [255, 216, 255, 224, 1, 2, 3];
    private static readonly Dictionary<string, string> Recording = new()
    {
        ["isrc"] = "QZAAA2600002",
        ["advisory"] = "explicit",
        ["lyrics"] = "[00:01.00]The new words",
        ["REPLAYGAIN_TRACK_GAIN"] = "-7.10 dB",
        ["REPLAYGAIN_TRACK_PEAK"] = "0.98000000"
    };

    private readonly string folder = Directory.CreateTempSubdirectory("allstarr-replacement-").FullName;

    public void Dispose() => Directory.Delete(folder, true);

    [Theory]
    [InlineData("flac")]
    [InlineData("mp3")]
    [InlineData("m4a")]
    public void TheAdvisoryMarkIsWrittenReadAndRemoved(string type)
    {
        var path = Song("song", type);
        var mutator = new TagLibManagedTagFileMutator();
        Assert.Null(TagLibManagedTagFileMutator.ReadAdvisory(path));
        foreach (var (value, stored) in new[] { ("explicit", (byte)1), ("clean", (byte)2) })
        {
            var tags = new Dictionary<string, string> { ["advisory"] = value };
            mutator.Apply(path, tags, default);
            Assert.True(mutator.Matches(path, tags));
            Assert.False(mutator.Matches(path, new Dictionary<string, string> { ["advisory"] = "" }));
            Assert.Equal(value, TagLibManagedTagFileMutator.ReadAdvisory(path));
            using var file = TagLib.File.Create(path);
            switch (type)
            {
                case "flac": Assert.Equal(stored.ToString(), Xiph(file).GetFirstField("ITUNESADVISORY")); break;
                case "mp3": Assert.Equal([stored.ToString()], UserText(file, "ITUNESADVISORY")); break;
                default: Assert.Equal([stored], Assert.Single(Apple(file).DataBoxes("rtng")).Data.Data); break;
            }
        }
        var none = new Dictionary<string, string> { ["advisory"] = "" };
        mutator.Apply(path, none, default);
        Assert.True(mutator.Matches(path, none));
        Assert.Null(TagLibManagedTagFileMutator.ReadAdvisory(path));
        Assert.Throws<InvalidDataException>(() => mutator.Apply(path, new Dictionary<string, string> { ["advisory"] = "maybe" }, default));
    }

    [Fact]
    public void AnOlderStoreFilesExplicitMarkIsRead()
    {
        var path = Song("song", "m4a");
        Edit(path, file => Apple(file).SetData("rtng", new ByteVector(new byte[] { 4 }), 21));
        Assert.Equal("explicit", TagLibManagedTagFileMutator.ReadAdvisory(path));
    }

    [Fact]
    public void AFlacFileKeepsItsAlbumAndDropsTheOldRecording()
    {
        var original = Song("original", "flac");
        var replacement = Song("replacement", "flac");
        Edit(original, file =>
        {
            var tag = Xiph(file);
            foreach (var (name, values) in new (string, string[])[]
            {
                ("TITLE", ["Paper Lanterns"]), ("ARTIST", ["Mara Quill", "The Tin Foxes"]), ("ALBUM", ["Harbour Lights"]), ("ALBUMARTIST", ["Mara Quill"]),
                ("TRACKNUMBER", ["03/11"]), ("DATE", ["2019-07-12"]), ("BPM", ["98.5"]), ("REPLAYGAIN_ALBUM_GAIN", ["-8.42 dB"]),
                ("MUSICBRAINZ_ALBUMID", ["album-id"]), ("SHELF", ["Blue", "Left"]), ("PERFORMER", ["Ivo Lane (cello)", "Ada Reed (drums)"]),
                ("ISRC", ["QZAAA1900001"]), ("LYRICS", ["Old words"]), ("UNSYNCEDLYRICS", ["Old words"]), ("SYNCEDLYRICS", ["Old words"]), ("WORDLYRICS", ["Old words"]),
                ("ACOUSTID_ID", ["old"]), ("ACOUSTID_FINGERPRINT", ["old"]), ("MUSICBRAINZ_TRACKID", ["old"]), ("MUSICBRAINZ_RELEASETRACKID", ["old"]),
                ("REPLAYGAIN_TRACK_GAIN", ["-1.00 dB"]), ("REPLAYGAIN_TRACK_RANGE", ["4 dB"]), ("R128_TRACK_GAIN", ["12"]), ("ENCODER", ["old"]), ("ITUNESADVISORY", ["2"])
            }) tag.SetField(name, values);
            file.Tag.Pictures =
            [
                new Picture(new ByteVector(Cover)) { Type = PictureType.FrontCover, MimeType = "image/jpeg", Description = "Front" },
                new Picture(new ByteVector(Cover)) { Type = PictureType.BackCover, MimeType = "image/jpeg" }
            ];
        });
        Edit(replacement, file =>
        {
            Xiph(file).SetField("TITLE", "Paper Lanterns (Explicit)");
            Xiph(file).SetField("SOURCE", "service");
            file.Tag.Pictures = [new Picture(new ByteVector(new byte[] { 9 })) { Type = PictureType.Other, MimeType = "image/png" }];
        });

        WriteTwice(original, replacement);

        using var saved = TagLib.File.Create(replacement);
        var fields = Xiph(saved).ToDictionary(name => name, name => string.Join('|', Xiph(saved).GetField(name)));
        Assert.Equal(new Dictionary<string, string>
        {
            ["TITLE"] = "Paper Lanterns",
            ["ARTIST"] = "Mara Quill|The Tin Foxes",
            ["ALBUM"] = "Harbour Lights",
            ["ALBUMARTIST"] = "Mara Quill",
            ["TRACKNUMBER"] = "03/11",
            ["DATE"] = "2019-07-12",
            ["BPM"] = "98.5",
            ["REPLAYGAIN_ALBUM_GAIN"] = "-8.42 dB",
            ["MUSICBRAINZ_ALBUMID"] = "album-id",
            ["SHELF"] = "Blue|Left",
            ["PERFORMER"] = "Ivo Lane (cello)|Ada Reed (drums)",
            ["ISRC"] = "QZAAA2600002",
            ["ITUNESADVISORY"] = "1",
            ["LYRICS"] = "[00:01.00]The new words",
            ["REPLAYGAIN_TRACK_GAIN"] = "-7.10 dB",
            ["REPLAYGAIN_TRACK_PEAK"] = "0.98000000"
        }.OrderBy(pair => pair.Key), fields.OrderBy(pair => pair.Key));
        Assert.Equal([PictureType.FrontCover, PictureType.BackCover], saved.Tag.Pictures.Select(picture => picture.Type));
        Assert.Equal("Front", saved.Tag.Pictures[0].Description);
        Assert.Equal(Cover, saved.Tag.Pictures[0].Data.Data);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void AnMp3KeepsEveryFrameThatIsNotTheOldRecordings(byte version)
    {
        var original = Song("original", "mp3");
        var replacement = Song("replacement", "mp3");
        Edit(original, file =>
        {
            var tag = Id3(file);
            FillAlbum(tag, version);
            tag.AddFrame(new TagLib.Id3v2.PopularimeterFrame("listener") { Rating = 200 });
            tag.AddFrame(new TagLib.Id3v2.CommentsFrame("iTunNORM", "eng") { Text = "old" });
            tag.AddFrame(new TagLib.Id3v2.CommentsFrame("Shelf", "eng") { Text = "Left" });
        });
        Edit(replacement, file => file.Tag.Title = "Something else");

        WriteTwice(original, replacement);

        using var saved = TagLib.File.Create(replacement);
        var id3 = Id3(saved);
        Assert.Equal(version, id3.Version);
        Assert.Equal("Paper Lanterns", id3.Title);
        Assert.Equal(["Mara Quill", "The Tin Foxes"], id3.Performers);
        Assert.Equal((3u, 11u, 2019u), (id3.Track, id3.TrackCount, id3.Year));
        Assert.Equal(["0123456789012"], UserText(saved, "BARCODE"));
        Assert.Equal(["Blue", "Left"], UserText(saved, "Shelf"));
        Assert.Equal(200, Assert.Single(id3.GetFrames<TagLib.Id3v2.PopularimeterFrame>()).Rating);
        Assert.Equal(["From the attic", "Left"], id3.GetFrames<TagLib.Id3v2.CommentsFrame>().Select(frame => frame.Text));
        AssertOldRecordingIsGone(id3);
        Assert.Equal("QZAAA2600002", id3.ISRC);
        Assert.Equal("[00:01.00]The new words", id3.Lyrics);
        Assert.Equal("explicit", TagLibManagedTagFileMutator.ReadAdvisory(replacement));
    }

    [Fact]
    public void AnMp3KeepsWhatTheTagLibraryWouldLose()
    {
        // Musicians' credits, which the library drops when it saves a version 2.4 tag.
        var original = Path.Combine(folder, "credits.mp3");
        IOFile.WriteAllBytes(original, [.. Id3Bytes(4, ("TIT2", "Paper Lanterns"), ("TMCL", "cello\0Ivo Lane")), .. ManagedTrackCacheServiceTests.ConstantBitrateMp3()]);
        var replacement = Song("replacement", "mp3");
        WriteTwice(original, replacement);
        using (var saved = TagLib.File.Create(replacement))
            Assert.Equal(["cello", "Ivo Lane"], Assert.Single(Id3(saved).GetFrames<TagLib.Id3v2.TextInformationFrame>("TMCL")).Text);

        // Several values in one version 2.3 field, of which the library reads only the first.
        IOFile.WriteAllBytes(original, [.. Id3Bytes(3, ("TIT2", "Paper Lanterns"), ("TPE1", "Mara Quill\0AC/DZ")), .. ManagedTrackCacheServiceTests.ConstantBitrateMp3()]);
        WriteTwice(original, replacement);
        Assert.True(IOFile.ReadAllBytes(replacement).AsSpan().IndexOf("Mara Quill\0AC/DZ"u8) > 0);
        var flac = Song("replacement", "flac");
        WriteTwice(original, flac);
        using var other = TagLib.File.Create(flac);
        Assert.Equal(["Mara Quill", "AC/DZ"], other.Tag.Performers);
    }

    [Fact]
    public void AnM4aKeepsEveryAtomThatIsNotTheOldRecordings()
    {
        var original = Song("original", "m4a");
        var replacement = Song("replacement", "m4a");
        Edit(original, file =>
        {
            var tag = Apple(file);
            tag.Clear();
            tag.Title = "Paper Lanterns";
            tag.Album = "Harbour Lights; Live";
            tag.SetData("ART", new ByteVectorCollection { "Mara Quill", "The Tin Foxes" }, 1);
            tag.Track = 3;
            tag.TrackCount = 11;
            tag.SetData("stik", new ByteVector(new byte[] { 1 }), 21);
            tag.SetData("rtng", new ByteVector(new byte[] { 2 }), 21);
            tag.SetText("too", "Old encoder");
            tag.Lyrics = "Old words";
            tag.SetDashBox(AppleNames, "Shelf", "Blue");
            foreach (var box in tag.Where(box => box.BoxType == (ByteVector)"----").ToArray()) box.AddChild(new TagLib.Mpeg4.AppleDataBox("Left", 1));
            tag.SetDashBox(AppleNames, "BARCODE", "0123456789012");
            tag.SetDashBox(AppleNames, "ISRC", "QZAAA1900001");
            tag.SetDashBox(AppleNames, "iTunNORM", "old");
            tag.SetDashBox(AppleNames, "MusicBrainz Track Id", "old");
            tag.Pictures = [new Picture(new ByteVector(Cover)) { MimeType = "image/jpeg" }];
        });
        Edit(replacement, file => { file.Tag.Title = "Something else"; Apple(file).SetDashBox(AppleNames, "SOURCE", "service"); });

        WriteTwice(original, replacement);

        using var saved = TagLib.File.Create(replacement);
        var apple = Apple(saved);
        Assert.Equal("Harbour Lights; Live", Assert.Single(apple.DataBoxes("alb")).Text);
        Assert.Equal(["Mara Quill", "The Tin Foxes"], apple.DataBoxes("ART").Select(box => box.Text));
        Assert.Equal((3u, 11u), (apple.Track, apple.TrackCount));
        Assert.Equal([1], Assert.Single(apple.DataBoxes("stik")).Data.Data);
        Assert.Equal(["Blue", "Left"], apple.GetDashBoxes(AppleNames, "Shelf"));
        Assert.Equal("0123456789012", apple.GetDashBox(AppleNames, "BARCODE"));
        Assert.Equal(Cover, Assert.Single(apple.Pictures).Data.Data);
        Assert.Equal("QZAAA2600002", apple.ISRC);
        Assert.Equal("[00:01.00]The new words", apple.Lyrics);
        Assert.Equal([1], Assert.Single(apple.DataBoxes("rtng")).Data.Data);
        Assert.Empty(apple.DataBoxes("too"));
        foreach (var gone in new[] { "iTunNORM", "MusicBrainz Track Id", "SOURCE" }) Assert.Null(apple.GetDashBox(AppleNames, gone));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void AnMp3ReplacedByAFlacKeepsItsAlbumUnderTheNamesFlacUses(byte version)
    {
        var original = Song("original", "mp3");
        var replacement = Song("replacement", "flac");
        Edit(original, file => FillAlbum(Id3(file), version));

        WriteTwice(original, replacement);

        using var saved = TagLib.File.Create(replacement);
        var xiph = Xiph(saved);
        foreach (var (name, value) in new[]
        {
            ("TITLE", "Paper Lanterns"), ("ALBUM", "Harbour Lights"), ("ALBUMARTIST", "Mara Quill"), ("TRACKNUMBER", "3"), ("TRACKTOTAL", "11"),
            ("TOTALTRACKS", "11"), ("DISCNUMBER", "1"), ("DATE", "2019-07-12"), ("LABEL", "Lantern House"), ("BARCODE", "0123456789012"),
            ("MUSICBRAINZ_ALBUMID", "album-id"), ("RELEASETYPE", "album"), ("PRODUCER", "Ada Reed"), ("BPM", "98"), ("COMMENT", "From the attic"),
            ("REPLAYGAIN_ALBUM_GAIN", "-8.42 dB"), ("ISRC", "QZAAA2600002"), ("ITUNESADVISORY", "1")
        }) Assert.Equal(value, Assert.Single(xiph.GetField(name)));
        // Version 2.3 has one text for all artists; it isn't taken apart, since a name may hold the same sign.
        Assert.Equal(version == 3 ? ["Mara Quill/The Tin Foxes"] : ["Mara Quill", "The Tin Foxes"], xiph.GetField("ARTIST"));
        Assert.Equal(["Blue", "Left"], xiph.GetField("SHELF"));
        Assert.Equal(["Rock", "Harbour Folk"], xiph.GetField("GENRE"));
        foreach (var gone in new[] { "ACOUSTID ID", "ACOUSTID_ID", "MUSICBRAINZ_TRACKID", "MUSICBRAINZ RELEASE TRACK ID", "WORDLYRICS" }) Assert.Empty(xiph.GetField(gone));
        Assert.Equal((PictureType.BackCover, Cover.Length), (Assert.Single(saved.Tag.Pictures).Type, saved.Tag.Pictures[0].Data.Count));
    }

    [Theory]
    [InlineData("mp3")]
    [InlineData("m4a")]
    public void AFlacReplacedByAnotherFormatComesBackTheSame(string type)
    {
        var original = Song("original", "flac");
        var fields = new Dictionary<string, string[]>
        {
            ["TITLE"] = ["Paper Lanterns"],
            ["ARTIST"] = ["Mara Quill", "The Tin Foxes"],
            ["ALBUM"] = ["Harbour Lights"],
            ["ALBUMARTIST"] = ["Mara Quill"],
            ["ALBUMARTISTSORT"] = ["Quill, Mara"],
            ["COMPOSER"] = ["Ivo Lane"],
            ["CONDUCTOR"] = ["Ada Reed"],
            ["PRODUCER"] = ["Ada Reed", "Ivo Lane"],
            ["GENRE"] = ["Rock", "Harbour Folk"],
            ["COMMENT"] = ["From the attic"],
            ["COMPILATION"] = ["1"],
            ["BPM"] = ["98"],
            ["LABEL"] = ["Lantern House"],
            ["BARCODE"] = ["0123456789012"],
            ["MUSICBRAINZ_ALBUMID"] = ["album-id"],
            ["RELEASECOUNTRY"] = ["XW"],
            ["SHELF"] = ["Blue", "Left"],
            ["TRACKNUMBER"] = ["3"],
            ["TRACKTOTAL"] = ["11"],
            ["TOTALTRACKS"] = ["11"],
            ["DATE"] = ["2019-07-12"],
            ["ORIGINALDATE"] = ["2018"]
        };
        Edit(original, file => { foreach (var (name, values) in fields) Xiph(file).SetField(name, values); });
        var other = Song("other", type);
        WriteTwice(original, other);
        var back = Song("back", "flac");
        SongReplacementTags.Write(other, back, new Dictionary<string, string>(), default);

        using var saved = TagLib.File.Create(back);
        Assert.Equal(fields.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}={string.Join('|', pair.Value)}"),
            Xiph(saved).Order().Select(name => $"{name}={string.Join('|', Xiph(saved).GetField(name))}"));
    }

    [Fact]
    public void WhatAFileSaysAboutItsRecordingIsRead()
    {
        var path = Song("song", "flac");
        Assert.Empty(SongReplacementTags.ReadRecording(path));
        var tags = new Dictionary<string, string>(Recording) { ["wordlyrics"] = "[00:01.00]<00:01.00>The", ["musicbrainz_recordingid"] = "recording-id", ["album"] = "Harbour Lights" };
        new TagLibManagedTagFileMutator().Apply(path, tags, default);
        tags.Remove("album");
        Assert.Equal(tags.OrderBy(pair => pair.Key), SongReplacementTags.ReadRecording(path).OrderBy(pair => pair.Key));
    }

    // Each replacement is written, checked and written again, and the original must come through untouched.
    private static void WriteTwice(string original, string replacement)
    {
        var before = IOFile.ReadAllBytes(original);
        Assert.False(SongReplacementTags.Matches(original, replacement, Recording));
        SongReplacementTags.Write(original, replacement, Recording, default);
        Assert.True(SongReplacementTags.Matches(original, replacement, Recording));
        var once = IOFile.ReadAllBytes(replacement);
        SongReplacementTags.Write(original, replacement, Recording, default);
        Assert.Equal(once, IOFile.ReadAllBytes(replacement));
        Assert.False(SongReplacementTags.Matches(original, replacement, new Dictionary<string, string>(Recording) { ["advisory"] = "clean" }));
        Assert.Equal(before, IOFile.ReadAllBytes(original));
    }

    private static void FillAlbum(Id3Tag tag, byte version)
    {
        tag.Version = version;
        tag.Title = "Paper Lanterns";
        tag.Performers = ["Mara Quill", "The Tin Foxes"];
        tag.Album = "Harbour Lights";
        tag.AlbumArtists = ["Mara Quill"];
        tag.Genres = ["Rock", "Harbour Folk"];
        tag.Track = 3;
        tag.TrackCount = 11;
        tag.Disc = 1;
        tag.SetTextFrame("TDRC", "2019-07-12");
        tag.Publisher = "Lantern House";
        tag.BeatsPerMinute = 98;
        tag.Comment = "From the attic";
        if (version == 4) tag.SetTextFrame("TIPL", "producer", "Ada Reed");
        else tag.AddFrame(new TagLib.Id3v2.UserTextInformationFrame("PRODUCER") { Text = ["Ada Reed"] });
        tag.MusicBrainzReleaseId = "album-id";
        tag.MusicBrainzReleaseType = "album";
        foreach (var (name, values) in new (string, string[])[]
        {
            ("BARCODE", ["0123456789012"]), ("Shelf", ["Blue", "Left"]), ("REPLAYGAIN_ALBUM_GAIN", ["-8.42 dB"]), ("REPLAYGAIN_TRACK_GAIN", ["-1.00 dB"]),
            ("Acoustid Id", ["old"]), ("MusicBrainz Release Track Id", ["old"]), ("WORDLYRICS", ["Old words"])
        }) tag.AddFrame(new TagLib.Id3v2.UserTextInformationFrame(name) { Text = values });
        tag.Pictures = [new Picture(new ByteVector(Cover)) { Type = PictureType.BackCover, MimeType = "image/jpeg" }];
        tag.ISRC = "QZAAA1900001";
        tag.Lyrics = "Old words";
        tag.MusicBrainzTrackId = "old";
        tag.SetTextFrame("TSSE", "Old encoder");
        tag.SetTextFrame("TLEN", "180000");
    }

    private static void AssertOldRecordingIsGone(Id3Tag tag)
    {
        Assert.Null(tag.MusicBrainzTrackId);
        foreach (var id in new[] { "TSSE", "TLEN" }) Assert.Empty(tag.GetFrames(id));
        var names = tag.GetFrames<TagLib.Id3v2.UserTextInformationFrame>().Select(frame => frame.Description).ToArray();
        foreach (var name in new[] { "Acoustid Id", "MusicBrainz Release Track Id", "WORDLYRICS" }) Assert.DoesNotContain(name, names);
    }

    // A tag as another program writes it, with one byte for each letter.
    private static byte[] Id3Bytes(byte version, params (string Id, string Text)[] frames)
    {
        var body = frames.SelectMany(frame => (byte[])[.. System.Text.Encoding.Latin1.GetBytes(frame.Id), 0, 0, 0, (byte)(frame.Text.Length + 1), 0, 0, 0,
            .. System.Text.Encoding.Latin1.GetBytes(frame.Text)]).ToArray();
        return [(byte)'I', (byte)'D', (byte)'3', version, 0, 0, 0, 0, (byte)(body.Length >> 7), (byte)(body.Length & 127), .. body];
    }

    private string Song(string name, string type)
    {
        var path = Path.Combine(folder, $"{name}.{type}");
        if (type == "mp3") IOFile.WriteAllBytes(path, ManagedTrackCacheServiceTests.ConstantBitrateMp3());
        else IOFile.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AppleProgressive", type == "flac" ? "alac-16-44100.flac" : "aac-44100.m4a"), path);
        if (type != "mp3") Edit(path, file => { foreach (var tag in TagLibManagedTagFileMutator.Components(file.Tag)) tag.Clear(); file.Tag.Pictures = []; });
        return path;
    }

    private static void Edit(string path, Action<TagLib.File> change)
    {
        using var file = TagLib.File.Create(path);
        change(file);
        file.Save();
    }

    private static XiphTag Xiph(TagLib.File file) => (XiphTag)file.GetTag(TagTypes.Xiph);
    private static Id3Tag Id3(TagLib.File file) => (Id3Tag)file.GetTag(TagTypes.Id3v2);
    private static AppleTag Apple(TagLib.File file) => (AppleTag)file.GetTag(TagTypes.Apple);
    private static string[] UserText(TagLib.File file, string name) => TagLib.Id3v2.UserTextInformationFrame.Get(Id3(file), name, false).Text;
}
