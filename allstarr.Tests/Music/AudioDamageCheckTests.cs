using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using allstarr.Core.Music;

namespace allstarr.Tests;

/// <summary>Twenty seconds of generated noise in each format, intact and then damaged at a known place.</summary>
public sealed class AudioDamageCheckTests : IDisposable
{
    private const int Seconds = 20;
    private readonly string _directory = Directory.CreateTempSubdirectory("allstarr-damage-").FullName;
    private readonly AudioDamageCheck _check = new();

    public void Dispose() => Directory.Delete(_directory, true);

    [MediaToolsTheory]
    [InlineData("flac")]
    [InlineData("alac")]
    [InlineData("aac")]
    [InlineData("aac-indexed-first")]
    [InlineData("mp3")]
    [InlineData("mp3-variable")]
    [InlineData("mp3-uncounted")]
    [InlineData("opus")]
    [InlineData("vorbis")]
    public async Task IntactFilesAreNotMarked(string format)
    {
        var result = await _check.CheckAsync(await EncodeAsync(format), default);

        Assert.Equal(AudioDamageState.Ok, result.State);
        Assert.Empty(result.Ranges);
    }

    [MediaToolsTheory]
    [InlineData("flac")]
    [InlineData("alac")]
    [InlineData("aac")]
    [InlineData("mp3")]
    [InlineData("mp3-variable")]
    public async Task AHoleInTheMiddleIsFoundWithinATenthOfASecond(string format)
    {
        var path = await EncodeAsync(format);
        Overwrite(path, 0.40, 0.55);

        var range = Assert.Single(await DamagedAsync(path));

        Assert.InRange(range.StartMs, 7900, 8100);
        Assert.InRange(range.EndMs, 10900, 11100);
    }

    [MediaToolsTheory]
    [InlineData("opus")]
    [InlineData("vorbis")]
    public async Task AHoleInAnOggFileIsFoundToThePage(string format)
    {
        var path = await EncodeAsync(format);
        Overwrite(path, 0.40, 0.55);

        var range = Assert.Single(await DamagedAsync(path));

        Assert.InRange(range.StartMs, 6900, 8100);
        Assert.InRange(range.EndMs, 10900, 12100);
    }

    [MediaToolsFact]
    public async Task SeparateHolesAreSeparateRangesAndNeighboursAreOne()
    {
        var path = await EncodeAsync("flac");
        Overwrite(path, 0.10, 0.12);
        Overwrite(path, 0.13, 0.15);
        Overwrite(path, 0.70, 0.71);

        var ranges = await DamagedAsync(path);

        Assert.Equal(2, ranges.Count);
        Assert.InRange(ranges[0].StartMs, 1900, 2100);
        Assert.InRange(ranges[0].EndMs, 2900, 3100);
        Assert.InRange(ranges[1].StartMs, 13900, 14100);
        Assert.InRange(ranges[1].EndMs, 14100, 14300);
    }

    [MediaToolsTheory]
    [InlineData("flac")]
    [InlineData("aac-indexed-first")]
    [InlineData("mp3")]
    public async Task AFileCutShortIsDamagedToTheEndItsHeadersClaim(string format)
    {
        var path = await EncodeAsync(format);
        Cut(path, 0.6);

        var range = Assert.Single(await DamagedAsync(path));

        Assert.InRange(range.StartMs, 11900, 12100);
        Assert.InRange(range.EndMs, 19900, 20100);
    }

    [MediaToolsTheory]
    [InlineData("aac")]
    [InlineData("opus")]
    [InlineData("mp3-uncounted")]
    public async Task ACutFileThatNeverSaysHowLongItIsIsNotMarked(string format)
    {
        // Without its index (an M4A that ends in one), a length (Ogg) or a frame count (MP3) nothing says what is gone.
        var path = await EncodeAsync(format);
        Cut(path, 0.6);

        Assert.NotEqual(AudioDamageState.Damaged, (await _check.CheckAsync(path, default)).State);
    }

    [MediaToolsTheory]
    [InlineData("flac")]
    [InlineData("mp3")]
    [InlineData("mp3-variable")]
    public async Task TagsAfterTheAudioAreNotDamage(string format)
    {
        var path = await EncodeAsync(format);
        await using (var file = new FileStream(path, FileMode.Append))
        {
            await file.WriteAsync(ApeTag());
            await file.WriteAsync(OldTag());
        }

        Assert.Equal(AudioDamageState.Ok, (await _check.CheckAsync(path, default)).State);
    }

    [MediaToolsFact]
    public async Task ASongShortenedWithoutReencodingIsNotDamaged()
    {
        // The copy keeps the old length in its header but ends on a whole frame.
        var path = await EncodeAsync("flac");
        var shorter = Path.Combine(_directory, "shorter.flac");
        await RunAsync("-i", path, "-t", "12", "-c", "copy", shorter);

        Assert.NotEqual(AudioDamageState.Damaged, (await _check.CheckAsync(shorter, default)).State);
    }

    [MediaToolsFact]
    public async Task TwoMp3FilesJoinedEndToEndAreNotDamaged()
    {
        var first = await EncodeAsync("mp3-variable");
        var joined = Path.Combine(_directory, "joined.mp3");
        byte[] both = [.. await File.ReadAllBytesAsync(first), .. OldTag(), .. await File.ReadAllBytesAsync(first)];
        await File.WriteAllBytesAsync(joined, both);

        Assert.NotEqual(AudioDamageState.Damaged, (await _check.CheckAsync(joined, default)).State);
    }

    [MediaToolsFact]
    public async Task UnreadableBytesInAnMp3WithoutACountAreNotMarked()
    {
        var path = await EncodeAsync("mp3-uncounted");
        Overwrite(path, 0.40, 0.55);

        Assert.Equal(AudioDamageState.Unknown, (await _check.CheckAsync(path, default)).State);
    }

    [MediaToolsFact]
    public async Task AReadThatTakesTooLongSaysNothingAboutTheFile()
    {
        var path = await EncodeAsync("flac");
        Overwrite(path, 0.40, 0.55);

        Assert.Equal(AudioDamageState.Unknown, (await new AudioDamageCheck { Limit = TimeSpan.Zero }.CheckAsync(path, default)).State);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _check.CheckAsync(path, new CancellationToken(true)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RawSamplesAreDamagedOnlyWhenTheHeaderClaimsMore(bool aiff)
    {
        byte[] Samples(int present) => aiff ? Aiff(Seconds, present) : Wave(Seconds, present);
        var path = Path.Combine(_directory, "samples");
        await File.WriteAllBytesAsync(path, Samples(Seconds));
        Assert.Equal(AudioDamageState.Ok, (await _check.CheckAsync(path, default)).State);

        await File.WriteAllBytesAsync(path, Samples(12));

        Assert.Equal(new AudioDamageRange(12000, 20000), Assert.Single(await DamagedAsync(path)));
    }

    [Fact]
    public async Task ALengthARecorderNeverFilledInIsNotDamage()
    {
        var wave = Wave(Seconds, Seconds);
        BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(40), uint.MaxValue);
        var path = Path.Combine(_directory, "stream.wav");
        await File.WriteAllBytesAsync(path, wave);

        Assert.Equal(AudioDamageState.Unknown, (await _check.CheckAsync(path, default)).State);
    }

    [Fact]
    public async Task AFileOfAnotherKindIsUnknownAndAMissingOneCannotBeRead()
    {
        var path = Path.Combine(_directory, "notes.mp3");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("Not a song at all. ", 5000)));

        Assert.Equal(AudioDamageState.Unknown, (await _check.CheckAsync(path, default)).State);
        await Assert.ThrowsAnyAsync<IOException>(() => _check.CheckAsync(Path.Combine(_directory, "missing.flac"), default));
    }

    /// <summary>A WAV file whose header promises <paramref name="claimed"/> seconds and that holds <paramref name="present"/>.</summary>
    internal static byte[] Wave(int claimed, int present)
    {
        const int rate = 8000, second = rate * 2;
        var file = new byte[44 + present * second];
        var head = file.AsSpan();
        "RIFF"u8.CopyTo(head);
        BinaryPrimitives.WriteInt32LittleEndian(head[4..], 36 + claimed * second);
        "WAVEfmt "u8.CopyTo(head[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(head[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(head[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(head[22..], 1);
        BinaryPrimitives.WriteInt32LittleEndian(head[24..], rate);
        BinaryPrimitives.WriteInt32LittleEndian(head[28..], second);
        BinaryPrimitives.WriteInt16LittleEndian(head[32..], 2);
        BinaryPrimitives.WriteInt16LittleEndian(head[34..], 16);
        "data"u8.CopyTo(head[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(head[40..], claimed * second);
        return file;
    }

    private static byte[] Aiff(int claimed, int present)
    {
        const int rate = 8000, second = rate * 2;
        var file = new byte[54 + present * second];
        var head = file.AsSpan();
        "FORM"u8.CopyTo(head);
        BinaryPrimitives.WriteInt32BigEndian(head[4..], 46 + claimed * second);
        "AIFFCOMM"u8.CopyTo(head[8..]);
        BinaryPrimitives.WriteInt32BigEndian(head[16..], 18);
        BinaryPrimitives.WriteInt16BigEndian(head[20..], 1);
        BinaryPrimitives.WriteInt32BigEndian(head[22..], claimed * rate);
        BinaryPrimitives.WriteInt16BigEndian(head[26..], 16);
        // 8000 as an 80-bit number: 1.953125 times two to the twelfth.
        BinaryPrimitives.WriteInt16BigEndian(head[28..], 16383 + 12);
        BinaryPrimitives.WriteUInt64BigEndian(head[30..], 0xFA00000000000000);
        "SSND"u8.CopyTo(head[38..]);
        BinaryPrimitives.WriteInt32BigEndian(head[42..], 8 + claimed * second);
        return file;
    }

    private async Task<IReadOnlyList<AudioDamageRange>> DamagedAsync(string path)
    {
        var result = await _check.CheckAsync(path, default);
        Assert.Equal(AudioDamageState.Damaged, result.State);
        return result.Ranges;
    }

    // Noise fills every frame about equally, so a place in the file is the same place in the song.
    private async Task<string> EncodeAsync(string format)
    {
        (string Extension, string[] Arguments) output = format switch
        {
            "flac" => ("flac", ["-c:a", "flac", "-sample_fmt", "s16", "-frame_size", "1152"]),
            "alac" => ("m4a", ["-c:a", "alac", "-ar", "96000"]),
            "aac" => ("m4a", ["-c:a", "aac", "-b:a", "128k"]),
            "aac-indexed-first" => ("m4a", ["-c:a", "aac", "-b:a", "128k", "-movflags", "+faststart"]),
            "mp3" => ("mp3", ["-c:a", "libmp3lame", "-b:a", "128k", "-id3v2_version", "0"]),
            "mp3-variable" => ("mp3", ["-c:a", "libmp3lame", "-q:a", "4", "-metadata", "title=Fixture"]),
            "mp3-uncounted" => ("mp3", ["-c:a", "libmp3lame", "-b:a", "128k", "-write_xing", "0"]),
            "opus" => ("opus", ["-c:a", "libopus", "-b:a", "96k"]),
            _ => ("ogg", ["-c:a", "libvorbis", "-q:a", "4"])
        };
        var path = Path.Combine(_directory, $"{format}.{output.Extension}");
        await RunAsync(["-f", "lavfi", "-i", $"anoisesrc=color=pink:amplitude=0.4:duration={Seconds}:sample_rate=48000:seed=7", .. output.Arguments, path]);
        return path;
    }

    private static async Task RunAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in new[] { "-v", "error", "-nostdin", "-y", "-threads", "1" }.Concat(arguments)) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var errors = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, errors);
    }

    // The same bytes each time, at a place given as a share of the audio.
    private static void Overwrite(string path, double from, double to)
    {
        var file = File.ReadAllBytes(path);
        var (start, end) = Audio(file);
        int first = start + (int)((end - start) * from), last = start + (int)((end - start) * to);
        new Random(3).NextBytes(file.AsSpan(first..last));
        File.WriteAllBytes(path, file);
    }

    private static void Cut(string path, double at)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        var whole = new byte[file.Length];
        file.ReadExactly(whole);
        var (start, end) = Audio(whole);
        file.SetLength(start + (int)((end - start) * at));
    }

    private static (int Start, int End) Audio(byte[] file)
    {
        var bytes = file.AsSpan();
        if (bytes.StartsWith("fLaC"u8))
        {
            var at = 4;
            bool last;
            do
            {
                last = (bytes[at] & 0x80) != 0;
                at += 4 + (bytes[at + 1] << 16 | bytes[at + 2] << 8 | bytes[at + 3]);
            } while (!last);
            return (at, file.Length);
        }
        if (!bytes[4..].StartsWith("ftyp"u8)) return (0, file.Length);
        for (var at = 0; ;)
        {
            var size = BinaryPrimitives.ReadInt32BigEndian(bytes[at..]);
            if (bytes[(at + 4)..].StartsWith("mdat"u8)) return (at + 8, at + size);
            at += size;
        }
    }

    private static byte[] OldTag()
    {
        var tag = new byte[128];
        Encoding.ASCII.GetBytes("TAGFixture").CopyTo(tag, 0);
        return tag;
    }

    // One field between an opening and a closing mark.
    private static byte[] ApeTag()
    {
        byte[] field = [7, 0, 0, 0, 0, 0, 0, 0, .. "Title\0Fixture"u8];
        byte[] Mark(byte flags)
        {
            var mark = new byte[32];
            "APETAGEX"u8.CopyTo(mark);
            BinaryPrimitives.WriteInt32LittleEndian(mark.AsSpan(8), 2000);
            BinaryPrimitives.WriteInt32LittleEndian(mark.AsSpan(12), field.Length + 32);
            BinaryPrimitives.WriteInt32LittleEndian(mark.AsSpan(16), 1);
            mark[23] = flags;
            return mark;
        }
        return [.. Mark(0xA0), .. field, .. Mark(0x80)];
    }
}
