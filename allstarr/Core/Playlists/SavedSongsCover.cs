using System.Security.Cryptography;
using allstarr.Core.Storage;
using SkiaSharp;

namespace allstarr.Core.Playlists;

// A service's saved songs (Spotify's Liked Songs, Apple Music's library songs) have no cover of their own, so the
// playlist they sync into gets the one the dashboard draws for them (webui/src/lib/components/patterns/LikedSongsArt.svelte):
// a corner-to-corner gradient with a white heart at 45% of the side.
public static class SavedSongsCover
{
    public const string SourcePlaylistId = "liked-songs";
    // Change this with the picture, so every playlist that has the old one gets the new one on its next sync.
    public const string Version = "saved-songs-cover-v1";
    public const string ContentType = "image/png";
    private const int Size = 600;
    // Lucide's heart, on its 24-unit grid.
    private const string Heart = "M2 9.5a5.5 5.5 0 0 1 9.591-3.676.56.56 0 0 0 .818 0A5.49 5.49 0 0 1 22 9.5c0 2.29-1.5 4-3 5.5l-5.492 5.313a2 2 0 0 1-3 .019L5 15c-1.5-1.5-3-3.2-3-5.5";

    private static readonly Lazy<byte[]> Rendered = new(Render);
    private static readonly Lazy<string> Hash = new(() => Convert.ToHexStringLower(SHA256.HashData(Rendered.Value)));

    public static bool Applies(PlaylistLinkRecord link) =>
        string.Equals(link.SourcePlaylistId, SourcePlaylistId, StringComparison.Ordinal);

    // A copy each time, so no caller can change the picture the others send.
    public static byte[] Bytes => (byte[])Rendered.Value.Clone();
    public static string Sha256 => Hash.Value;

    private static byte[] Render()
    {
        using var bitmap = new SKBitmap(Size, Size, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        // CSS's 135° gradient on a square runs from the top-left corner to the bottom-right one.
        using (var shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(Size, Size),
                   [SKColor.Parse("#4b1fe0"), SKColor.Parse("#7a5cf0"), SKColor.Parse("#b9e4d6")], [0f, 0.45f, 1f],
                   SKShaderTileMode.Clamp))
        using (var background = new SKPaint { Shader = shader })
            canvas.DrawRect(0, 0, Size, Size, background);
        const float side = Size * 0.45f;
        const float inset = (Size - side) / 2;
        using var heart = SKPath.ParseSvgPathData(Heart);
        using var fill = new SKPaint { Color = SKColors.White, IsAntialias = true, Style = SKPaintStyle.Fill };
        canvas.Translate(inset, inset);
        canvas.Scale(side / 24f);
        canvas.DrawPath(heart, fill);
        using var image = SKImage.FromBitmap(bitmap);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }
}
