using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Services.Common;
using static allstarr.Core.ListeningHistory.ListeningHistoryExportFields;

namespace allstarr.Core.ListeningHistory;

// Apple's data export (privacy.apple.com, "Apple Media Services information"). Its play log has exact times but only
// song and album names, so each play takes its artist and Apple song id from the daily history (same UTC day and hour)
// or, failing that, from the library list in the same export.
public sealed class AppleMusicListeningHistoryImporter : IListeningHistoryImporter
{
    public const string ImporterRevision = "apple-music-play-activity-v1";
    public const string ProviderId = ProviderIds.AppleMusicKit;
    private const string PlayActivityName = "Apple Music Play Activity.csv";
    private const string DailyTracksName = "Apple Music - Play History Daily Tracks.csv";
    private const string LibraryTracksName = "Apple Music Library Tracks.json";
    private const long MaximumMillisecondsPlayed = 24L * 60 * 60 * 1000;
    private const int MaximumArchiveEntries = 4096;
    private const long MaximumExpandedBytes = 1024L * 1024 * 1024;
    private const long MaximumEntryBytes = 512L * 1024 * 1024;
    private const int MaximumFieldLength = 4000;
    private const int MaximumRecordLength = 1024 * 1024;
    // 200 MB of text. A listener with 200,000 plays needs about a tenth of it.
    private const long MaximumKeptCharacters = 100_000_000;
    // What an entry costs besides its text, in characters, so that empty ones count too.
    private const int EntryCost = 32;
    private const int SetCost = 128;

    public string Format => "apple-music-play-activity";
    public string SourceName => "Apple Music";
    public string Revision => ImporterRevision;

    public async Task<ListeningHistoryImportScan?> ScanAsync(
        Stream source,
        ListeningHistoryImportScanContext context,
        Func<ListeningHistoryImportRow, CancellationToken, ValueTask>? onRow = null,
        CancellationToken cancellationToken = default)
    {
        if (!await IsZipAsync(source, cancellationToken)) return null;
        var tally = new ListeningHistoryImportTally(context, onRow);
        var export = new Export(new Budget());
        try
        {
            using var archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
            await ReadAsync(archive, export, context, tally, depth: 0, cancellationToken);
            if (export.Plays == null) return null;
            // Plays are numbered in the order they are emitted, oldest first, so a resumed import continues where it stopped.
            long sequence = 0;
            foreach (var play in Merge(export.Plays))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Parse(play with { Sequence = ++sequence }, export.Artists, tally) is { } row) await tally.AddAsync(row, cancellationToken);
            }
            return tally.ToScan(Format);
        }
        catch (JsonException exception)
        {
            throw new ListeningHistoryImportException(
                "history_import_json_invalid", "The Apple Music library list in the export is invalid.", exception);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or NotSupportedException)
        {
            if (export.Plays == null && exception is InvalidDataException) return null;
            throw new ListeningHistoryImportException(
                "history_import_archive_invalid", "The Apple Music export is invalid or unsupported.", exception);
        }
    }

    // Apple nests its zips: the download holds Apple_Media_Services.zip, which holds the play log and a zipped library list.
    private static async Task ReadAsync(ZipArchive archive, Export export, ListeningHistoryImportScanContext context,
        ListeningHistoryImportTally tally, int depth, CancellationToken cancellationToken)
    {
        if (archive.Entries.Count > MaximumArchiveEntries) throw ArchiveLimit();
        foreach (var entry in archive.Entries.OrderBy(entry => entry.FullName, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = entry.Name;
            if (name.Equals(PlayActivityName, StringComparison.OrdinalIgnoreCase) && export.Plays == null)
            {
                export.Plays = [];
                using var reader = new StreamReader(Open(entry, export.Budget));
                ReadPlays(reader, export, context, tally, cancellationToken);
            }
            else if (name.Equals(DailyTracksName, StringComparison.OrdinalIgnoreCase) && !export.HasDailyTracks)
            {
                export.HasDailyTracks = true;
                using var reader = new StreamReader(Open(entry, export.Budget));
                export.Artists.ReadDaily(reader, cancellationToken);
            }
            else if (name.Equals(LibraryTracksName, StringComparison.OrdinalIgnoreCase) && !export.HasLibraryTracks)
            {
                export.HasLibraryTracks = true;
                await using var stream = Open(entry, export.Budget);
                await export.Artists.ReadLibraryAsync(stream, cancellationToken);
            }
            else if (depth < 2 && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                     (name.StartsWith("Apple_Media_Services", StringComparison.OrdinalIgnoreCase) ||
                      name.Equals(LibraryTracksName + ".zip", StringComparison.OrdinalIgnoreCase)))
            {
                // A zip is read from its end, so the nested one has to be unpacked first.
                await using var copy = new FileStream(Path.GetTempFileName(), FileMode.Truncate, FileAccess.ReadWrite, FileShare.None,
                    81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
                await using (var stream = Open(entry, export.Budget)) await stream.CopyToAsync(copy, cancellationToken);
                copy.Position = 0;
                using var nested = new ZipArchive(copy, ZipArchiveMode.Read);
                await ReadAsync(nested, export, context, tally, depth + 1, cancellationToken);
            }
        }
    }

    private static CountingStream Open(ZipArchiveEntry entry, Budget budget)
    {
        if (entry.Length is < 0 or > MaximumEntryBytes || entry.CompressedLength < 0 ||
            entry.Length > 1024 * 1024 + entry.CompressedLength * 100) throw ArchiveLimit();
        return new(entry.Open(), budget.Unpack);
    }

    private static void ReadPlays(TextReader reader, Export export, ListeningHistoryImportScanContext context, ListeningHistoryImportTally tally,
        CancellationToken cancellationToken)
    {
        var header = CsvRecords.Read(reader, out _, MaximumRecordLength) ?? throw new ListeningHistoryImportException(
            "history_import_csv_invalid", "The Apple Music play log is empty.");
        var columns = header.Select((name, index) => (name: name.Trim(), index))
            .GroupBy(column => column.name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().index, StringComparer.OrdinalIgnoreCase);
        if (!columns.ContainsKey("Event Type") || !columns.ContainsKey("Song Name") || !columns.ContainsKey("Event Start Timestamp"))
            throw new ListeningHistoryImportException(
                "history_import_csv_invalid", "The Apple Music play log is missing its event, song or time columns.");
        string? Field(string[] record, string name) =>
            columns.TryGetValue(name, out var index) && index < record.Length && record[index].Trim() is { Length: > 0 } value ? value : null;
        long lines = 0;
        while (CsvRecords.Read(reader, out _, MaximumRecordLength) is { } record)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The log also holds start and lyric events; a play is one PLAY_END row.
            if (++lines > context.MaximumRows * 4L) throw ListeningHistoryImportTally.RowLimit(context);
            if (Field(record, "Event Type") != "PLAY_END") continue;
            tally.CountRow();
            if (record.Any(field => field.Length > MaximumFieldLength)) { tally.Malformed("malformed_field"); continue; }
            if (Field(record, "Media Type") is { } media && !media.Equals("AUDIO", StringComparison.OrdinalIgnoreCase))
            {
                tally.NonTrack("video");
                continue;
            }
            var song = Field(record, "Song Name");
            if (song == null)
            {
                tally.NonTrack("non_track");
                continue;
            }
            if (!TryTimestamp(Field(record, "Event Start Timestamp"), out var started))
            {
                tally.Malformed("timestamp_invalid");
                continue;
            }
            var played = TryInt64(Field(record, "Play Duration Milliseconds"), out var value) ? value : -1;
            DateTimeOffset ended;
            if (TryTimestamp(Field(record, "Event End Timestamp"), out var end)) ended = end;
            else if (played >= 0) ended = started.AddMilliseconds(played);
            else { tally.Malformed("timestamp_invalid"); continue; }
            if (played < 0) played = Math.Max(0, (long)(ended - started).TotalMilliseconds);
            export.Budget.Keep(record.Sum(field => (long)field.Length));
            export.Plays!.Add(new(tally.Rows, song, Field(record, "Album Name"), started, ended, played,
                TryInt64(Field(record, "Media Duration In Milliseconds"), out var duration) && duration > 0 ? duration : null,
                TryInt64(Field(record, "Start Position In Milliseconds"), out var startPosition) ? startPosition : null,
                TryInt64(Field(record, "End Position In Milliseconds"), out var endPosition) ? endPosition : null,
                Field(record, "End Reason Type"), Field(record, "Apple ID Number"),
                Field(record, "Device OS Name") ?? Field(record, "Client Platform") ?? Field(record, "Device Type")));
        }
    }

    // Pausing, suspending or scrubbing ends a log row; the next row of the same song picks up where it stopped.
    // Those pieces are one listen.
    private static IEnumerable<Play> Merge(List<Play> plays)
    {
        Play? current = null;
        foreach (var play in plays.OrderBy(play => play.Started).ThenBy(play => play.Sequence))
        {
            if (current != null && current.EndReason is "PLAYBACK_MANUALLY_PAUSED" or "PLAYBACK_SUSPENDED" or "SCRUB_BEGIN" or "SCRUB_END" &&
                play.Song == current.Song && play.Album == current.Album &&
                play.Started >= current.Ended.AddSeconds(-5) && play.Started <= current.Ended.AddHours(12) &&
                play.StartPosition is { } start && current.EndPosition is { } stop && Math.Abs(start - stop) <= 3000)
            {
                current = current with
                {
                    Ended = play.Ended,
                    Played = current.Played + play.Played,
                    EndPosition = play.EndPosition,
                    EndReason = play.EndReason
                };
                continue;
            }
            if (current != null) yield return current;
            current = play;
        }
        if (current != null) yield return current;
    }

    private static ListeningHistoryImportRow? Parse(Play play, ArtistLookup lookup, ListeningHistoryImportTally tally)
    {
        if (!tally.IsPlausible(play.Ended)) return tally.Malformed("timestamp_invalid");
        if (play.Played is < 0 or > MaximumMillisecondsPlayed) return tally.Malformed("milliseconds_played_invalid");
        var found = lookup.Find(play);
        if (found == null) return tally.Malformed("missing_track_metadata");
        var (artist, appleId) = found.Value;

        ListeningHistoryImportClassification classification;
        string reasonCode;
        var halfway = play.Duration is { } duration && play.Played * 2 >= duration;
        if (play.Played >= 30_000 && (halfway || play.Played >= 240_000))
        {
            classification = ListeningHistoryImportClassification.Completed;
            reasonCode = play.EndReason == "NATURAL_END_OF_TRACK" ? "track_finished" : halfway ? "half_played" : "four_minute_cap";
        }
        else if (play.Played == 0)
        {
            classification = ListeningHistoryImportClassification.Skipped;
            reasonCode = "no_playback";
        }
        else if (play.EndReason is "TRACK_SKIPPED_FORWARDS" or "TRACK_SKIPPED_BACKWARDS")
        {
            classification = ListeningHistoryImportClassification.Skipped;
            reasonCode = "skip_button";
        }
        else
        {
            classification = ListeningHistoryImportClassification.Partial;
            reasonCode = "partial_play";
        }

        var sourceItemKey = appleId == null
            ? SongKey(play.Song, artist, play.Album)
            : Hash("apple:" + appleId);
        return new(
            play.Sequence,
            ProviderId,
            Hash(play.User ?? "unknown"),
            sourceItemKey,
            play.Ended.AddMilliseconds(-play.Played),
            play.Ended,
            play.Played,
            play.Duration,
            play.Song,
            artist,
            play.Album,
            appleId,
            null,
            play.Client,
            null,
            play.EndReason,
            false,
            null,
            false,
            classification,
            reasonCode);
    }

    private sealed class ArtistLookup(Budget budget)
    {
        private readonly Dictionary<string, List<(HashSet<int> Hours, string Description, string? Id)>> _days = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _artistsByTitle = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Title, string Album), (string Artist, string? Id)> _library = new();
        private readonly Dictionary<string, HashSet<string>> _libraryArtistsByTitle = new(StringComparer.Ordinal);

        public void ReadDaily(TextReader reader, CancellationToken cancellationToken)
        {
            var header = CsvRecords.Read(reader, out _, MaximumRecordLength);
            if (header == null) return;
            var columns = header.Select((name, index) => (name: name.Trim(), index))
                .GroupBy(column => column.name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First().index, StringComparer.OrdinalIgnoreCase);
            if (!columns.TryGetValue("Date Played", out var dateColumn) || !columns.TryGetValue("Track Description", out var descriptionColumn)) return;
            var hoursColumn = columns.TryGetValue("Hours", out var hoursIndex) ? hoursIndex : -1;
            var idColumn = columns.TryGetValue("Track Identifier", out var id) ? id : -1;
            while (CsvRecords.Read(reader, out _, MaximumRecordLength) is { } record)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (record.Length <= Math.Max(dateColumn, descriptionColumn)) continue;
                var description = record[descriptionColumn].Trim();
                var day = record[dateColumn].Trim();
                if (description.Length == 0 || description.Length > MaximumFieldLength || day.Length != 8 || !day.All(char.IsAsciiDigit)) continue;
                var hours = hoursColumn >= 0 && hoursColumn < record.Length
                    ? record[hoursColumn].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                        .Select(hour => int.TryParse(hour, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : -1)
                        .Where(hour => hour is >= 0 and < 24).ToHashSet()
                    : [];
                var trackId = idColumn >= 0 && idColumn < record.Length ? AppleId(record[idColumn]) : null;
                if (!_days.TryGetValue(day, out var rows))
                {
                    budget.Keep(SetCost);
                    _days[day] = rows = [];
                }
                budget.Keep(description.Length + hours.Count * 8);
                rows.Add((hours, description, trackId));
                // "Artist - Title": the title is whatever follows the last separator that leaves a known song.
                var separator = description.IndexOf(" - ", StringComparison.Ordinal);
                while (separator > 0)
                {
                    budget.Keep(description.Length);
                    var title = description[(separator + 3)..];
                    if (!_artistsByTitle.TryGetValue(title, out var artists))
                    {
                        budget.Keep(SetCost);
                        _artistsByTitle[title] = artists = new(StringComparer.Ordinal);
                    }
                    artists.Add(description[..separator]);
                    separator = description.IndexOf(" - ", separator + 3, StringComparison.Ordinal);
                }
            }
        }

        public async Task ReadLibraryAsync(Stream json, CancellationToken cancellationToken)
        {
            await foreach (var track in new JsonRecords(json).ReadAsync(cancellationToken))
            {
                if (track.ValueKind != JsonValueKind.Object) continue;
                var title = Text(track, "Title");
                var artist = Text(track, "Artist");
                if (title == null || artist == null) continue;
                var album = Text(track, "Album") ?? "";
                budget.Keep(title.Length + artist.Length + album.Length + SetCost);
                var id = track.TryGetProperty("Apple Music Track Identifier", out var value)
                    ? AppleId(value.ValueKind == JsonValueKind.Number ? value.GetRawText() : value.ValueKind == JsonValueKind.String ? value.GetString() : null)
                    : null;
                _library.TryAdd((title.ToUpperInvariant(), album.ToUpperInvariant()), (artist, id));
                if (!_libraryArtistsByTitle.TryGetValue(title.ToUpperInvariant(), out var artists))
                    _libraryArtistsByTitle[title.ToUpperInvariant()] = artists = new(StringComparer.Ordinal);
                artists.Add(artist);
            }
        }

        public (string Artist, string? AppleId)? Find(Play play)
        {
            var suffix = " - " + play.Song;
            var reference = play.Ended;
            if (_days.TryGetValue(reference.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture), out var rows))
            {
                var sameDay = rows.Where(row => row.Description.EndsWith(suffix, StringComparison.Ordinal) && row.Description.Length > suffix.Length).ToArray();
                var sameHour = sameDay.Where(row => row.Hours.Contains(reference.UtcDateTime.Hour)).ToArray();
                foreach (var candidates in new[] { sameHour, sameDay })
                {
                    if (candidates.Select(row => row.Description).Distinct(StringComparer.Ordinal).Count() != 1) continue;
                    var match = candidates.First();
                    return (match.Description[..^suffix.Length], candidates.Select(row => row.Id).FirstOrDefault(id => id != null));
                }
            }
            if (_library.TryGetValue((play.Song.ToUpperInvariant(), (play.Album ?? "").ToUpperInvariant()), out var library))
                return library;
            if (_artistsByTitle.TryGetValue(play.Song, out var artists) && artists.Count == 1)
                return (artists.First(), null);
            if (_libraryArtistsByTitle.TryGetValue(play.Song.ToUpperInvariant(), out var libraryArtists) && libraryArtists.Count == 1)
                return (libraryArtists.First(), null);
            return null;
        }

        private static string? Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
            value.GetString()?.Trim() is { Length: > 0 and <= MaximumFieldLength } text && !text.Any(char.IsControl) ? text : null;
    }

    private static string? AppleId(string? value)
    {
        var id = value?.Trim();
        return id is { Length: > 0 and <= 20 } && id.All(char.IsAsciiDigit) && id != "0" ? id : null;
    }

    private static bool TryTimestamp(string? value, out DateTimeOffset timestamp) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out timestamp);

    private static bool TryInt64(string? value, out long number) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out number);

    private static ListeningHistoryImportException ArchiveLimit() => new(
        "history_import_archive_limit",
        "The Apple Music export has too many files or is too large once it's unpacked.");

    private sealed record Play(long Sequence, string Song, string? Album, DateTimeOffset Started, DateTimeOffset Ended,
        long Played, long? Duration, long? StartPosition, long? EndPosition, string? EndReason, string? User, string? Client);

    private sealed class Export(Budget budget)
    {
        public Budget Budget { get; } = budget;
        public ArtistLookup Artists { get; } = new(budget);
        public List<Play>? Plays { get; set; }
        public bool HasDailyTracks { get; set; }
        public bool HasLibraryTracks { get; set; }
    }

    // A few megabytes can unpack to a hundred times as much, and anybody with an account can send a file.
    private sealed class Budget
    {
        private long _unpacked;
        private long _kept;

        public void Unpack(int bytes)
        {
            if ((_unpacked += bytes) > MaximumExpandedBytes) throw ArchiveLimit();
        }

        public void Keep(long characters)
        {
            if ((_kept += characters + EntryCost) > MaximumKeptCharacters) throw ArchiveLimit();
        }
    }
}
