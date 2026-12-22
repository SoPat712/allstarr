using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace allstarr.Core.Intelligence;

/// <summary>
/// Spotify's basic account export (StreamingHistory_music_*.json, or StreamingHistory*.json in older exports): artist,
/// title, the minute the song ended and how long it played, with no ids. Plays under 30 seconds count as skipped.
/// </summary>
public sealed class SpotifyBasicListeningHistoryImporter : JsonArrayListeningHistoryImporter
{
    public const string FormatName = "spotify-basic-streaming-history";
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

    protected override ListeningHistoryImportRow? Parse(JsonElement element, long sequence, DateTimeOffset now, ScanState state)
    {
        if (!TryString(element, "trackName", out var title) || !TryString(element, "artistName", out var artist))
            return Malformed(state, "malformed_field");
        if (title == null || artist == null) return Malformed(state, "missing_track_metadata");
        if (!element.TryGetProperty("endTime", out var end) || end.ValueKind != JsonValueKind.String ||
            !DateTime.TryParseExact(end.GetString(), "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var ended))
            return Malformed(state, "timestamp_invalid");
        var listenedAt = new DateTimeOffset(ended, TimeSpan.Zero);
        if (listenedAt < MinimumTimestamp || listenedAt > now.AddDays(1)) return Malformed(state, "timestamp_invalid");
        if (!element.TryGetProperty("msPlayed", out var played) || !played.TryGetInt64(out var milliseconds) ||
            milliseconds is < 0 or > MaximumMillisecondsPlayed)
            return Malformed(state, "milliseconds_played_invalid");
        var (classification, reason) = milliseconds >= 30_000
            ? (ListeningHistoryImportClassification.Completed, "basic_played")
            : (ListeningHistoryImportClassification.Skipped, "under_thirty_seconds");
        return new(sequence, "spotify", Hash("spotify-basic"), Hash($"{title.ToUpperInvariant()}\u001f{artist.ToUpperInvariant()}"),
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

    protected override ListeningHistoryImportRow? Parse(JsonElement element, long sequence, DateTimeOffset now, ScanState state)
    {
        if (!TryString(element, "header", out var header) || header != "YouTube Music")
        {
            state.NonTrack++;
            AddReason(state.Reasons, "not_youtube_music");
            return null;
        }
        if (!TryString(element, "title", out var title) || title == null) return Malformed(state, "missing_track_metadata");
        if (title.StartsWith("Watched ", StringComparison.Ordinal)) title = title[8..].Trim();
        string? artist = null;
        if (element.TryGetProperty("subtitles", out var subtitles) && subtitles.ValueKind == JsonValueKind.Array)
            foreach (var subtitle in subtitles.EnumerateArray().Take(1))
                if (subtitle.ValueKind == JsonValueKind.Object && TryString(subtitle, "name", out var name)) artist = name;
        if (artist?.EndsWith(" - Topic", StringComparison.Ordinal) == true) artist = artist[..^8].Trim();
        // A removed video names no channel, so nothing says what was played.
        if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(artist)) return Malformed(state, "missing_track_metadata");
        if (!element.TryGetProperty("time", out var time) || time.ValueKind != JsonValueKind.String ||
            !DateTimeOffset.TryParse(time.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var listenedAt) ||
            listenedAt < MinimumTimestamp || listenedAt > now.AddDays(1))
            return Malformed(state, "timestamp_invalid");
        return new(sequence, "youtube", Hash("youtube-music-takeout"), Hash($"{title.ToUpperInvariant()}\u001f{artist.ToUpperInvariant()}"),
            listenedAt, listenedAt, 0, null, title, artist, null, null, null, "YouTube Music", null, null, false, null, false,
            ListeningHistoryImportClassification.Completed, "takeout_play");
    }
}

/// <summary>Shared reading for exports that are one JSON array of plays, alone or inside a zip archive.</summary>
public abstract class JsonArrayListeningHistoryImporter : IListeningHistoryImporter
{
    protected static readonly DateTimeOffset MinimumTimestamp = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
    protected const long MaximumMillisecondsPlayed = 24L * 60 * 60 * 1000;
    private const int MaximumArchiveEntries = 4096;
    private const long MaximumExpandedBytes = 1024L * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { MaxDepth = 16 };

    public abstract string Format { get; }
    public abstract string SourceName { get; }
    public abstract string Revision { get; }
    protected abstract bool WantsEntry(string name);
    protected abstract bool LooksLike(JsonElement element);
    protected abstract ListeningHistoryImportRow? Parse(JsonElement element, long sequence, DateTimeOffset now, ScanState state);

    public async Task<ListeningHistoryImportScan?> ScanAsync(Stream source, ListeningHistoryImportScanContext context,
        Func<ListeningHistoryImportRow, CancellationToken, ValueTask>? onRow = null, CancellationToken cancellationToken = default)
    {
        if (context.MaximumRows is < 1 or > 10_000_000)
            throw new ArgumentOutOfRangeException(nameof(context), "MaximumRows must be between 1 and 10000000.");
        var state = new ScanState();
        try
        {
            if (source.CanSeek && await IsZipAsync(source, cancellationToken))
            {
                using var archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
                if (archive.Entries.Count > MaximumArchiveEntries) return null;
                var entries = archive.Entries.Where(entry => WantsEntry(entry.Name))
                    .OrderBy(entry => entry.FullName, StringComparer.Ordinal).ToArray();
                if (entries.Length == 0 || entries.Sum(entry => Math.Max(0, entry.Length)) > MaximumExpandedBytes) return null;
                foreach (var entry in entries)
                {
                    await using var stream = entry.Open();
                    await ScanRowsAsync(stream, context, state, onRow, cancellationToken);
                }
            }
            else await ScanRowsAsync(source, context, state, onRow, cancellationToken);
        }
        catch (JsonException exception)
        {
            if (!state.Recognized) return null;
            throw new ListeningHistoryImportException("history_import_json_invalid", "The history file contains invalid JSON.", exception);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or NotSupportedException)
        {
            if (!state.Recognized) return null;
            throw new ListeningHistoryImportException("history_import_archive_invalid", "The history archive is invalid or unsupported.", exception);
        }
        if (!state.Recognized) return null;
        return new(Format, state.Rows, state.MusicRows, state.Completed, 0, state.Skipped, 0, state.NonTrack, state.Malformed,
            state.Duplicate, state.MusicRows, state.MusicRows > 0 ? 1 : 0, state.LookupKeys.Count, state.Earliest, state.Latest, state.Reasons);
    }

    private async Task ScanRowsAsync(Stream source, ListeningHistoryImportScanContext context, ScanState state,
        Func<ListeningHistoryImportRow, CancellationToken, ValueTask>? onRow, CancellationToken cancellationToken)
    {
        await foreach (var element in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(source, JsonOptions, cancellationToken)
                           .ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++state.Rows > context.MaximumRows)
                throw new ListeningHistoryImportException("history_import_row_limit",
                    $"The history file exceeds the {context.MaximumRows} row limit.");
            if (element.ValueKind != JsonValueKind.Object || !LooksLike(element))
            {
                // Rows before the first recognised one only decide whether the file is this format at all.
                if (state.Recognized) Malformed(state, "schema_mismatch_row");
                else if (state.Rows > 100) return;
                continue;
            }
            state.Recognized = true;
            var row = Parse(element, state.Rows, context.Now, state);
            if (row == null) continue;
            if (!state.Occurrences.Add(Hash($"{row.ListenedAt.ToUnixTimeMilliseconds()}\u001f{row.SourceItemKey}")))
            {
                state.Duplicate++;
                AddReason(state.Reasons, "duplicate");
                continue;
            }
            state.MusicRows++;
            if (row.Classification == ListeningHistoryImportClassification.Skipped) state.Skipped++;
            else state.Completed++;
            state.LookupKeys.Add(row.SourceItemKey);
            state.Earliest = state.Earliest == null || row.ListenedAt < state.Earliest ? row.ListenedAt : state.Earliest;
            state.Latest = state.Latest == null || row.ListenedAt > state.Latest ? row.ListenedAt : state.Latest;
            AddReason(state.Reasons, row.ReasonCode);
            if (onRow != null) await onRow(row, cancellationToken);
        }
    }

    private static async Task<bool> IsZipAsync(Stream source, CancellationToken cancellationToken)
    {
        var position = source.Position;
        var header = new byte[2];
        var read = await source.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, cancellationToken);
        source.Position = position;
        return read == 2 && header[0] == 'P' && header[1] == 'K';
    }

    protected static bool TryString(JsonElement element, string name, out string? value)
    {
        value = null;
        if (!element.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null) return true;
        if (property.ValueKind != JsonValueKind.String) return false;
        value = property.GetString()?.Trim();
        if (value?.Length == 0) value = null;
        return value == null || value.Length <= 500 && !value.Any(char.IsControl);
    }

    protected static ListeningHistoryImportRow? Malformed(ScanState state, string reason)
    {
        state.Malformed++;
        AddReason(state.Reasons, reason);
        return null;
    }

    protected static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    protected static void AddReason(IDictionary<string, long> reasons, string reason)
    {
        reasons.TryGetValue(reason, out var current);
        reasons[reason] = current + 1;
    }

    protected sealed class ScanState
    {
        public bool Recognized { get; set; }
        public long Rows { get; set; }
        public long MusicRows { get; set; }
        public long Completed { get; set; }
        public long Skipped { get; set; }
        public long NonTrack { get; set; }
        public long Malformed { get; set; }
        public long Duplicate { get; set; }
        public DateTimeOffset? Earliest { get; set; }
        public DateTimeOffset? Latest { get; set; }
        public HashSet<string> Occurrences { get; } = new(StringComparer.Ordinal);
        public HashSet<string> LookupKeys { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, long> Reasons { get; } = new(StringComparer.Ordinal);
    }
}
