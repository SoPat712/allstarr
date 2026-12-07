using System.Globalization;
using System.Text;
using System.Text.Json;

namespace allstarr.Core.Playlists;

public sealed record PlaylistExportDocument(byte[] Content, string ContentType, string FileName);

public static class PlaylistMissingSongsExport
{
    public static PlaylistExportDocument Create(DurablePlaylistProjection projection, string format)
    {
        ArgumentNullException.ThrowIfNull(projection);
        ArgumentException.ThrowIfNullOrWhiteSpace(format);
        format = format.Trim().ToLowerInvariant();
        if (format is not ("csv" or "json")) throw new ArgumentException("Export format must be csv or json.", nameof(format));
        var sourceByPosition = projection.SourceEntries.ToDictionary(item => item.Position);
        var rows = projection.Entries.Where(item => item.RouteKind is not ("local" or "external"))
            .OrderBy(item => item.Position)
            .Select(item =>
            {
                sourceByPosition.TryGetValue(item.Position, out var source);
                return new MissingSong(item.Position + 1, projection.SourceProviderId,
                    source?.ExternalSnapshotId == item.ExternalSnapshotId ? source.Identity.ExternalId : null,
                    item.Title, item.Artists, item.Album, item.Isrc, item.DurationMilliseconds,
                    item.MatchState?.ToString().ToLowerInvariant());
            }).ToArray();
        if (format == "json")
            return new(JsonSerializer.SerializeToUtf8Bytes(rows, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { WriteIndented = true }), "application/json; charset=utf-8", "missing-songs.json");
        var csv = new StringBuilder("position,sourceProviderId,sourceTrackId,title,artists,album,isrc,durationMilliseconds,matchState\r\n");
        foreach (var row in rows)
            csv.Append(string.Join(',', new[]
            {
                row.Position.ToString(CultureInfo.InvariantCulture), row.SourceProviderId, row.SourceTrackId,
                row.Title, string.Join("; ", row.Artists), row.Album, row.Isrc,
                row.DurationMilliseconds?.ToString(CultureInfo.InvariantCulture), row.MatchState
            }.Select(CsvCell))).Append("\r\n");
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        return new([.. encoding.GetPreamble(), .. encoding.GetBytes(csv.ToString())],
            "text/csv; charset=utf-8", "missing-songs.csv");
    }

    internal static string CsvCell(string? value)
    {
        value ??= "";
        var trimmed = value.TrimStart();
        if (trimmed.Length > 0 && trimmed[0] is '=' or '+' or '-' or '@') value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private sealed record MissingSong(int Position, string SourceProviderId, string? SourceTrackId,
        string Title, IReadOnlyList<string> Artists, string? Album, string? Isrc,
        long? DurationMilliseconds, string? MatchState);
}

/// <summary>
/// A whole synced playlist as a file another player or service can read: M3U8 with one line per song, or CSV and JSON
/// with what Allstarr knows about each one and where it plays from. Nothing private (accounts, media-server ids) leaves.
/// </summary>
public static class PlaylistExport
{
    public static readonly string[] Formats = ["m3u8", "csv", "json"];

    public static PlaylistExportDocument Create(DurablePlaylistProjection projection, string format)
    {
        ArgumentNullException.ThrowIfNull(projection);
        ArgumentException.ThrowIfNullOrWhiteSpace(format);
        format = format.Trim().ToLowerInvariant();
        if (!Formats.Contains(format)) throw new ArgumentException("Export format must be m3u8, csv or json.", nameof(format));
        var sourceByPosition = projection.SourceEntries.ToDictionary(item => item.Position);
        var rows = projection.Entries.OrderBy(item => item.Position).Select(item =>
        {
            sourceByPosition.TryGetValue(item.Position, out var source);
            var sourceTrackId = source?.ExternalSnapshotId == item.ExternalSnapshotId ? source.Identity.ExternalId : null;
            return new Row(item.Position + 1, item.Title, item.Artists, item.Album, item.Isrc, item.DurationMilliseconds,
                item.RouteKind switch { "local" => "library", "external" => "service", _ => "missing" },
                item.RouteKind == "external" ? item.RouteProviderId : null, projection.SourceProviderId, sourceTrackId,
                sourceTrackId == null ? null : Matching.OdesliService.BuildTrackUrl(projection.SourceProviderId, sourceTrackId));
        }).ToArray();
        var name = FileName(projection.Name);
        if (format == "json")
            return new(JsonSerializer.SerializeToUtf8Bytes(new { name = projection.Name, songs = rows },
                new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }),
                "application/json; charset=utf-8", name + ".json");
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        if (format == "m3u8")
        {
            var m3u = new StringBuilder("#EXTM3U\n").Append("#PLAYLIST:").Append(OneLine(projection.Name)).Append('\n');
            foreach (var row in rows)
            {
                var seconds = row.DurationMilliseconds is { } milliseconds ? (milliseconds / 1000).ToString(CultureInfo.InvariantCulture) : "-1";
                var credit = OneLine(string.Join(", ", row.Artists));
                m3u.Append("#EXTINF:").Append(seconds).Append(',').Append(credit.Length == 0 ? "" : credit + " - ")
                    .Append(OneLine(row.Title)).Append('\n');
                if (!string.IsNullOrWhiteSpace(row.Album)) m3u.Append("#EXTALB:").Append(OneLine(row.Album)).Append('\n');
                // Players match a line by its words when no file sits at that path, so a song without a link keeps its words.
                m3u.Append(row.SourceUrl ?? (credit.Length == 0 ? "" : credit + " - ") + OneLine(row.Title)).Append('\n');
            }
            return new(encoding.GetBytes(m3u.ToString()), "audio/x-mpegurl; charset=utf-8", name + ".m3u8");
        }
        var csv = new StringBuilder("position,title,artists,album,isrc,durationMilliseconds,playsFrom,serviceProviderId,sourceProviderId,sourceTrackId,sourceUrl\r\n");
        foreach (var row in rows)
            csv.Append(string.Join(',', new[]
            {
                row.Position.ToString(CultureInfo.InvariantCulture), row.Title, string.Join("; ", row.Artists), row.Album, row.Isrc,
                row.DurationMilliseconds?.ToString(CultureInfo.InvariantCulture), row.PlaysFrom, row.ServiceProviderId,
                row.SourceProviderId, row.SourceTrackId, row.SourceUrl
            }.Select(PlaylistMissingSongsExport.CsvCell))).Append("\r\n");
        var bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        return new([.. bom.GetPreamble(), .. bom.GetBytes(csv.ToString())], "text/csv; charset=utf-8", name + ".csv");
    }

    private static string OneLine(string? value) =>
        string.Join(' ', (value ?? "").Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();

    private static string FileName(string? name)
    {
        var cleaned = new string(OneLine(name).Select(character =>
            char.IsLetterOrDigit(character) || character is ' ' or '-' or '_' or '.' ? character : '_').ToArray()).Trim(' ', '.');
        return cleaned.Length == 0 ? "playlist" : cleaned.Length > 100 ? cleaned[..100] : cleaned;
    }

    private sealed record Row(int Position, string Title, IReadOnlyList<string> Artists, string? Album, string? Isrc,
        long? DurationMilliseconds, string PlaysFrom, string? ServiceProviderId, string SourceProviderId, string? SourceTrackId,
        string? SourceUrl);
}
