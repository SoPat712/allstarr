using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using static allstarr.Core.ListeningHistory.ListeningHistoryExportFields;

namespace allstarr.Core.ListeningHistory;

public sealed class SpotifyListeningHistoryImporter : IListeningHistoryImporter
{
    public const string ImporterRevision = "spotify-extended-streaming-history-v3";
    private static readonly JsonSerializerOptions JsonOptions = new() { MaxDepth = 16 };
    private const long MaximumMillisecondsPlayed = 24L * 60 * 60 * 1000;
    private const int MaximumArchiveEntries = 1024;
    private const long MaximumExpandedBytes = 1024L * 1024 * 1024;

    public string Format => "spotify-extended-streaming-history";
    public string SourceName => "Spotify";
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
            if (await IsZipAsync(source, cancellationToken)) await ScanArchiveAsync(source, tally, cancellationToken);
            else await ScanRowsAsync(source, tally, cancellationToken);
        }
        catch (JsonException exception)
        {
            if (!tally.Recognized) return null;
            throw new ListeningHistoryImportException(
                "history_import_json_invalid",
                "The Spotify history file contains invalid JSON.",
                exception);
        }
        return tally.Recognized ? tally.ToScan(Format) : null;
    }

    private static async Task ScanArchiveAsync(Stream source, ListeningHistoryImportTally tally, CancellationToken cancellationToken)
    {
        try
        {
            using var archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
            if (archive.Entries.Count > MaximumArchiveEntries) throw ArchiveLimit();
            var entries = archive.Entries.Where(entry =>
                    entry.Name.StartsWith("Streaming_History_Audio_", StringComparison.OrdinalIgnoreCase) &&
                    entry.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                .OrderBy(entry => entry.FullName, StringComparer.Ordinal)
                .ToArray();
            long declaredBytes = 0;
            foreach (var entry in entries)
            {
                if (entry.Length < 0 || entry.Length > MaximumExpandedBytes - declaredBytes) throw ArchiveLimit();
                declaredBytes += entry.Length;
            }
            var budget = new ExpandedBudget();
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var stream = entry.Open();
                await using var bounded = new ArchiveEntryStream(stream, budget);
                await ScanRowsAsync(bounded, tally, cancellationToken);
            }
        }
        catch (JsonException exception)
        {
            throw new ListeningHistoryImportException(
                "history_import_json_invalid", "The Spotify history file contains invalid JSON.", exception);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or NotSupportedException)
        {
            throw new ListeningHistoryImportException(
                "history_import_archive_invalid", "The Spotify history archive is invalid or unsupported.", exception);
        }
    }

    private static async Task ScanRowsAsync(Stream source, ListeningHistoryImportTally tally, CancellationToken cancellationToken)
    {
        await foreach (var element in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(
                           source, JsonOptions, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            tally.CountRow();
            if (element.ValueKind != JsonValueKind.Object || !LooksLikeSpotify(element))
            {
                tally.Unrecognized("schema_mismatch_row");
                continue;
            }
            tally.Recognize();
            if (Parse(element, tally) is { } row) await tally.AddAsync(row, cancellationToken);
        }
    }

    private static ListeningHistoryImportException ArchiveLimit() => new(
        "history_import_archive_limit",
        "The Spotify history archive exceeds the entry count or 1 GiB expanded-size limit.");

    private static ListeningHistoryImportRow? Parse(JsonElement element, ListeningHistoryImportTally tally)
    {
        if (!TryString(element, "episode_name", 500, out var episode) ||
            !TryString(element, "episode_show_name", 500, out var episodeShow) ||
            !TryString(element, "spotify_episode_uri", 100, out var episodeUri))
            return tally.Malformed("malformed_episode");
        if (episode != null || episodeShow != null || episodeUri != null) return tally.Episode();
        if (!TryString(element, "audiobook_title", 500, out var audiobook) ||
            !TryString(element, "audiobook_uri", 100, out var audiobookUri) ||
            !TryString(element, "audiobook_chapter_title", 500, out var chapter) ||
            !TryString(element, "audiobook_chapter_uri", 100, out var chapterUri))
            return tally.Malformed("malformed_audiobook");
        if (audiobook != null || audiobookUri != null || chapter != null || chapterUri != null)
            return tally.NonTrack("audiobook");
        if (!TryString(element, "master_metadata_track_name", 500, out var title) ||
            !TryString(element, "master_metadata_album_artist_name", 500, out var artist) ||
            !TryString(element, "master_metadata_album_album_name", 500, out var album) ||
            !TryString(element, "spotify_track_uri", 100, out var spotifyUri))
            return tally.Malformed("malformed_field");
        // Spotify changes these between exports. A surprise in one of them must not lose the play.
        var sourceUser = OptionalString(element, "username", 200);
        var platform = OptionalString(element, "platform", 200);
        var reasonStart = OptionalString(element, "reason_start", 100);
        var reasonEnd = OptionalString(element, "reason_end", 100);
        var skipped = TryBoolean(element, "skipped", out var skippedValue) ? skippedValue : null;
        var offline = TryBoolean(element, "offline", out var offlineValue) ? offlineValue : null;
        var offlineAt = OfflineTimestamp(element, "offline_timestamp", tally);
        var privateSession = TryBoolean(element, "incognito_mode", out var privateValue) ? privateValue : null;
        if (title == null && artist == null && spotifyUri == null)
            return tally.NonTrack("non_track");
        if (title == null || artist == null)
            return tally.Malformed("missing_track_metadata");
        if (!TryTimestamp(element, "ts", out var listenedAt) ||
            !tally.IsPlausible(listenedAt))
            return tally.Malformed("timestamp_invalid");
        if (!TryInt64(element, "ms_played", out var milliseconds) ||
            milliseconds is < 0 or > MaximumMillisecondsPlayed)
            return tally.Malformed("milliseconds_played_invalid");
        if (spotifyUri != null && !ValidSpotifyTrackUri(spotifyUri))
            return tally.Malformed("spotify_track_uri_invalid");

        var normalizedEnd = reasonEnd?.ToLowerInvariant();
        ListeningHistoryImportClassification classification;
        string reasonCode;
        if (skipped == true || normalizedEnd is "forwardbtn" or "backbtn")
        {
            classification = ListeningHistoryImportClassification.Skipped;
            reasonCode = skipped == true ? "spotify_skipped" : "skip_button";
        }
        else if (normalizedEnd == "trackdone" && milliseconds >= 30_000)
        {
            classification = ListeningHistoryImportClassification.Completed;
            reasonCode = "track_finished";
        }
        else if (milliseconds >= 240_000)
        {
            classification = ListeningHistoryImportClassification.Completed;
            reasonCode = "four_minute_cap";
        }
        else if (milliseconds == 0)
        {
            classification = ListeningHistoryImportClassification.Skipped;
            reasonCode = "no_playback";
        }
        else
        {
            classification = ListeningHistoryImportClassification.Partial;
            reasonCode = "partial_play";
        }

        var sourceUserKey = Hash(sourceUser ?? "unknown");
        var sourceItemKey = spotifyUri == null
            ? SongKey(title, artist, album)
            : Hash(spotifyUri);
        return new(
            tally.Rows,
            "spotify",
            sourceUserKey,
            sourceItemKey,
            listenedAt.AddMilliseconds(-milliseconds),
            listenedAt,
            milliseconds,
            null,
            title,
            artist,
            album,
            spotifyUri,
            null,
            platform,
            reasonStart,
            reasonEnd,
            offline ?? false,
            offline == true ? offlineAt : null,
            privateSession ?? false,
            classification,
            reasonCode);
    }

    private static bool LooksLikeSpotify(JsonElement element) =>
        element.TryGetProperty("ts", out _) && element.TryGetProperty("ms_played", out _) &&
        (element.TryGetProperty("master_metadata_track_name", out _) ||
         element.TryGetProperty("episode_name", out _) ||
         element.TryGetProperty("episode_show_name", out _) ||
         element.TryGetProperty("spotify_track_uri", out _) ||
         element.TryGetProperty("spotify_episode_uri", out _) ||
         element.TryGetProperty("audiobook_title", out _) ||
         element.TryGetProperty("audiobook_uri", out _) ||
         element.TryGetProperty("audiobook_chapter_title", out _) ||
         element.TryGetProperty("audiobook_chapter_uri", out _));

    private static string? OptionalString(JsonElement element, string name, int maximum) =>
        TryString(element, name, maximum, out var value) ? value : null;

    private static bool TryBoolean(JsonElement element, string name, out bool? value)
    {
        value = null;
        if (!element.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null) return true;
        if (property.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        value = property.GetBoolean();
        return true;
    }

    private static bool TryInt64(JsonElement element, string name, out long value)
    {
        value = 0;
        return element.TryGetProperty(name, out var property) &&
               property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out value);
    }

    private static bool TryTimestamp(JsonElement element, string name, out DateTimeOffset value)
    {
        value = default;
        return element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String &&
               DateTimeOffset.TryParseExact(
                   property.GetString(),
                   "yyyy-MM-dd'T'HH:mm:ss'Z'",
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                   out value);
    }

    // Older exports use milliseconds and newer ones use seconds.
    private static DateTimeOffset? OfflineTimestamp(JsonElement element, string name, ListeningHistoryImportTally tally)
    {
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Number ||
            !property.TryGetInt64(out var raw) || raw <= 0) return null;
        try
        {
            var timestamp = raw < 100_000_000_000 ? DateTimeOffset.FromUnixTimeSeconds(raw) : DateTimeOffset.FromUnixTimeMilliseconds(raw);
            return tally.IsPlausible(timestamp) ? timestamp : null;
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    private static bool ValidSpotifyTrackUri(string value)
    {
        const string prefix = "spotify:track:";
        return value.StartsWith(prefix, StringComparison.Ordinal) && value.Length == prefix.Length + 22 &&
               value[prefix.Length..].All(character => character is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z');
    }

    private sealed class ArchiveEntryStream(Stream source, ExpandedBudget budget) : Stream
    {
        public override bool CanRead => source.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer) =>
            TrackRead(source.Read(buffer[..AllowedReadLength(buffer.Length)]));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            TrackRead(await source.ReadAsync(buffer[..AllowedReadLength(buffer.Length)], cancellationToken));

        private int AllowedReadLength(int requested) =>
            (int)Math.Min(requested, MaximumExpandedBytes - budget.Bytes + 1);

        private int TrackRead(int read)
        {
            budget.Bytes += read;
            if (budget.Bytes > MaximumExpandedBytes) throw ArchiveLimit();
            return read;
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ExpandedBudget
    {
        public long Bytes { get; set; }
    }
}
