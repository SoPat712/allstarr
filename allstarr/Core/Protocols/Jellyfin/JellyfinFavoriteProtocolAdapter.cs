using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Services.Common;

namespace allstarr.Core.Protocols.Jellyfin;

public enum FavoriteMergedSort
{
    Title,
    Artist,
    Album
}

// The words a row is sorted by, read the same way for library rows and saved streaming rows.
public sealed record FavoriteSortFields(string Id, string? Title, string? AlbumArtist, string? Artist, string? Album)
{
    public static FavoriteSortFields FromJellyfin(JsonObject item)
    {
        var albumArtist = Text(item["AlbumArtist"]) ?? FirstName(item["AlbumArtists"]);
        var artist = item["Artists"] is JsonArray artists ? artists.Select(Text).FirstOrDefault(value => value != null) : null;
        artist ??= FirstName(item["ArtistItems"]);
        var title = Text(item["Name"]);
        var album = Text(item["Album"]) ?? (Text(item["Type"]) == "MusicAlbum" ? title : null);
        return new(Text(item["Id"]) ?? string.Empty, title, albumArtist, artist, album);
    }

    private static string? FirstName(JsonNode? node) => node is JsonArray array
        ? array.OfType<JsonObject>().Select(entry => Text(entry["Name"])).FirstOrDefault(value => value != null) : null;

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;
}

public static class JellyfinFavoriteProtocolAdapter
{
    public const string FavoritedAtField = "AllstarrFavoritedAt";

    private static readonly string[] LeadingArticles = ["the", "an", "a"];

    public static FavoriteMergedSort? MergedSortFor(string sortBy)
    {
        var first = sortBy.Split(',', StringSplitOptions.TrimEntries)[0];
        if (first.Equals("SortName", StringComparison.OrdinalIgnoreCase) || first.Equals("Name", StringComparison.OrdinalIgnoreCase))
            return FavoriteMergedSort.Title;
        if (first.Equals("AlbumArtist", StringComparison.OrdinalIgnoreCase) || first.Equals("Artist", StringComparison.OrdinalIgnoreCase))
            return FavoriteMergedSort.Artist;
        if (first.Equals("Album", StringComparison.OrdinalIgnoreCase)) return FavoriteMergedSort.Album;
        return null;
    }

    public static bool IsDescending(string sortOrder) =>
        sortOrder.Split(',', StringSplitOptions.TrimEntries)[0].Equals("Descending", StringComparison.OrdinalIgnoreCase);

    public static string FormatFavoritedAt(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    // Case-insensitive, trimmed, culture-invariant, and without a leading English article, so
    // "The Beatles" files under B for library and streaming rows alike.
    public static string SortKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var text = UnicodeText.Normalize(value, NormalizationForm.FormKC).Trim();
        foreach (var article in LeadingArticles)
        {
            if (text.Length > article.Length + 1 && text.StartsWith(article, StringComparison.OrdinalIgnoreCase) &&
                char.IsWhiteSpace(text[article.Length]))
            {
                text = text[(article.Length + 1)..].TrimStart();
                break;
            }
        }
        return text.ToUpperInvariant();
    }

    public static string[] SortKeys(FavoriteSortFields fields, FavoriteMergedSort sort) => sort switch
    {
        FavoriteMergedSort.Artist => [SortKey(fields.AlbumArtist ?? fields.Artist), SortKey(fields.Album), SortKey(fields.Title)],
        FavoriteMergedSort.Album => [SortKey(fields.Album), SortKey(fields.Title)],
        _ => [SortKey(fields.Title)]
    };

    // Orders every library favourite and every saved favourite together and cuts the page from that.
    // Returns null when the native answer is not a complete item list, so the caller can fall back.
    public static JsonObject? MergeSorted(JsonDocument native,
        IReadOnlyList<(Dictionary<string, object?> Row, FavoriteSortFields Fields)> favorites,
        int start, int size, FavoriteMergedSort sort, bool descending)
    {
        if (JsonNode.Parse(native.RootElement.GetRawText()) is not JsonObject root || root["Items"] is not JsonArray nativeItems ||
            root["TotalRecordCount"] is not JsonValue count || !count.TryGetValue<long>(out var total) || nativeItems.Count < total)
            return null;
        var library = nativeItems.OfType<JsonObject>().ToArray();
        var existing = library.Select(item => item["Id"]?.ToString()).ToHashSet(StringComparer.Ordinal);
        var rows = library.Select(item => (Item: (JsonNode)item, Fields: FavoriteSortFields.FromJellyfin(item)))
            .Concat(favorites.Where(item => !existing.Contains(item.Row["Id"]?.ToString()))
                .Select(item => (Item: System.Text.Json.JsonSerializer.SerializeToNode(item.Row)!, item.Fields)))
            .Select(row => (row.Item, Keys: SortKeys(row.Fields, sort), row.Fields.Id))
            .ToList();
        rows.Sort((first, second) =>
        {
            for (var index = 0; index < first.Keys.Length; index++)
            {
                var compared = string.CompareOrdinal(first.Keys[index], second.Keys[index]);
                if (compared != 0) return compared;
            }
            return string.CompareOrdinal(first.Id, second.Id);
        });
        if (descending) rows.Reverse();
        var page = rows.Skip(start).Take(size).Select(row => (JsonNode?)row.Item.DeepClone()).ToArray();
        root["Items"] = new JsonArray(page);
        root["TotalRecordCount"] = rows.Count;
        root["StartIndex"] = start;
        return root;
    }

    public static JsonObject? Merge(JsonDocument native, IReadOnlyList<Dictionary<string, object?>> favorites,
        int start, int size, string sortBy, string sortOrder)
    {
        if (JsonNode.Parse(native.RootElement.GetRawText()) is not JsonObject root || root["Items"] is not JsonArray nativeItems ||
            root["TotalRecordCount"] is not JsonValue count || !count.TryGetValue<long>(out var total))
            return null;
        var existing = nativeItems.OfType<JsonObject>().Select(item => item["Id"]?.ToString())
            .ToHashSet(StringComparer.Ordinal);
        var added = favorites.Where(item => !existing.Contains(item["Id"]?.ToString()))
            .Select(item => System.Text.Json.JsonSerializer.SerializeToNode(item)!).ToArray();
        var sort = sortBy.Split(',')[0];
        IEnumerable<JsonNode?> page;
        if (sort.Equals("SortName", StringComparison.OrdinalIgnoreCase) || sort.Equals("Name", StringComparison.OrdinalIgnoreCase))
        {
            var rows = nativeItems.Select((item, index) => (Item: item, Native: 0, Index: index))
                .Concat(added.Select((item, index) => (Item: (JsonNode?)item, Native: 1, Index: index)));
            var descending = sortOrder.Split(',')[0].Equals("Descending", StringComparison.OrdinalIgnoreCase);
            Func<(JsonNode? Item, int Native, int Index), string?> name = row => row.Item?["SortName"]?.ToString() ?? row.Item?["Name"]?.ToString();
            var ordered = descending ? rows.OrderByDescending(name, StringComparer.OrdinalIgnoreCase) :
                rows.OrderBy(name, StringComparer.OrdinalIgnoreCase);
            page = ordered.ThenBy(row => row.Native).ThenBy(row => row.Index).Skip(start).Take(size).Select(row => row.Item);
        }
        else
        {
            var nativePage = nativeItems.Skip(start).Take(size).ToArray();
            page = nativePage;
            if ((long)start + nativePage.Length >= total)
                page = page.Concat(added.Skip((int)Math.Min(int.MaxValue, Math.Max(0L, start - total))).Take(size - nativePage.Length));
        }
        root["Items"] = new JsonArray(page.Select(item => item?.DeepClone()).ToArray());
        root["TotalRecordCount"] = total + added.Length;
        root["StartIndex"] = start;
        return root;
    }

    // Adds the time Allstarr recorded the heart to each row that has one; rows without a time are left alone.
    public static bool AddFavoritedAt(JsonObject root, IReadOnlyDictionary<string, DateTimeOffset> times)
    {
        if (times.Count == 0 || root["Items"] is not JsonArray items) return false;
        var changed = false;
        foreach (var item in items.OfType<JsonObject>())
        {
            if (item.ContainsKey(FavoritedAtField) || item["Id"] is not JsonValue id || !id.TryGetValue<string>(out var value) ||
                !times.TryGetValue(value, out var at)) continue;
            item[FavoritedAtField] = FormatFavoritedAt(at);
            changed = true;
        }
        return changed;
    }

    public static IReadOnlyList<string> RowsWithoutFavoritedAt(JsonObject root) => root["Items"] is JsonArray items
        ? items.OfType<JsonObject>().Where(item => !item.ContainsKey(FavoritedAtField))
            .Select(item => item["Id"] is JsonValue id && id.TryGetValue<string>(out var value) ? value : null)
            .OfType<string>().Distinct(StringComparer.Ordinal).ToArray()
        : [];
}
