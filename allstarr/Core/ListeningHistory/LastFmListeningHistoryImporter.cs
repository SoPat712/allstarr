using System.Globalization;
using System.Text.Json;
using static allstarr.Core.ListeningHistory.ListeningHistoryExportFields;

namespace allstarr.Core.ListeningHistory;

public sealed class LastFmListeningHistoryImporter : IListeningHistoryImporter
{
    public const string ImporterRevision = "lastfm-recent-tracks-v1";
    private static readonly JsonSerializerOptions JsonOptions = new() { MaxDepth = 16 };

    public string Format => "lastfm-recent-tracks";
    public string SourceName => "Last.fm";
    public string Revision => ImporterRevision;

    public async Task<ListeningHistoryImportScan?> ScanAsync(
        Stream source,
        ListeningHistoryImportScanContext context,
        Func<ListeningHistoryImportRow, CancellationToken, ValueTask>? onRow = null,
        CancellationToken cancellationToken = default)
    {
        var tally = new ListeningHistoryImportTally(context, onRow);
        try
        {
            await foreach (var page in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(
                               source, JsonOptions, cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (page.ValueKind != JsonValueKind.Object ||
                    !page.TryGetProperty("track", out var tracks) || tracks.ValueKind != JsonValueKind.Array)
                {
                    if (tally.Recognized) tally.Malformed("schema_mismatch_page");
                    continue;
                }
                tally.Recognize();
                foreach (var element in tracks.EnumerateArray())
                {
                    tally.CountRow();
                    if (Parse(element, tally) is { } row) await tally.AddAsync(row, cancellationToken);
                }
            }
        }
        catch (JsonException exception)
        {
            if (!tally.Recognized) return null;
            throw new ListeningHistoryImportException(
                "history_import_json_invalid",
                "The Last.fm history file contains invalid JSON.",
                exception);
        }
        if (!tally.Recognized) return null;
        // The export covers one account, even when it holds no plays.
        return tally.ToScan(Format) with { SourceUserCount = 1 };
    }

    private static ListeningHistoryImportRow? Parse(JsonElement element, ListeningHistoryImportTally tally)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !TryString(element, "name", 500, out var title) ||
            !TryItemName(element, "artist", out var artist) ||
            !TryItemName(element, "album", out var album) ||
            !TryString(element, "mbid", 36, out var rawRecordingMbid))
            return tally.Malformed("malformed_field");
        if (title == null || artist == null) return tally.Malformed("missing_track_metadata");
        if (!TryTimestamp(element, out var listenedAt))
            return IsNowPlaying(element) ? tally.NowPlaying() : tally.Malformed("timestamp_invalid");
        if (!tally.IsPlausible(listenedAt))
            return tally.Malformed("timestamp_invalid");

        var recordingMbid = RecordingMbid(rawRecordingMbid);
        var sourceItemKey = recordingMbid ?? SongKey(title, artist, album);
        return new(
            tally.Rows,
            "lastfm",
            Hash("lastfm-export"),
            sourceItemKey,
            listenedAt,
            listenedAt,
            0,
            null,
            title,
            artist,
            album,
            null,
            recordingMbid,
            "Last.fm",
            null,
            null,
            false,
            null,
            false,
            ListeningHistoryImportClassification.Completed,
            "lastfm_scrobble");
    }

    private static bool TryItemName(JsonElement element, string name, out string? text)
    {
        text = null;
        if (!element.TryGetProperty(name, out var item) || item.ValueKind == JsonValueKind.Null) return true;
        return item.ValueKind == JsonValueKind.Object &&
               TryString(item, "#text", 500, out text) && TryString(item, "mbid", 36, out _);
    }

    private static bool TryTimestamp(JsonElement element, out DateTimeOffset value)
    {
        value = default;
        if (!element.TryGetProperty("date", out var date) || date.ValueKind != JsonValueKind.Object) return false;
        if (date.TryGetProperty("uts", out var unix) && unix.ValueKind == JsonValueKind.String &&
            long.TryParse(unix.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return TryUnixTimestamp(seconds, out value);
        return date.TryGetProperty("#text", out var text) && text.ValueKind == JsonValueKind.String &&
               DateTimeOffset.TryParseExact(
                   text.GetString(),
                   "dd MMM yyyy, HH:mm",
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                   out value);
    }

    private static bool IsNowPlaying(JsonElement element) =>
        element.TryGetProperty("@attr", out var attributes) && attributes.ValueKind == JsonValueKind.Object &&
        attributes.TryGetProperty("nowplaying", out var nowPlaying) && nowPlaying.ValueKind == JsonValueKind.String &&
        string.Equals(nowPlaying.GetString(), "true", StringComparison.OrdinalIgnoreCase);
}
