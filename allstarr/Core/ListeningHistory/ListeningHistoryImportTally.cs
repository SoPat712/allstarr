using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace allstarr.Core.ListeningHistory;

/// <summary>What every importer does with the rows of a file: count them, drop repeated plays and pass on the rest.</summary>
public sealed class ListeningHistoryImportTally(
    ListeningHistoryImportScanContext context,
    Func<ListeningHistoryImportRow, CancellationToken, ValueTask>? onRow)
{
    private static readonly DateTimeOffset EarliestPlay = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly HashSet<string> _plays = new(StringComparer.Ordinal);
    private readonly HashSet<string> _sourceUsers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _songsToLookUp = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _reasons = new(StringComparer.Ordinal);
    private long _unrecognizedRows, _musicRows, _completed, _partial, _skipped, _episodes, _nonTrack, _malformed, _duplicate,
        _withoutProviderIdentity;
    private DateTimeOffset? _earliest, _latest;

    /// <summary>Whether a row showed that the file is in the importer's format.</summary>
    public bool Recognized { get; private set; }
    public long Rows { get; private set; }

    public void CountRow()
    {
        if (++Rows > context.MaximumRows) throw RowLimit(context);
    }

    public static ListeningHistoryImportException RowLimit(ListeningHistoryImportScanContext context) => new(
        "history_import_row_limit", $"The history file exceeds the {context.MaximumRows} row limit.");

    public void Recognize()
    {
        if (Recognized) return;
        Recognized = true;
        _malformed += _unrecognizedRows;
        AddReason("schema_mismatch_row", _unrecognizedRows);
    }

    /// <summary>A row in another shape. Rows before the first recognized one count once the format is certain.</summary>
    public void Unrecognized(string reason)
    {
        if (Recognized) Malformed(reason);
        else _unrecognizedRows++;
    }

    public bool IsPlausible(DateTimeOffset listenedAt) => listenedAt >= EarliestPlay && listenedAt <= context.Now.AddDays(1);

    // These return null, so a parser can return them for a row that holds no play.
    public ListeningHistoryImportRow? Malformed(string reason) => LeaveOut(ref _malformed, reason);
    public ListeningHistoryImportRow? NonTrack(string reason) => LeaveOut(ref _nonTrack, reason);
    public ListeningHistoryImportRow? Episode() => LeaveOut(ref _episodes, "episode");
    public ListeningHistoryImportRow? NowPlaying() => LeaveOut(ref _skipped, "now_playing");

    public async ValueTask AddAsync(ListeningHistoryImportRow row, CancellationToken cancellationToken)
    {
        if (!_plays.Add($"{row.SourceUserKey}\u001f{row.ListenedAt.ToUnixTimeMilliseconds()}\u001f{row.SourceItemKey}"))
        {
            LeaveOut(ref _duplicate, "duplicate");
            return;
        }
        _musicRows++;
        if (row.ProviderTrackReference == null) _withoutProviderIdentity++;
        _sourceUsers.Add(row.SourceUserKey);
        if (row.RecordingMusicBrainzId == null) _songsToLookUp.Add(row.SourceItemKey);
        if (_earliest == null || row.ListenedAt < _earliest) _earliest = row.ListenedAt;
        if (_latest == null || row.ListenedAt > _latest) _latest = row.ListenedAt;
        switch (row.Classification)
        {
            case ListeningHistoryImportClassification.Completed: _completed++; break;
            case ListeningHistoryImportClassification.Partial: _partial++; break;
            case ListeningHistoryImportClassification.Skipped: _skipped++; break;
        }
        AddReason(row.ReasonCode, 1);
        if (onRow != null) await onRow(row, cancellationToken);
    }

    public ListeningHistoryImportScan ToScan(string format) => new(
        format, Rows, _musicRows, _completed, _partial, _skipped, _episodes, _nonTrack, _malformed, _duplicate,
        _withoutProviderIdentity, _sourceUsers.Count, _songsToLookUp.Count, _earliest, _latest, _reasons);

    private ListeningHistoryImportRow? LeaveOut(ref long count, string reason)
    {
        count++;
        AddReason(reason, 1);
        return null;
    }

    private void AddReason(string reason, long count)
    {
        if (count > 0) _reasons[reason] = _reasons.GetValueOrDefault(reason) + count;
    }
}

internal static class ListeningHistoryExportFields
{
    /// <summary>A missing or empty field is fine and gives null; false means the field holds something else than short text.</summary>
    public static bool TryString(JsonElement element, string name, int maximum, out string? value)
    {
        value = null;
        if (!element.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null) return true;
        if (property.ValueKind != JsonValueKind.String) return false;
        value = property.GetString()?.Trim();
        if (value?.Length == 0) value = null;
        return value == null || value.Length <= maximum && !value.Any(char.IsControl);
    }

    public static bool TryUnixTimestamp(JsonElement element, string name, out DateTimeOffset value)
    {
        value = default;
        return element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number &&
               property.TryGetInt64(out var seconds) && TryUnixTimestamp(seconds, out value);
    }

    public static bool TryUnixTimestamp(long seconds, out DateTimeOffset value)
    {
        try
        {
            value = DateTimeOffset.FromUnixTimeSeconds(seconds);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            value = default;
            return false;
        }
    }

    public static string? RecordingMbid(string? value) => Guid.TryParse(value, out var mbid) ? mbid.ToString("D") : null;

    /// <summary>The stored key of a song the export gives no id for.</summary>
    public static string SongKey(string title, string artist, string? album) =>
        Hash($"{title.ToUpperInvariant()}\u001f{artist.ToUpperInvariant()}\u001f{album?.ToUpperInvariant()}");

    public static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static async Task<bool> IsZipAsync(Stream source, CancellationToken cancellationToken)
    {
        if (!source.CanSeek) return false;
        var position = source.Position;
        var header = new byte[4];
        var read = await source.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, cancellationToken);
        source.Position = position;
        return read == header.Length && header[0] == 'P' && header[1] == 'K' &&
               (header[2], header[3]) is ((byte)3, (byte)4) or ((byte)5, (byte)6) or ((byte)7, (byte)8);
    }
}
