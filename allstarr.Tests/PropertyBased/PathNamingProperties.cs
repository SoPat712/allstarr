using System.Text;
using allstarr.Core.Downloads;
using allstarr.Core.Enrichment;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Playback;
using allstarr.Models.Domain;
using CsCheck;

namespace allstarr.Tests.PropertyBased;

public sealed class PathNamingProperties
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "allstarr-naming-root");

    private static readonly string[] PromotionScripts =
    [
        PromotionProfile.DefaultNamingScript,
        "%artist%/%album% [%year%]/$if($gt(%totaldiscs%,1),CD %discnumber%/)$num(%tracknumber%,1). %artist% - %title%.%_extension%",
        "$if2(%albumartist%,%artist%)/%album%/%discnumber%-$num(%tracknumber%,2) %title%.%_extension%"
    ];

    private static readonly string[] ManagedTemplates =
    [
        new ManagedTrackPlacementOptions().PathTemplate,
        "{albumArtist}/{album}/{track:00} - {title}{extension}",
        "{artist}/{title}",
        "{artist}/{album}/{title} - {track:00}",
        "{genre}/{year}/{artist} - {title}"
    ];

    private static readonly Gen<Song> Songs = Gen.Select(
        Gen.Select(MusicText.Metadata, MusicText.Metadata, MusicText.Metadata, MusicText.Metadata),
        Gen.Select(Gen.Int[0, 2030].Nullable(), Gen.Int[0, 120].Nullable(), Gen.Int[1, 12].Nullable(), Gen.Int[1, 12].Nullable()),
        MusicText.Extension,
        (text, numbers, extension) => new Song
        {
            Artist = text.Item1,
            AlbumArtist = text.Item2,
            Album = text.Item3,
            Title = text.Item4,
            Year = numbers.Item1,
            Track = numbers.Item2,
            DiscNumber = numbers.Item3,
            TotalDiscs = numbers.Item4,
            Container = extension
        });

    [Fact]
    public void PromotionPaths_StayInsideTheRootWithPortableNames()
    {
        Gen.Select(Gen.OneOf(PromotionScripts), Songs).Sample((script, song) =>
        {
            var fields = PromotionSongFields.FromSong(song);
            var result = PromotionNaming.Render(script, fields);
            Assert.Empty(result.Errors);
            var relative = Assert.IsType<string>(result.RelativePath);
            Assert.Equal(relative, PromotionNaming.Render(script, fields).RelativePath);
            Assert.True(MusicText.IsWellFormed(relative));
            Assert.True(Encoding.UTF8.GetByteCount(relative) <= 1024);
            Assert.EndsWith("." + song.Container, relative, StringComparison.Ordinal);
            foreach (var segment in relative.Split('/'))
            {
                Assert.NotEqual("", segment);
                Assert.True(Encoding.UTF8.GetByteCount(segment) <= 180, segment);
                Assert.False(segment.EndsWith(' ') || segment.EndsWith('.'), segment);
                Assert.DoesNotContain(segment, character => char.IsControl(character) || "<>:\"/\\|?*".Contains(character));
                Assert.False(IsWindowsReserved(segment), segment);
            }

            var full = PromotionNaming.ContainedPath(Root, relative);
            Assert.StartsWith(Root + Path.DirectorySeparatorChar, full, StringComparison.Ordinal);
        }, iter: MusicText.Iterations, threads: MusicText.Threads, print: item => $"{item.Item1} {Describe(item.Item2)}");
    }

    [Fact]
    public void ManagedPaths_StayInsideTheRootAndFitTheFileSystem()
    {
        Gen.Select(Gen.OneOf(ManagedTemplates), Songs).Sample((template, song) =>
        {
            var values = new ManagedTrackPathValues(song.Title, song.Artist, song.Album, song.AlbumArtist,
                song.Title, song.Year, song.Track, "." + song.Container);
            var relative = ManagedPathTemplate.Render(template, values);
            Assert.Equal(relative, ManagedPathTemplate.Render(template, values));
            Assert.False(Path.IsPathRooted(relative));
            Assert.True(MusicText.IsWellFormed(relative));
            Assert.EndsWith("." + song.Container, relative, StringComparison.Ordinal);
            AssertPortableSegments(relative.Split(Path.DirectorySeparatorChar));
            var full = Path.GetFullPath(Path.Combine(Root, relative));
            Assert.StartsWith(Root + Path.DirectorySeparatorChar, full, StringComparison.Ordinal);
        }, iter: MusicText.Iterations, threads: MusicText.Threads, print: item => $"{item.Item1} {Describe(item.Item2)}");
    }

    [Fact]
    public void ManagedFileNames_KeepTheWholeTitle()
    {
        Gen.Select(MusicText.PlainName, MusicText.Extension).Sample((title, extension) =>
        {
            var relative = ManagedPathTemplate.Render("{artist}/{title}", new(title, "Example Artist", Extension: "." + extension));
            Assert.Equal(title.TrimEnd('.') + "." + extension, Path.GetFileName(relative));
        }, iter: MusicText.Iterations, threads: MusicText.Threads);
    }

    [Fact]
    public void CachePaths_StayInsideTheRootAndFitTheFileSystem()
    {
        Gen.Select(Songs, Gen.OneOf("deezer", "qobuz", "apple-musickit", "spotiflac-ytmusic-spotiflac"),
            Gen.Char["ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_"].Array[1, 64]
                .Select(characters => new string(characters))).Sample((song, provider, externalId) =>
        {
            var extension = "." + song.Container;
            var path = PathHelper.BuildTrackPath(Root, song.AlbumArtist ?? song.Artist, song.Album, song.Title,
                song.Track, extension, provider, externalId);
            Assert.Equal(path, PathHelper.BuildTrackPath(Root, song.AlbumArtist ?? song.Artist, song.Album, song.Title,
                song.Track, extension, provider, externalId));
            Assert.True(MusicText.IsWellFormed(path));
            var full = Path.GetFullPath(path);
            Assert.StartsWith(Root + Path.DirectorySeparatorChar, full, StringComparison.Ordinal);
            var segments = Path.GetRelativePath(Root, full).Split(Path.DirectorySeparatorChar);
            Assert.Equal(3, segments.Length);
            AssertPortableSegments(segments, colonAllowed: true);
            Assert.EndsWith($" [{provider}-{externalId}]{extension}", segments[2], StringComparison.Ordinal);
        }, iter: MusicText.Iterations, threads: MusicText.Threads, print: item => $"{Describe(item.Item1)} {item.Item2} {item.Item3}");
    }

    [Fact]
    public void ShrunkByteSwappedMark_IsNamedSafely()
    {
        const string title = "Rhapsody ￾";
        Assert.Equal(Path.Combine("Example Artist", "Rhapsody _.flac"),
            ManagedPathTemplate.Render("{artist}/{title}", new(title, "Example Artist")));
        Assert.Empty(PromotionNaming.Render(PromotionProfile.DefaultNamingScript,
            PromotionSongFields.FromSong(new Song { Artist = "Example Artist", Album = title, Title = title, Track = 1 })).Errors);
        _ = PathHelper.BuildTrackPath(Root, "Example Artist", title, title, 1, ".flac", "deezer", "1");
    }

    [Fact]
    public void ShrunkCases_AreNamedSafely()
    {
        var dots = PromotionNaming.Render(PromotionProfile.DefaultNamingScript,
            PromotionSongFields.FromSong(new Song { Artist = "..", Album = ".", Title = "Song", Track = 1, Year = 2024 }));
        Assert.Equal("_/_ (2024)/01 - Song.flac", dots.RelativePath);
        Assert.Equal(Path.Combine("Example Artist", "Mr. Brightside.flac"),
            ManagedPathTemplate.Render("{artist}/{title}", new("Mr. Brightside", "Example Artist")));
        Assert.Equal(Path.Combine("Example Artist", "{title} - 03.flac"),
            ManagedPathTemplate.Render("{artist}/{title} - {track:00}", new("{title}", "Example Artist", Track: 3)));
        var longTitle = string.Concat(Enumerable.Repeat("Symphony No. 9 in D Minor, Op. 125: IV. Presto ", 5));
        var name = Path.GetFileName(ManagedPathTemplate.Render("{track:00} - {title}{extension}",
            new(longTitle, "Example Artist", Track: 4)));
        Assert.StartsWith("04 - Symphony No. 9 in D Minor, Op. 125_ IV. Presto", name, StringComparison.Ordinal);
        Assert.EndsWith(".flac", name, StringComparison.Ordinal);
        var cjk = Path.GetFileName(PathHelper.BuildTrackPath(Root, "Example Artist", "Example Album",
            string.Concat(Enumerable.Repeat("夜に駆ける", 30)), 1, ".flac", "deezer", "123"));
        Assert.True(Encoding.UTF8.GetByteCount(cjk) <= 255);
        Assert.EndsWith(" [deezer-123].flac", cjk, StringComparison.Ordinal);
        Assert.Equal(Path.Combine(Root, "Tab_here", "Example Album", "01 - Line_break [deezer-1].flac"),
            PathHelper.BuildTrackPath(Root, "Tab\there", "Example Album", "Line\nbreak", 1, ".flac", "deezer", "1"));
    }

    [Theory]
    [InlineData("CON", "CON_.flac")]
    [InlineData("nul", "nul_.flac")]
    [InlineData("CON.flac", "CON_.flac")]
    [InlineData("Aux.mp3", "Aux_.mp3.flac")]
    [InlineData("COM1", "COM1_.flac")]
    [InlineData("LPT9", "LPT9_.flac")]
    [InlineData("COM0", "COM0.flac")]
    [InlineData("CONTROL", "CONTROL.flac")]
    [InlineData("Con Te Partirò", "Con Te Partirò.flac")]
    public void ManagedNames_AvoidWindowsDeviceNames(string title, string expected)
    {
        Assert.Equal(Path.Combine("PRN_", expected), ManagedPathTemplate.Render("{artist}/{title}", new(title, "PRN")));
    }

    [Fact]
    public void CacheNames_AvoidWindowsDeviceNames()
    {
        Assert.Equal(Path.Combine(Root, "AUX_", "NUL_", "CON_.flac"), PathHelper.BuildTrackPath(Root, "AUX", "NUL", "CON", null, ".flac"));
        Assert.Equal(Path.Combine(Root, "LPT1_.tar", "Album", "01 - CON [deezer-1].flac"),
            PathHelper.BuildTrackPath(Root, "LPT1.tar", "Album", "CON", 1, ".flac", "deezer", "1"));
    }

    [Fact]
    public void PromotionNames_AvoidWindowsDeviceNames()
    {
        var result = PromotionNaming.Render(PromotionProfile.DefaultNamingScript,
            PromotionSongFields.FromSong(new Song { Artist = "CON", Album = "nul.tar", Title = "Song", Track = 1, Year = 2024 }));
        Assert.Equal("_CON/_nul.tar (2024)/01 - Song.flac", result.RelativePath);
    }

    // JSON escapes every unusual character, so a printed failure names the exact code points.
    private static string Describe(Song song) => System.Text.Json.JsonSerializer.Serialize(new
    {
        song.Artist,
        song.AlbumArtist,
        song.Album,
        song.Title,
        song.Year,
        song.Track,
        song.DiscNumber,
        song.TotalDiscs,
        song.Container
    });

    // Cache names live on the server's own Linux disk and keep a ":" as written; library and kept names may sit on a
    // share and never do.
    private static void AssertPortableSegments(IEnumerable<string> segments, bool colonAllowed = false)
    {
        foreach (var segment in segments)
        {
            Assert.NotEqual("", segment);
            Assert.NotEqual(".", segment);
            Assert.NotEqual("..", segment);
            Assert.True(Encoding.UTF8.GetByteCount(segment) <= 255, segment);
            Assert.DoesNotContain(segment, character => char.IsControl(character) || character is '/' or '\\' or '\0' ||
                character == ':' && !colonAllowed);
            Assert.False(IsWindowsReserved(segment), segment);
        }
    }

    // Windows refuses these device names as a file or folder name, with or without an extension.
    private static bool IsWindowsReserved(string segment)
    {
        var stem = segment.Split('.')[0].TrimEnd(' ', '.').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" or "CLOCK$" ||
               stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
               stem[3] is >= '1' and <= '9' or '¹' or '²' or '³';
    }
}
