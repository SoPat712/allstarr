using System.IO.Compression;
using System.Text;
using System.Text.Json;
using static allstarr.Core.ListeningHistory.ListeningHistoryExportFields;

namespace allstarr.Core.ListeningHistory;

public sealed class ListenBrainzListeningHistoryImporter : IListeningHistoryImporter
{
    public const string ImporterRevision = "listenbrainz-export-v1";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const int MaximumArchiveEntries = 1024;
    private const long MaximumEntryBytes = 128L * 1024 * 1024;
    private const long MaximumExpandedBytes = 256L * 1024 * 1024;
    private const int MaximumLineCharacters = 64 * 1024;
    private const long MaximumDurationMilliseconds = 24L * 60 * 60 * 1000;

    public string Format => "listenbrainz-export";
    public string SourceName => "ListenBrainz";
    public string Revision => ImporterRevision;

    public async Task<ListeningHistoryImportScan?> ScanAsync(
        Stream source,
        ListeningHistoryImportScanContext context,
        Func<ListeningHistoryImportRow, CancellationToken, ValueTask>? onRow = null,
        CancellationToken cancellationToken = default)
    {
        var tally = new ListeningHistoryImportTally(context, onRow);
        if (await IsZipAsync(source, cancellationToken)) await ScanArchiveAsync(source, tally, cancellationToken);
        else await ScanJsonLinesAsync(source, tally, cancellationToken);
        return tally.Recognized ? tally.ToScan(Format) : null;
    }

    private static async Task ScanArchiveAsync(Stream source, ListeningHistoryImportTally tally, CancellationToken cancellationToken)
    {
        try
        {
            using var archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
            foreach (var entry in ValidateArchive(archive).OrderBy(item => item.FullName, StringComparer.Ordinal))
            {
                await using var stream = entry.Open();
                await ScanLinesAsync(stream, tally, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or DecoderFallbackException or IOException or NotSupportedException)
        {
            throw new ListeningHistoryImportException(
                "history_import_archive_invalid",
                "The ListenBrainz export archive is invalid or unsafe.",
                exception);
        }
    }

    private static async Task ScanJsonLinesAsync(Stream source, ListeningHistoryImportTally tally, CancellationToken cancellationToken)
    {
        try
        {
            await ScanLinesAsync(source, tally, cancellationToken);
        }
        catch (DecoderFallbackException exception)
        {
            if (!tally.Recognized) return;
            throw new ListeningHistoryImportException(
                "history_import_encoding_invalid",
                "The ListenBrainz history file is not valid UTF-8.",
                exception);
        }
        // Another service's export can be one long line, or more lines than ListenBrainz has plays.
        catch (ListeningHistoryImportException) when (!tally.Recognized) { }
    }

    private static async Task ScanLinesAsync(Stream source, ListeningHistoryImportTally tally, CancellationToken cancellationToken)
    {
        // A line is only complete once all of it is in memory, so what was read since the last one is counted as it comes in.
        long sinceLastLine = 0;
        var lines = new CountingStream(source, bytes =>
        {
            if ((sinceLastLine += bytes) > MaximumLineCharacters * 4) throw LineTooLong();
        });
        using var reader = new StreamReader(lines, StrictUtf8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            sinceLastLine = 0;
            if (string.IsNullOrWhiteSpace(line)) continue;
            tally.CountRow();
            if (line.Length > MaximumLineCharacters) throw LineTooLong();

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 16 });
            }
            catch (JsonException)
            {
                tally.Unrecognized("json_invalid");
                continue;
            }
            using (document)
            {
                var element = document.RootElement;
                if (!LooksLikeListenBrainz(element))
                {
                    tally.Unrecognized("schema_mismatch_row");
                    continue;
                }
                tally.Recognize();
                if (Parse(element, tally) is { } row) await tally.AddAsync(row, cancellationToken);
            }
        }
    }

    private static ListeningHistoryImportRow? Parse(JsonElement element, ListeningHistoryImportTally tally)
    {
        if (!element.TryGetProperty("track_metadata", out var metadata) || metadata.ValueKind != JsonValueKind.Object ||
            !TryString(metadata, "track_name", 500, out var title) ||
            !TryString(metadata, "artist_name", 500, out var artist) ||
            !TryString(metadata, "release_name", 500, out var album) ||
            title == null || artist == null)
            return tally.Malformed("missing_track_metadata");
        if (!TryUnixTimestamp(element, "listened_at", out var listenedAt) || !tally.IsPlausible(listenedAt))
            return tally.Malformed("timestamp_invalid");
        if (!TryString(element, "recording_msid", 36, out var recordingMsid))
            return tally.Malformed("recording_msid_invalid");

        string? recordingMbid = null;
        string? client = null;
        long? durationMilliseconds = null;
        if (metadata.TryGetProperty("additional_info", out var additional) && additional.ValueKind != JsonValueKind.Null)
        {
            if (additional.ValueKind != JsonValueKind.Object ||
                !TryString(additional, "recording_mbid", 36, out recordingMbid) ||
                !TryString(additional, "media_player", 200, out var mediaPlayer) ||
                !TryString(additional, "submission_client", 200, out var submissionClient) ||
                !TryDuration(additional, out durationMilliseconds))
                return tally.Malformed("additional_info_invalid");
            client = mediaPlayer ?? submissionClient;
        }
        if (recordingMbid == null && metadata.TryGetProperty("mbid_mapping", out var mapping) &&
            mapping.ValueKind != JsonValueKind.Null)
        {
            if (mapping.ValueKind != JsonValueKind.Object ||
                !TryString(mapping, "recording_mbid", 36, out recordingMbid))
                return tally.Malformed("mbid_mapping_invalid");
        }
        recordingMbid = RecordingMbid(recordingMbid);
        var sourceItemKey = recordingMbid ??
                            (Guid.TryParse(recordingMsid, out var parsedMsid)
                                ? Hash(parsedMsid.ToString("D"))
                                : SongKey(title, artist, album));
        return new(
            tally.Rows,
            "listenbrainz",
            Hash("listenbrainz-export"),
            sourceItemKey,
            listenedAt,
            listenedAt,
            0,
            durationMilliseconds,
            title,
            artist,
            album,
            null,
            recordingMbid,
            client ?? "ListenBrainz",
            null,
            null,
            false,
            null,
            false,
            ListeningHistoryImportClassification.Completed,
            "listenbrainz_scrobble");
    }

    private static bool LooksLikeListenBrainz(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty("listened_at", out _) &&
        element.TryGetProperty("track_metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object &&
        (metadata.TryGetProperty("track_name", out _) || metadata.TryGetProperty("artist_name", out _));

    private static bool TryDuration(JsonElement additional, out long? milliseconds)
    {
        milliseconds = null;
        if (additional.TryGetProperty("duration_ms", out var durationMs) && durationMs.ValueKind != JsonValueKind.Null)
        {
            if (durationMs.ValueKind != JsonValueKind.Number || !durationMs.TryGetInt64(out var value) ||
                value is < 0 or > MaximumDurationMilliseconds) return false;
            milliseconds = value;
            return true;
        }
        if (!additional.TryGetProperty("duration", out var duration) || duration.ValueKind == JsonValueKind.Null) return true;
        if (duration.ValueKind != JsonValueKind.Number || !duration.TryGetInt64(out var seconds) ||
            seconds is < 0 or > MaximumDurationMilliseconds / 1000) return false;
        milliseconds = seconds * 1000;
        return true;
    }

    private static List<ZipArchiveEntry> ValidateArchive(ZipArchive archive)
    {
        if (archive.Entries.Count is < 1 or > MaximumArchiveEntries)
            throw ArchiveInvalid();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var listens = new List<ZipArchiveEntry>();
        long expandedBytes = 0;
        foreach (var entry in archive.Entries)
        {
            var segments = entry.FullName.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var unixFileType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (entry.FullName.Length is < 1 or > 240 || entry.FullName.StartsWith('/') ||
                entry.FullName.Contains('\\') || segments.Contains("..", StringComparer.Ordinal) ||
                !names.Add(entry.FullName) || entry.Length < 0 || entry.CompressedLength < 0 ||
                unixFileType == 0xA000 || entry.Length > MaximumEntryBytes ||
                entry.Length > 1024 * 1024 + entry.CompressedLength * 100)
                throw ArchiveInvalid();
            expandedBytes += entry.Length;
            if (expandedBytes > MaximumExpandedBytes) throw ArchiveInvalid();
            if (entry.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                entry.Name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase) ||
                entry.Name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ||
                entry.Name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) ||
                entry.Name.EndsWith(".bz2", StringComparison.OrdinalIgnoreCase) ||
                entry.Name.EndsWith(".xz", StringComparison.OrdinalIgnoreCase) ||
                entry.Name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase))
                throw ArchiveInvalid();
            if (entry.FullName.StartsWith("listens/", StringComparison.Ordinal) &&
                entry.FullName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
                listens.Add(entry);
        }
        return listens;
    }

    private static ListeningHistoryImportException LineTooLong() => new(
        "history_import_line_limit",
        $"A ListenBrainz row exceeds the {MaximumLineCharacters} character limit.");

    private static ListeningHistoryImportException ArchiveInvalid() => new(
        "history_import_archive_invalid",
        "The ListenBrainz export archive contains an unsafe or oversized entry.");
}
