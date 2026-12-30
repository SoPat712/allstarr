using AudioTagReader = TagLib.File;

namespace allstarr.Core.Artwork;

/// <summary>Takes the cover out of the tag an MP3 or FLAC file starts with, reading no further than that tag.</summary>
internal static class EmbeddedCover
{
    private const int StepBytes = 64 * 1024;

    /// <summary>The front cover, or null for another kind of file, a tag without one, or one over the limit.</summary>
    internal static async Task<(byte[] Bytes, string ContentType)?> ReadAsync(Stream audio, int maximumBytes, CancellationToken cancellationToken)
    {
        var bytes = new byte[StepBytes];
        var count = 0;
        while (true)
        {
            count += await audio.ReadAtLeastAsync(bytes.AsMemory(count), bytes.Length - count, throwOnEndOfStream: false, cancellationToken)
                .ConfigureAwait(false);
            var tag = TagBytes(bytes.AsSpan(0, count));
            if (tag == 0 || tag > maximumBytes + (long)StepBytes) return null;
            if (tag <= count) break;
            if (count < bytes.Length) return null;
            Array.Resize(ref bytes, (int)Math.Max(tag, count + StepBytes));
        }
        try
        {
            using var file = AudioTagReader.Create(new Start(bytes, count), bytes[0] == 'f' ? "taglib/flac" : "taglib/mp3", TagLib.ReadStyle.None);
            foreach (var picture in file.Tag.Pictures.OrderByDescending(item => item.Type == TagLib.PictureType.FrontCover))
                if (picture.Data is { Count: > 0 } data && data.Count <= maximumBytes && ImageContent.ContentType(null, data.Data) is { } type)
                    return (data.Data, type);
        }
        // A damaged tag can fail in any way inside the reader; it holds no cover then.
        catch (Exception) { }
        return null;
    }

    /// <summary>How many bytes the tag in front of the music takes as far as these bytes tell, or 0 without a tag.</summary>
    private static long TagBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 10 && bytes[..3].SequenceEqual("ID3"u8) && (bytes[6] | bytes[7] | bytes[8] | bytes[9]) < 0x80)
            return 10L + (bytes[6] << 21 | bytes[7] << 14 | bytes[8] << 7 | bytes[9]);
        if (bytes.Length < 8 || !bytes[..4].SequenceEqual("fLaC"u8)) return 0;
        long offset = 4;
        while (offset <= bytes.Length - 4)
        {
            var block = bytes[(int)offset..];
            offset += 4 + (block[1] << 16 | block[2] << 8 | block[3]);
            if ((block[0] & 128) != 0) return offset;
        }
        return offset + 4;
    }

    private sealed class Start(byte[] bytes, int count) : TagLib.File.IFileAbstraction
    {
        public string Name => "song";
        public Stream ReadStream { get; } = new MemoryStream(bytes, 0, count, writable: false);
        public Stream WriteStream => throw new NotSupportedException();
        public void CloseStream(Stream stream) { }
    }
}
