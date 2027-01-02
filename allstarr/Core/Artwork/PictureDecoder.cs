using SkiaSharp;

namespace allstarr.Core.Artwork;

/// <summary>
/// Decodes pictures that came from somewhere else. A file of a few kilobytes can claim to be 30,000 pixels wide and would need
/// gigabytes once it is unpacked, so a picture is only decoded as large as it is needed, and never above a limit.
/// </summary>
internal static class PictureDecoder
{
    /// <summary>The picture, with both sides at least as long as asked for where it has them; null when it can't be read or is too large.</summary>
    public static SKBitmap? Decode(byte[] bytes, int width, int height, int maximumPixels = MediaAssetResolver.MaximumDecodedPixels)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec == null || SizeFor(codec, width, height, maximumPixels) is not { } size) return null;
        return Decode(codec, size);
    }

    public static bool CanDecode(byte[] bytes, int width, int height, int maximumPixels = MediaAssetResolver.MaximumDecodedPixels)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        return codec != null && SizeFor(codec, width, height, maximumPixels) != null;
    }

    internal static SKBitmap? Decode(SKCodec codec, SKSizeI size) => SKBitmap.Decode(codec, new SKImageInfo(size.Width, size.Height,
        codec.Info.ColorType, codec.Info.AlphaType == SKAlphaType.Unpremul ? SKAlphaType.Premul : codec.Info.AlphaType));

    // A JPEG or WebP picture decodes straight to a smaller size, so a 5000-pixel cover asked for as a thumbnail costs a
    // sixty-fourth of the memory and can be used although it is too large to decode whole.
    internal static SKSizeI? SizeFor(SKCodec codec, int width, int height, int maximumPixels = MediaAssetResolver.MaximumDecodedPixels)
    {
        var info = codec.Info;
        if (info.Width < 1 || info.Height < 1) return null;
        var size = Enumerable.Range(1, 8).Select(eighths => codec.GetScaledDimensions(eighths / 8f))
            .FirstOrDefault(size => size.Width >= width && size.Height >= height, new(info.Width, info.Height));
        return (long)size.Width * size.Height > maximumPixels ? null : size;
    }
}
