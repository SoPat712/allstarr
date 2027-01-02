using System.Diagnostics.CodeAnalysis;

namespace allstarr.Core.Artwork;

/// <summary>Decides whether fetched artwork bytes are an image before they are served or stored.</summary>
public static class ImageContent
{
    /// <summary>Whether a declared type is that of a picture. Without one the answer is no.</summary>
    public static bool IsPicture([NotNullWhen(true)] string? declared) => declared != null && ContentType(declared, default) != null;

    /// <summary>
    /// The content type to serve, or null for anything that is not an image. A declared type must be an image type;
    /// without one, the bytes must start like a PNG, JPEG, WebP or GIF file, so whatever else an address returned
    /// is never passed on as a picture.
    /// </summary>
    public static string? ContentType(string? declared, ReadOnlySpan<byte> bytes)
    {
        if (declared != null)
            // An SVG is a document that can hold scripts, and no service has covers in it.
            return declared.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
                !declared.StartsWith("image/svg", StringComparison.OrdinalIgnoreCase) ? declared : null;
        if (bytes.Length >= 8 && bytes[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            return "image/png";
        if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8))
            return "image/webp";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";
        if (bytes.Length >= 6 && (bytes[..6].SequenceEqual("GIF87a"u8) || bytes[..6].SequenceEqual("GIF89a"u8)))
            return "image/gif";
        return null;
    }
}
