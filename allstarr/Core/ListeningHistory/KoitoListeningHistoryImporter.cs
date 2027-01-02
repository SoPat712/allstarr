using System.Globalization;
using System.Text.Json;
using static allstarr.Core.ListeningHistory.ListeningHistoryExportFields;

namespace allstarr.Core.ListeningHistory;

public sealed class KoitoListeningHistoryImporter : IListeningHistoryImporter
{
    public const string ImporterRevision = "koito-export-v1";
    private const long MaximumDurationSeconds = 24 * 60 * 60;
    private const int MaximumAliases = 64;
    private const int MaximumArtists = 64;

    public string Format => "koito-export-v1";
    public string SourceName => "Koito";
    public string Revision => ImporterRevision;

    public async Task<ListeningHistoryImportScan?> ScanAsync(
        Stream source,
        ListeningHistoryImportScanContext context,
        Func<ListeningHistoryImportRow, CancellationToken, ValueTask>? onRow = null,
        CancellationToken cancellationToken = default)
    {
        // Koito writes its version and the user before the listens.
        var listens = new JsonRecords(source, "listens");
        var tally = new ListeningHistoryImportTally(context, onRow);
        string? sourceUserKey = null;
        try
        {
            await foreach (var element in listens.ReadAsync(cancellationToken))
            {
                if (listens.Header("version") == null) return null;
                sourceUserKey ??= SourceUserKey(listens);
                cancellationToken.ThrowIfCancellationRequested();
                tally.CountRow();
                if (Parse(element, sourceUserKey, tally) is { } row) await tally.AddAsync(row, cancellationToken);
            }
        }
        catch (JsonException exception)
        {
            if (tally.Rows == 0) return null;
            throw new ListeningHistoryImportException("history_import_json_invalid", "The Koito export contains invalid JSON.", exception);
        }
        if (!listens.Found || listens.Header("version") == null) return null;
        if (sourceUserKey == null) _ = SourceUserKey(listens);
        return tally.ToScan(Format);
    }

    private static string SourceUserKey(JsonRecords export)
    {
        if (export.Header("version") != "1")
            throw new ListeningHistoryImportException(
                "history_import_version_unsupported",
                "This Koito export version is not supported.");
        var user = export.Header("user")?.Trim();
        if (user != null && (user.Length > 200 || user.Any(char.IsControl)))
            throw new ListeningHistoryImportException(
                "history_import_schema_invalid",
                "The Koito export user is invalid.");
        return Hash(string.IsNullOrEmpty(user) ? "koito-export" : user);
    }

    private static ListeningHistoryImportRow? Parse(JsonElement element, string sourceUserKey, ListeningHistoryImportTally tally)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !TryTimestamp(element, "listened_at", out var listenedAt) ||
            !tally.IsPlausible(listenedAt) ||
            !TryString(element, "client", 200, out var client) ||
            !element.TryGetProperty("track", out var track) || track.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty("artists", out var artists) || artists.ValueKind != JsonValueKind.Array ||
            artists.GetArrayLength() is < 1 or > MaximumArtists)
            return tally.Malformed("listen_invalid");
        if (!TryPrimaryAlias(track, out var title) ||
            !TryPrimaryArtist(artists, out var artist) || title == null || artist == null)
            return tally.Malformed("missing_track_metadata");
        string? album = null;
        if (element.TryGetProperty("album", out var albumElement) && albumElement.ValueKind != JsonValueKind.Null &&
            (albumElement.ValueKind != JsonValueKind.Object || !TryPrimaryAlias(albumElement, out album)))
            return tally.Malformed("album_invalid");
        if (!TryString(track, "mbid", 36, out var rawMbid) ||
            !track.TryGetProperty("duration", out var duration) || duration.ValueKind != JsonValueKind.Number ||
            !duration.TryGetInt64(out var durationSeconds) || durationSeconds is < 0 or > MaximumDurationSeconds)
            return tally.Malformed("track_invalid");

        var recordingMbid = RecordingMbid(rawMbid);
        var sourceItemKey = recordingMbid ?? SongKey(title, artist, album);
        return new(
            tally.Rows,
            "koito",
            sourceUserKey,
            sourceItemKey,
            listenedAt,
            listenedAt,
            0,
            durationSeconds * 1000,
            title,
            artist,
            album,
            null,
            recordingMbid,
            client ?? "Koito",
            null,
            null,
            false,
            null,
            false,
            ListeningHistoryImportClassification.Completed,
            "koito_scrobble");
    }

    private static bool TryPrimaryArtist(JsonElement artists, out string? value)
    {
        value = null;
        JsonElement? fallback = null;
        foreach (var artist in artists.EnumerateArray())
        {
            if (artist.ValueKind != JsonValueKind.Object) return false;
            fallback ??= artist;
            if (artist.TryGetProperty("is_primary", out var primary) && primary.ValueKind == JsonValueKind.True)
            {
                return TryPrimaryAlias(artist, out value);
            }
        }
        return fallback.HasValue && TryPrimaryAlias(fallback.Value, out value);
    }

    private static bool TryPrimaryAlias(JsonElement item, out string? value)
    {
        value = null;
        if (!item.TryGetProperty("aliases", out var aliases) || aliases.ValueKind != JsonValueKind.Array ||
            aliases.GetArrayLength() is < 1 or > MaximumAliases)
            return false;
        string? fallback = null;
        foreach (var alias in aliases.EnumerateArray())
        {
            if (alias.ValueKind != JsonValueKind.Object || !TryString(alias, "alias", 500, out var text) || text == null)
                return false;
            fallback ??= text;
            if (alias.TryGetProperty("is_primary", out var primary) && primary.ValueKind == JsonValueKind.True)
            {
                value = text;
                return true;
            }
        }
        value = fallback;
        return true;
    }

    private static bool TryTimestamp(JsonElement element, string name, out DateTimeOffset value)
    {
        value = default;
        return element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String &&
               DateTimeOffset.TryParseExact(
                   property.GetString(),
                   ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"],
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                   out value);
    }
}
