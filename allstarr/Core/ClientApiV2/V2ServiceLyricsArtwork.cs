using System.Globalization;
using System.Text;
using allstarr.Core.Artwork;
using allstarr.Core.Operations;

namespace allstarr.Core.ClientApiV2;

/// <summary>
/// Covers that lyrics services show beside their search hits. The url names the service and its own picture id, never
/// a third-party address: Allstarr builds the service's image address itself, so a hit can't point the server anywhere else.
/// </summary>
public sealed class V2ServiceLyricsArtwork(IHttpClientFactory clients, IMediaAssetResolver media)
{
    public const string PathPrefix = "/allstarr/v1/search/lyrics/services/art/";
    private const int MaximumBytes = 8 * 1024 * 1024, SourceWidth = 800, MinimumWidth = 32, MaximumWidth = 2048, DefaultWidth = 600;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

    public enum State { Found, Missing, Unavailable }

    public sealed record Read(State State, ResolvedMediaAsset? Asset);

    /// <summary>The artwork for a service's own picture id, or null when the id isn't one that service uses.</summary>
    public static V2Artwork? For(string providerId, string? cover)
    {
        if (cover == null || Source(providerId, cover) == null) return null;
        var key = Convert.ToBase64String(Encoding.UTF8.GetBytes(providerId + "\n" + cover)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return new(PathPrefix + key);
    }

    /// <summary>QQ Music names an album's cover by the album's mid.</summary>
    internal static string? QqCover(string? albumMid) => albumMid is { Length: >= 8 and <= 32 } && albumMid.All(char.IsAsciiLetterOrDigit) ? albumMid : null;

    /// <summary>NetEase's cover address is its image host, a key and the picture id; the key and id are kept.</summary>
    internal static string? NetEaseCover(string? picUrl)
    {
        if (!Uri.TryCreate(picUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            !uri.Host.EndsWith(".music.126.net", StringComparison.OrdinalIgnoreCase)) return null;
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !parts[1].EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)) return null;
        var cover = parts[0] + "/" + parts[1][..^4];
        return Source("neteaselyrics", cover) == null ? null : cover;
    }

    // The service's own address for the picture at a fixed size; anything else is no picture.
    private static Uri? Source(string providerId, string cover)
    {
        if (providerId == "qqlyrics")
            return QqCover(cover) is { } mid ? new($"https://y.gtimg.cn/music/photo_new/T002R{SourceWidth}x{SourceWidth}M000{mid}.jpg") : null;
        if (providerId != "neteaselyrics") return null;
        var parts = cover.Split('/');
        if (parts.Length != 2 || parts[0].Length is < 16 or > 48 || parts[1].Length is < 1 or > 24 ||
            !parts[0].TrimEnd('=').All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_') ||
            !parts[1].All(char.IsAsciiDigit)) return null;
        return new($"https://p1.music.126.net/{parts[0]}/{parts[1]}.jpg?param={SourceWidth}y{SourceWidth}");
    }

    /// <summary>Turns an artwork key into the service and its picture id, or null for anything invalid.</summary>
    internal static (string ProviderId, string Cover)? Resolve(string key)
    {
        if (key.Length is 0 or > 200 || key.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))) return null;
        var padded = key.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
        var bytes = new byte[padded.Length];
        if (!Convert.TryFromBase64String(padded, bytes, out var written)) return null;
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes, 0, written); }
        catch (DecoderFallbackException) { return null; }
        var parts = text.Split('\n');
        return parts.Length == 2 && Source(parts[0], parts[1]) != null ? (parts[0], parts[1]) : null;
    }

    internal static int Width(string? width) =>
        int.TryParse(width, NumberStyles.None, CultureInfo.InvariantCulture, out var requested) ? Math.Clamp(requested, MinimumWidth, MaximumWidth) : DefaultWidth;

    /// <summary>The picture at the width asked for; a service that has none is missing, one that failed or was slow unavailable.</summary>
    public async Task<Read> ReadAsync(string key, string? width, CancellationToken token)
    {
        if (Resolve(key) is not { } cover) return new(State.Missing, null);
        var source = Source(cover.ProviderId, cover.Cover)!;
        var original = new MediaAssetIdentity(null, null, cover.ProviderId, "lyrics-cover", cover.Cover);
        var missing = false;
        // The service's picture is kept once; each width is made from it.
        var asset = await media.ResolveAsync(original with { Width = Width(width) }, async inner =>
        {
            var full = await media.ResolveAsync(original, async fetching =>
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(fetching);
                deadline.CancelAfter(Budget);
                try
                {
                    using var response = await clients.CreateClient(OutboundRequestGuard.MetadataHttpClientName)
                        .GetAsync(source, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                    var contentType = response.Content.Headers.ContentType?.MediaType;
                    missing = response.StatusCode == System.Net.HttpStatusCode.NotFound;
                    if (!response.IsSuccessStatusCode || contentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true ||
                        response.Content.Headers.ContentLength > MaximumBytes) return null;
                    await response.Content.LoadIntoBufferAsync(MaximumBytes, deadline.Token);
                    return new MediaAssetSource(await response.Content.ReadAsByteArrayAsync(deadline.Token), contentType);
                }
                catch (OperationCanceledException) when (!fetching.IsCancellationRequested) { return null; }
            }, MaximumBytes, inner);
            return full == null ? null : new MediaAssetSource(full.Bytes, full.ContentType);
        }, MaximumBytes, token);
        return asset != null ? new(State.Found, asset) : new(missing ? State.Missing : State.Unavailable, null);
    }
}
