using System.Text.Json;

namespace allstarr.Services.Jellyfin;

internal static class JellyfinItemArtwork
{
    // ArtistGrid's songs showed the service's mark until its covers were read, and apps keep a picture for as long as its
    // tag stays the same.
    internal static string PrimaryImageTag(string itemId, bool isLocal) => isLocal ? itemId :
        itemId.StartsWith("ext-artistgrid-", StringComparison.Ordinal) ? $"{itemId}-art-v5" : $"{itemId}-art-v3";

    // v4: an album whose source has no art shows one of its saved songs' covers instead of the source logo.
    internal const string AlbumArtRevision = "art-v4";

    internal static string AlbumImageTag(string albumId, bool isLocal) => isLocal ? albumId : $"{albumId}-{AlbumArtRevision}";

    /// <summary>The tag Allstarr gives the cover of a service's song or album, null for anything else.</summary>
    internal static string? ServiceCoverTag(string itemId, string? kind) => kind switch
    {
        "song" => PrimaryImageTag(itemId, isLocal: false),
        "album" => AlbumImageTag(itemId, isLocal: false),
        _ => null
    };

    internal static string PrimaryImageUrl(string itemId, string tag) =>
        $"/Items/{Uri.EscapeDataString(itemId)}/Images/Primary?tag={Uri.EscapeDataString(tag)}";

    internal static string? PrimaryImageUrl(JsonElement item, string itemId) =>
        PrimaryImage(item, itemId) is { } image ? PrimaryImageUrl(image.ItemId, image.Tag) : null;

    internal static string? PrimaryImageItemId(JsonElement item, string itemId) => PrimaryImage(item, itemId)?.ItemId;

    private static (string ItemId, string Tag)? PrimaryImage(JsonElement item, string itemId)
    {
        if (item.TryGetProperty("ImageTags", out var tags) && tags.ValueKind == JsonValueKind.Object &&
            Text(tags, "Primary") is { } primary && !string.IsNullOrWhiteSpace(primary))
            return (itemId, primary);
        var albumId = Text(item, "AlbumId");
        var albumTag = Text(item, "AlbumPrimaryImageTag");
        return !string.IsNullOrWhiteSpace(albumId) && !string.IsNullOrWhiteSpace(albumTag) ? (albumId, albumTag) : null;
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
