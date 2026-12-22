using System.Buffers.Binary;
using System.Globalization;
using Microsoft.Win32.SafeHandles;

namespace allstarr.Core.Music;

// The formats ffprobe can't be asked about: it skips unreadable MP3 and Ogg data without a word and gives raw samples no
// check at all, so their own headers are read here.
public sealed partial class AudioDamageCheck
{
    // Fewer missing frames than this is within how differently encoders count.
    private const int MinimumMpegFrames = 3;
    // How far into the audio the first MP3 frame may start; past this it is some other kind of file.
    private const int MpegSearchBytes = 64 * 1024;
    private static readonly int[] Mpeg1Bitrates = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static readonly int[] Mpeg2Bitrates = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
    private static readonly int[] MpegRates = [44100, 48000, 32000];
    private static readonly uint[] OggChecksums = OggChecksumTable();

    /// <summary>An MPEG layer III frame; <c>Kind</c> holds the header bits every frame of one stream shares.</summary>
    private readonly record struct MpegFrame(int Size, int Samples, int Rate, uint Kind);

    private readonly record struct OggPage(uint Serial, uint Sequence, long Granule, int Size, bool Last);

    private static AudioDamageResult ReadMpeg(AudioBytes file, long start, CancellationToken token)
    {
        var end = BeforeTrailingTags(file, start);
        var at = NextMpegFrames(file, start, Math.Min(end, start + MpegSearchBytes), end, null, token);
        if (at < 0 || ReadMpegFrame(file, at) is not { } kind) return AudioDamageResult.Unknown;
        // The first frame often holds the encoder's count of the frames after it instead of audio.
        var claimed = ClaimedMpegFrames(file, at, kind.Size);
        if (claimed != null) at += kind.Size;
        var audioStart = at;
        long frames = 0, unread = 0;
        var gaps = new List<(long Frame, long Bytes)>();
        var cut = false;
        while (at < end)
        {
            token.ThrowIfCancellationRequested();
            if (ReadMpegFrame(file, at) is { } frame && frame.Kind == kind.Kind)
            {
                cut = at + frame.Size > end;
                if (cut) break;
                frames++;
                at += frame.Size;
            }
            // Files joined end to end carry their tags in the middle.
            else if (TagLength(file, at) is > 0 and var tag) at += tag;
            else
            {
                var next = NextMpegFrames(file, at + 1, end, end, kind.Kind, token);
                cut = next < 0;
                if (cut) break;
                gaps.Add((frames, next - at));
                unread += next - at;
                at = next;
            }
        }
        // Without a count nothing says whether the bytes between frames ever were audio.
        if (claimed == null) return gaps.Count == 0 ? AudioDamageResult.Ok : AudioDamageResult.Unknown;

        var milliseconds = kind.Samples * 1000.0 / kind.Rate;
        var missing = claimed.Value - frames;
        if (missing <= 0 || gaps.Count == 0 && missing * milliseconds < EdgeMs) return AudioDamageResult.Ok;
        // About how many frames the unreadable bytes held, going by the rest of the song.
        var held = frames == 0 ? 0 : unread * (double)frames / Math.Max(1, at - audioStart - unread);
        double inside;
        // Other data between the frames, or a wrong count, leaves the two far apart.
        if (missing >= MinimumMpegFrames && held >= missing / 2.0 && held <= missing * 2.0) inside = missing;
        else if (cut && (missing - held) * milliseconds >= EdgeMs) inside = held;
        // A count that is too long while the last frame is whole belongs to a song that was shortened since.
        else return AudioDamageResult.Unknown;

        var holes = new List<(double Start, double End)>();
        double lost = 0;
        foreach (var gap in gaps)
        {
            var share = inside * gap.Bytes / unread;
            if (share >= 1) holes.Add(((gap.Frame + lost) * milliseconds, (gap.Frame + lost + share) * milliseconds));
            lost += share;
        }
        if (inside < missing) holes.Add(((frames + lost) * milliseconds, claimed.Value * milliseconds));
        return holes.Count > ImplausibleHoles ? AudioDamageResult.Unknown : Damaged(holes);
    }

    private static MpegFrame? ReadMpegFrame(AudioBytes file, long at)
    {
        Span<byte> bytes = stackalloc byte[4];
        if (!file.Read(at, bytes)) return null;
        var header = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        var version = header >> 19 & 3;
        int bitrate = (int)(header >> 12 & 15), rate = (int)(header >> 10 & 3);
        // Version 1 and rate 3 are reserved, layer 1 means layer III, and a free bitrate gives no frame length.
        if (header >> 21 != 0x7FF || version == 1 || (header >> 17 & 3) != 1 || bitrate is 0 or 15 || rate == 3) return null;
        var first = version == 3;
        var hertz = MpegRates[rate] >> (first ? 0 : version == 2 ? 1 : 2);
        var size = (first ? 144 : 72) * (first ? Mpeg1Bitrates : Mpeg2Bitrates)[bitrate] * 1000 / hertz + (int)(header >> 9 & 1);
        return new(size, first ? 1152 : 576, hertz, header & 0xFFFE0C00);
    }

    // Any two bytes can look like a frame header by chance; three frames that each start where the last ended do not.
    private static long NextMpegFrames(AudioBytes file, long from, long before, long end, uint? kind, CancellationToken token)
    {
        for (var at = from; at < before; at++)
        {
            if ((at - from & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
            if (Follow(at)) return at;
        }
        return -1;

        bool Follow(long at)
        {
            var wanted = kind;
            for (var count = 0; count < 3 && (count == 0 || at != end); count++)
            {
                if (ReadMpegFrame(file, at) is not { } frame || wanted is { } same && frame.Kind != same) return false;
                wanted = frame.Kind;
                at += frame.Size;
            }
            return at <= end;
        }
    }

    private static long? ClaimedMpegFrames(AudioBytes file, long at, int size)
    {
        var head = new byte[Math.Min(size, 64)];
        if (!file.Read(at, head)) return null;
        var bytes = head.AsSpan();
        var tag = bytes.IndexOf("Xing"u8);
        if (tag < 0) tag = bytes.IndexOf("Info"u8);
        uint count = 0;
        if (tag > 0 && tag + 12 <= bytes.Length)
            count = (bytes[tag + 7] & 1) != 0 ? BinaryPrimitives.ReadUInt32BigEndian(bytes[(tag + 8)..]) : 0;
        else if (bytes.Length >= 54 && bytes[36..40].SequenceEqual("VBRI"u8))
            count = BinaryPrimitives.ReadUInt32BigEndian(bytes[50..]);
        return count == 0 ? null : count;
    }

    private static long AfterLeadingTags(AudioBytes file)
    {
        long at = 0;
        while (TagLength(file, at) is > 0 and var length && at + length < file.Length) at += length;
        return at;
    }

    // An ID3 or APE tag that starts here.
    private static long TagLength(AudioBytes file, long at)
    {
        Span<byte> head = stackalloc byte[24];
        if (!file.Read(at, head)) return 0;
        if (head.StartsWith("ID3"u8) && ((head[6] | head[7] | head[8] | head[9]) & 0x80) == 0)
            return 10 + (head[6] << 21 | head[7] << 14 | head[8] << 7 | head[9]) + ((head[5] & 0x10) != 0 ? 10 : 0);
        if (head.StartsWith("TAG"u8)) return 128;
        if (!head.StartsWith("APETAGEX"u8)) return 0;
        // The same mark opens and closes an APE tag; only the opening one is followed by the tag's contents.
        return (head[23] & 0x20) != 0 ? 32L + BinaryPrimitives.ReadUInt32LittleEndian(head[12..]) : 32;
    }

    private static long BeforeTrailingTags(AudioBytes file, long start)
    {
        var end = file.Length;
        Span<byte> foot = stackalloc byte[32];
        while (true)
        {
            var length = 0L;
            if (end - start > 128 && file.Read(end - 128, foot) && foot.StartsWith("TAG"u8)) length = 128;
            else if (end - start > 32 && file.Read(end - 32, foot))
            {
                if (foot.StartsWith("APETAGEX"u8))
                    length = BinaryPrimitives.ReadUInt32LittleEndian(foot[12..]) + ((foot[23] & 0x80) != 0 ? 32L : 0);
                else if (foot[23..].SequenceEqual("LYRICS200"u8) && int.TryParse(foot[17..23], NumberStyles.None, CultureInfo.InvariantCulture, out var lyrics)) length = lyrics + 15L;
            }
            if (length <= 0 || end - length <= start) return end;
            end -= length;
        }
    }

    private static AudioDamageResult ReadOgg(AudioBytes file, CancellationToken token)
    {
        var buffer = new byte[27 + 255 + 255 * 255];
        var holes = new List<(double Start, double End)>();
        uint? stream = null;
        uint sequence = 0;
        double rate = 0;
        long at = 0, delay = 0, heard = 0, heardBytes = 0, sinceLoss = 0;
        bool unreadable = false, lost = false, finished = false;
        while (at < file.Length)
        {
            token.ThrowIfCancellationRequested();
            if (ReadOggPage(file, at, buffer) is not { } page)
            {
                unreadable = true;
                if ((at = NextOggPage(file, at + 1, buffer, token)) < 0) break;
                continue;
            }
            if (stream == null)
            {
                var body = buffer.AsSpan((27 + buffer[26])..page.Size);
                if (body.Length >= 12 && body.StartsWith("OpusHead"u8))
                    (rate, delay) = (48000, BinaryPrimitives.ReadUInt16LittleEndian(body[10..]));
                else if (body.Length >= 16 && body.StartsWith("\u0001vorbis"u8)) rate = BinaryPrimitives.ReadUInt32LittleEndian(body[12..]);
                if (rate <= 0) return AudioDamageResult.Unknown;
                stream = page.Serial;
            }
            // More than one stream, side by side or one after another, starts its page numbers and times over.
            else if (page.Serial != stream) return AudioDamageResult.Unknown;
            // Data between two pages that follow one another was never audio.
            else if (unreadable && page.Sequence != sequence + 1)
            {
                // Before the first audio it may be only the tags or the cover that is gone.
                if (heard == 0) return AudioDamageResult.Unknown;
                (lost, sinceLoss) = (true, 0);
            }
            unreadable = false;
            sequence = page.Sequence;
            finished |= page.Last;
            sinceLoss += page.Size;
            // A page that finishes no packet carries no time.
            if (page.Granule > 0)
            {
                if (page.Granule < heard) return AudioDamageResult.Unknown;
                if (lost)
                {
                    // The page's time is where it ends; what it holds itself follows from the song's bytes so far.
                    var own = heardBytes == 0 ? 0 : sinceLoss * (double)heard / heardBytes;
                    var until = Math.Max(heard, page.Granule - own);
                    if (until > heard) holes.Add(((heard - delay) * 1000 / rate, (until - delay) * 1000 / rate));
                    lost = false;
                }
                else heardBytes += sinceLoss;
                heard = page.Granule;
                sinceLoss = 0;
            }
            else if (heard == 0) sinceLoss = 0;
            at += page.Size;
        }
        // Unreadable bytes after the last page of a song that never said it was finished: it was cut off, and nothing
        // tells how much is gone.
        if (holes.Count == 0 && (unreadable || lost) && !finished || holes.Count > ImplausibleHoles) return AudioDamageResult.Unknown;
        return Damaged(holes);
    }

    private static OggPage? ReadOggPage(AudioBytes file, long at, byte[] buffer)
    {
        if (!file.Read(at, buffer.AsSpan(0, 27)) || !buffer.AsSpan().StartsWith("OggS"u8) || buffer[4] != 0) return null;
        int segments = buffer[26], size = 27 + segments;
        if (!file.Read(at + 27, buffer.AsSpan(27, segments))) return null;
        for (var index = 0; index < segments; index++) size += buffer[27 + index];
        if (!file.Read(at + 27 + segments, buffer.AsSpan(27 + segments, size - 27 - segments))) return null;
        uint checksum = 0;
        for (var index = 0; index < size; index++)
            checksum = checksum << 8 ^ OggChecksums[(checksum >> 24 ^ (index is >= 22 and < 26 ? 0u : buffer[index])) & 0xFF];
        var head = buffer.AsSpan(0, 27);
        return checksum != BinaryPrimitives.ReadUInt32LittleEndian(head[22..]) ? null
            : new(BinaryPrimitives.ReadUInt32LittleEndian(head[14..]), BinaryPrimitives.ReadUInt32LittleEndian(head[18..]),
                BinaryPrimitives.ReadInt64LittleEndian(head[6..]), size, (head[5] & 4) != 0);
    }

    private static long NextOggPage(AudioBytes file, long from, byte[] buffer, CancellationToken token)
    {
        Span<byte> mark = stackalloc byte[4];
        for (var at = from; file.Read(at, mark); at++)
        {
            if ((at - from & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
            if (mark.SequenceEqual("OggS"u8) && ReadOggPage(file, at, buffer) != null) return at;
        }
        return -1;
    }

    private static uint[] OggChecksumTable()
    {
        var table = new uint[256];
        for (uint index = 0; index < 256; index++)
        {
            var value = index << 24;
            for (var bit = 0; bit < 8; bit++) value = (value & 0x80000000) != 0 ? value << 1 ^ 0x04C11DB7 : value << 1;
            table[index] = value;
        }
        return table;
    }

    private static AudioDamageResult ReadWave(AudioBytes file)
    {
        Span<byte> chunk = stackalloc byte[8], format = stackalloc byte[12];
        uint bytesPerSecond = 0;
        for (long at = 12; file.Read(at, chunk);)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            if (chunk.StartsWith("fmt "u8) && file.Read(at + 8, format) &&
                BinaryPrimitives.ReadUInt16LittleEndian(format) is 1 or 3 or 0xFFFE)
                bytesPerSecond = BinaryPrimitives.ReadUInt32LittleEndian(format[8..]);
            if (chunk.StartsWith("data"u8)) return ReadSamples(file, at + 8, size, bytesPerSecond);
            at += 8L + size + (size & 1);
        }
        return AudioDamageResult.Unknown;
    }

    private static AudioDamageResult ReadAiff(AudioBytes file)
    {
        Span<byte> chunk = stackalloc byte[8], format = stackalloc byte[22];
        double bytesPerSecond = 0;
        (long Start, long Size)? samples = null;
        for (long at = 12; file.Read(at, chunk);)
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(chunk[4..]);
            if (chunk.StartsWith("SSND"u8) && size >= 8) samples = (at + 16, size - 8L);
            // A compressed AIFC names its codec after the plain fields; only its uncompressed kinds can be counted.
            else if (chunk.StartsWith("COMM"u8) && size >= 18 && file.Read(at + 8, format[..(size >= 22 ? 22 : 18)]) &&
                (size < 22 || format[18..].SequenceEqual("NONE"u8) || format[18..].SequenceEqual("sowt"u8) || format[18..].SequenceEqual("twos"u8)))
            {
                var hertz = Math.ScaleB(BinaryPrimitives.ReadUInt64BigEndian(format[10..]),
                    (BinaryPrimitives.ReadUInt16BigEndian(format[8..]) & 0x7FFF) - 16383 - 63);
                bytesPerSecond = hertz * BinaryPrimitives.ReadUInt16BigEndian(format) * ((BinaryPrimitives.ReadUInt16BigEndian(format[6..]) + 7) / 8);
            }
            if (samples is { } found && bytesPerSecond > 0) return ReadSamples(file, found.Start, found.Size, bytesPerSecond);
            at += 8L + size + (size & 1);
        }
        return AudioDamageResult.Unknown;
    }

    private static AudioDamageResult ReadSamples(AudioBytes file, long start, long claimed, double bytesPerSecond)
    {
        // A recorder that never learned the length leaves zero or a number near the field's limit.
        if (claimed == 0 || claimed >= 0x7FFF0000 || !(bytesPerSecond > 0)) return AudioDamageResult.Unknown;
        double present = file.Length - start, milliseconds = 1000 / bytesPerSecond;
        return (claimed - present) * milliseconds >= EdgeMs ? Damaged([(present * milliseconds, claimed * milliseconds)]) : AudioDamageResult.Ok;
    }

    // True when the MP4's audio data claims more bytes than the file holds.
    private static bool AtomsCutShort(AudioBytes file)
    {
        Span<byte> atom = stackalloc byte[16];
        for (long at = 0; file.Read(at, atom[..8]);)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(atom);
            if (size == 1) size = file.Read(at, atom) ? BinaryPrimitives.ReadInt64BigEndian(atom[8..]) : 0;
            // Zero means "to the end of the file"; anything under a header is not an atom.
            if (size < 8) return false;
            if (size > file.Length - at) return atom[4..8].SequenceEqual("mdat"u8);
            at += size;
        }
        return false;
    }

    /// <summary>A file read by position, in blocks, sharing it with whatever else is using it.</summary>
    private sealed class AudioBytes(string path) : IDisposable
    {
        private readonly SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        private readonly byte[] block = new byte[64 * 1024];
        private long blockStart;
        private int blockLength;

        public long Length => RandomAccess.GetLength(handle);

        /// <summary>Fills <paramref name="into"/> from a position; false when the file ends first.</summary>
        public bool Read(long at, Span<byte> into)
        {
            while (into.Length > 0)
            {
                if (at < blockStart || at >= blockStart + blockLength)
                {
                    blockLength = RandomAccess.Read(handle, block, at);
                    blockStart = at;
                    if (blockLength == 0) return false;
                }
                var part = block.AsSpan((int)(at - blockStart), Math.Min(into.Length, (int)(blockStart + blockLength - at)));
                part.CopyTo(into);
                into = into[part.Length..];
                at += part.Length;
            }
            return true;
        }

        public void Dispose() => handle.Dispose();
    }
}
