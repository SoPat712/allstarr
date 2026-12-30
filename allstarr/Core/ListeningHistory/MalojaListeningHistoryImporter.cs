using System.Text.Json;
using static allstarr.Core.ListeningHistory.ListeningHistoryExportFields;

namespace allstarr.Core.ListeningHistory;

public sealed class MalojaListeningHistoryImporter : IListeningHistoryImporter
{
    public const string ImporterRevision = "maloja-export-v1";
    private const int MaximumArtists = 64;

    public string Format => "maloja-export";
    public string SourceName => "Maloja";
    public string Revision => ImporterRevision;

    public async Task<ListeningHistoryImportScan?> ScanAsync(
        Stream source,
        ListeningHistoryImportScanContext context,
        Func<ListeningHistoryImportRow, CancellationToken, ValueTask>? onRow = null,
        CancellationToken cancellationToken = default)
    {
        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(
                source,
                new JsonDocumentOptions { MaxDepth = 16 },
                cancellationToken);
        }
        catch (JsonException)
        {
            return null;
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("scrobbles", out var scrobbles) || scrobbles.ValueKind != JsonValueKind.Array)
                return null;
            var tally = new ListeningHistoryImportTally(context, onRow);
            foreach (var element in scrobbles.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                tally.CountRow();
                if (Parse(element, tally) is { } row) await tally.AddAsync(row, cancellationToken);
            }
            return tally.ToScan(Format);
        }
    }

    private static ListeningHistoryImportRow? Parse(JsonElement element, ListeningHistoryImportTally tally)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !TryUnixTimestamp(element, "time", out var listenedAt) || !tally.IsPlausible(listenedAt) ||
            !element.TryGetProperty("track", out var track) || track.ValueKind != JsonValueKind.Object ||
            !TryString(track, "title", 500, out var title) || title == null ||
            !track.TryGetProperty("artists", out var artists) || artists.ValueKind != JsonValueKind.Array ||
            artists.GetArrayLength() is < 1 or > MaximumArtists ||
            !TryPrimaryArtist(artists, out var artist) || artist == null)
            return tally.Malformed("scrobble_invalid");
        string? album = null;
        if (track.TryGetProperty("album", out var albumElement) && albumElement.ValueKind != JsonValueKind.Null &&
            (albumElement.ValueKind != JsonValueKind.Object || !TryString(albumElement, "albumtitle", 500, out album)))
            return tally.Malformed("album_invalid");
        var sourceItemKey = SongKey(title, artist, album);
        return new(
            tally.Rows,
            "maloja",
            Hash("maloja-export"),
            sourceItemKey,
            listenedAt,
            listenedAt,
            0,
            null,
            title,
            artist,
            album,
            null,
            null,
            "Maloja",
            null,
            null,
            false,
            null,
            false,
            ListeningHistoryImportClassification.Completed,
            "maloja_scrobble");
    }

    private static bool TryPrimaryArtist(JsonElement artists, out string? value)
    {
        value = null;
        var names = new List<string>(artists.GetArrayLength());
        foreach (var element in artists.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String) return false;
            var name = element.GetString()?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 500 || name.Any(char.IsControl)) return false;
            names.Add(name);
        }
        var primary = names.FirstOrDefault(name => name.Contains(" • ", StringComparison.Ordinal)) ?? names[0];
        value = primary.Split(" • ", 2, StringSplitOptions.TrimEntries)[0];
        return value.Length > 0;
    }
}
