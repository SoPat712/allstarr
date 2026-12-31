using System.Buffers.Binary;

namespace allstarr.Core.Playback;

internal static class Mp4BoxHeader
{
    /// <summary>
    /// Reads the size and header length of the MP4 box that <paramref name="bytes"/> starts with; the type is always bytes
    /// 4 to 8. False when the header is cut off or the size is smaller than the header. A size of 0 means the box runs to the
    /// end of the file. The size can be larger than the bytes given, so check it before slicing.
    /// </summary>
    public static bool TryRead(ReadOnlySpan<byte> bytes, out long size, out int header)
    {
        size = 0;
        header = 8;
        if (bytes.Length < header) return false;
        size = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        if (size == 0) return true;
        if (size == 1)
        {
            header = 16;
            if (bytes.Length < header) return false;
            // A size past long.MaxValue turns negative and is refused below.
            size = BinaryPrimitives.ReadInt64BigEndian(bytes[8..]);
        }
        return size >= header;
    }
}
