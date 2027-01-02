using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using static allstarr.Core.ListeningHistory.ListeningHistoryExportFields;

namespace allstarr.Core.ListeningHistory;

/// <summary>
/// Spotify's basic account export (StreamingHistory_music_*.json, or StreamingHistory*.json in older exports): artist,
/// title, the minute the song ended and how long it played, with no ids. Plays under 30 seconds count as skipped.
/// </summary>
public sealed class SpotifyBasicListeningHistoryImporter : JsonArrayListeningHistoryImporter
{
    public const string FormatName = "spotify-basic-streaming-history";
    private const long MaximumMillisecondsPlayed = 24L * 60 * 60 * 1000;
    public override string Format => FormatName;
    public override string SourceName => "Spotify";
    public override string Revision => "spotify-basic-streaming-history-v1";

    protected override bool WantsEntry(string name) =>
        name.StartsWith("StreamingHistory", StringComparison.OrdinalIgnoreCase) &&
        !name.StartsWith("StreamingHistory_podcast", StringComparison.OrdinalIgnoreCase) &&
        !name.StartsWith("StreamingHistory_video", StringComparison.OrdinalIgnoreCase) &&
        name.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

    protected override bool LooksLike(JsonElement element) =>
        element.TryGetProperty("endTime", out _) && element.TryGetProperty("msPlayed", out _) &&
        element.TryGetProperty("trackName", out _) && !element.TryGetProperty("ts", out _);

    protected override ListeningHistoryImportRow? Parse(JsonElement element, ListeningHistoryImportTally tally)
    {
        if (!TryString(element, "trackName", 500, out var title) || !TryString(element, "artistName", 500, out var artist))
            return tally.Malformed("malformed_field");
        if (title == null || artist == null) return tally.Malformed("missing_track_metadata");
        if (!element.TryGetProperty("endTime", out var end) || end.ValueKind != JsonValueKind.String ||
            !DateTime.TryParseExact(end.GetString(), "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var ended))
            return tally.Malformed("timestamp_invalid");
        var listenedAt = new DateTimeOffset(ended, TimeSpan.Zero);
        if (!tally.IsPlausible(listenedAt)) return tally.Malformed("timestamp_invalid");
        if (!element.TryGetProperty("msPlayed", out var played) || played.ValueKind != JsonValueKind.Number || !played.TryGetInt64(out var milliseconds) ||
            milliseconds is < 0 or > MaximumMillisecondsPlayed)
            return tally.Malformed("milliseconds_played_invalid");
        var (classification, reason) = milliseconds >= 30_000
            ? (ListeningHistoryImportClassification.Completed, "basic_played")
            : (ListeningHistoryImportClassification.Skipped, "under_thirty_seconds");
        return new(tally.Rows, "spotify", Hash("spotify-basic"), Hash($"{title.ToUpperInvariant()}\u001f{artist.ToUpperInvariant()}"),
            listenedAt.AddMilliseconds(-milliseconds), listenedAt, milliseconds, null, title, artist, null, null, null,
            "Spotify", null, null, false, null, false, classification, reason);
    }
}

/// <summary>
/// YouTube Music plays from a Google Takeout watch history (watch-history.json). Only rows headed "YouTube Music" are
/// plays; the artist is the channel's name without " - Topic". Takeout keeps no lengths.
/// </summary>
public sealed class YouTubeMusicListeningHistoryImporter : JsonArrayListeningHistoryImporter
{
    public const string FormatName = "youtube-music-takeout";
    public override string Format => FormatName;
    public override string SourceName => "YouTube Music";
    public override string Revision => "youtube-music-takeout-v1";

    protected override bool WantsEntry(string name) => name.Equals("watch-history.json", StringComparison.OrdinalIgnoreCase);

    protected override bool LooksLike(JsonElement element) =>
        element.TryGetProperty("header", out _) && element.TryGetProperty("time", out _) && element.TryGetProperty("title", out _);

    protected override ListeningHistoryImportRow? Parse(JsonElement element, ListeningHistoryImportTally tally)
    {
        if (!TryString(element, "header", 500, out var header) || header != "YouTube Music")
            return tally.NonTrack("not_youtube_music");
        if (!TryString(element, "title", 500, out var title) || title == null) return tally.Malformed("missing_track_metadata");
        if (title.StartsWith("Watched ", StringComparison.Ordinal)) title = title[8..].Trim();
        string? artist = null;
        if (element.TryGetProperty("subtitles", out var subtitles) && subtitles.ValueKind == JsonValueKind.Array)
            foreach (var subtitle in subtitles.EnumerateArray().Take(1))
                if (subtitle.ValueKind == JsonValueKind.Object && TryString(subtitle, "name", 500, out var name)) artist = name;
        if (artist?.EndsWith(" - Topic", StringComparison.Ordinal) == true) artist = artist[..^8].Trim();
        // A removed video names no channel, so nothing says what was played.
        if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(artist)) return tally.Malformed("missing_track_metadata");
        if (!element.TryGetProperty("time", out var time) || time.ValueKind != JsonValueKind.String ||
            !DateTimeOffset.TryParse(time.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var listenedAt) ||
            !tally.IsPlausible(listenedAt))
            return tally.Malformed("timestamp_invalid");
        return new(tally.Rows, "youtube", Hash("youtube-music-takeout"), Hash($"{title.ToUpperInvariant()}\u001f{artist.ToUpperInvariant()}"),
            listenedAt, listenedAt, 0, null, title, artist, null, null, null, "YouTube Music", null, null, false, null, false,
            ListeningHistoryImportClassification.Completed, "takeout_play");
    }
}

/// <summary>Shared reading for exports that are one JSON array of plays, alone or inside a zip archive.</summary>
public abstract class JsonArrayListeningHistoryImporter : IListeningHistoryImporter
{
    private const int MaximumArchiveEntries = 4096;
    private const long MaximumExpandedBytes = 1024L * 1024 * 1024;

    public abstract string Format { get; }
    public abstract string SourceName { get; }
    public abstract string Revision { get; }
    protected abstract bool WantsEntry(string name);
    protected abstract bool LooksLike(JsonElement element);
    protected abstract ListeningHistoryImportRow? Parse(JsonElement element, ListeningHistoryImportTally tally);

    public async Task<ListeningHistoryImportScan?> ScanAsync(Stream source, ListeningHistoryImportScanContext context,
        Func<ListeningHistoryImportRow, CancellationToken, ValueTask>? onRow = null, CancellationToken cancellationToken = default)
    {
        var tally = new ListeningHistoryImportTally(context, onRow);
        try
        {
            if (await IsZipAsync(source, cancellationToken))
            {
                using var archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
                if (archive.Entries.Count > MaximumArchiveEntries) return null;
                var entries = archive.Entries.Where(entry => WantsEntry(entry.Name))
                    .OrderBy(entry => entry.FullName, StringComparer.Ordinal).ToArray();
                if (entries.Length == 0 || entries.Sum(entry => Math.Max(0, entry.Length)) > MaximumExpandedBytes) return null;
                long unpacked = 0;
                foreach (var entry in entries)
                {
                    await using var stream = new CountingStream(entry.Open(), bytes =>
                    {
                        if ((unpacked += bytes) > MaximumExpandedBytes) throw new InvalidDataException("The archive unpacks to more than allowed.");
                    });
                    await ScanRowsAsync(stream, tally, cancellationToken);
                }
            }
            else await ScanRowsAsync(source, tally, cancellationToken);
        }
        catch (JsonException exception)
        {
            if (!tally.Recognized) return null;
            throw new ListeningHistoryImportException("history_import_json_invalid", "The history file contains invalid JSON.", exception);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or NotSupportedException)
        {
            if (!tally.Recognized) return null;
            throw new ListeningHistoryImportException("history_import_archive_invalid", "The history archive is invalid or unsupported.", exception);
        }
        return tally.Recognized ? tally.ToScan(Format) : null;
    }

    private async Task ScanRowsAsync(Stream source, ListeningHistoryImportTally tally, CancellationToken cancellationToken)
    {
        await foreach (var element in new JsonRecords(source).ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            tally.CountRow();
            if (element.ValueKind != JsonValueKind.Object || !LooksLike(element))
            {
                // Rows before the first recognised one only decide whether the file is this format at all.
                if (tally.Recognized) tally.Malformed("schema_mismatch_row");
                else if (tally.Rows > 100) return;
                continue;
            }
            tally.Recognize();
            if (Parse(element, tally) is { } row) await tally.AddAsync(row, cancellationToken);
        }
    }
}
