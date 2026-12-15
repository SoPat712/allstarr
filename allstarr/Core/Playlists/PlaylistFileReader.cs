using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace allstarr.Core.Playlists;

/// <summary>One song a playlist file names, as words: what the playlist matcher reads.</summary>
public sealed record PlaylistFileRow(
    [property: JsonPropertyName("position")] int Position,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("artists")] IReadOnlyList<string> Artists,
    [property: JsonPropertyName("album")] string? Album = null,
    [property: JsonPropertyName("durationMs")] long? DurationMs = null,
    [property: JsonPropertyName("isrc")] string? Isrc = null,
    [property: JsonPropertyName("sourceUrl")] string? SourceUrl = null);

/// <summary>Which column holds each fact, by column number from 0; a fact left out is not read.</summary>
public sealed record PlaylistFileMapping(
    [property: JsonPropertyName("title")] int? Title = null,
    [property: JsonPropertyName("artist")] int? Artist = null,
    [property: JsonPropertyName("album")] int? Album = null,
    [property: JsonPropertyName("duration")] int? Duration = null,
    [property: JsonPropertyName("isrc")] int? Isrc = null,
    [property: JsonPropertyName("link")] int? Link = null);

public sealed record PlaylistFileRead(string Format, string? Name, IReadOnlyList<string> Columns, PlaylistFileMapping? Mapping,
    IReadOnlyList<PlaylistFileRow> Rows, IReadOnlyList<string> Unreadable);

/// <summary>
/// Reads a playlist file into songs: CSV, TSV and text exports (Exportify's Spotify CSV and other headed tables, or
/// plain "Artist - Title" lines), M3U and M3U8 (Navidrome, Plex and other players) and JSON (Allstarr's own export or a
/// list of songs). The content decides the format, not the name. Lines that name no song are kept aside, not guessed.
/// </summary>
public static class PlaylistFileReader
{
    public const int MaximumRows = 10_000;
    private const int MaximumUnreadable = 20;

    private static readonly string[][] Headers =
    [
        ["track name", "title", "track", "song", "song name", "track title", "name"],
        ["artist name(s)", "artist", "artists", "artist name", "performer", "creator", "artist(s)"],
        ["album name", "album", "release", "album title"],
        ["duration (ms)", "duration_ms", "duration", "length", "time", "duration ms"],
        ["isrc"],
        ["track uri", "spotify uri", "url", "link", "uri"]
    ];

    public static PlaylistFileRead Read(string text, string? fileName, PlaylistFileMapping? mapping = null)
    {
        text = text.TrimStart('﻿');
        var fallbackName = string.IsNullOrWhiteSpace(fileName) ? null : Path.GetFileNameWithoutExtension(fileName.Trim());
        var trimmed = text.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
            try { return Json(trimmed, fallbackName); }
            catch (JsonException) { }
        if (trimmed.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase) ||
            fileName?.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase) == true || fileName?.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) == true)
            return M3u(text, fallbackName);
        return Table(text, fallbackName, mapping);
    }

    private static PlaylistFileRead Table(string text, string? name, PlaylistFileMapping? mapping)
    {
        var lines = text.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        var first = lines.FirstOrDefault(line => line.Trim().Length > 0) ?? "";
        var delimiter = new[] { '\t', ',', ';', '|' }.OrderByDescending(item => Cells(first, item).Count).First();
        var records = Records(text, delimiter).Where(record => record.Any(cell => cell.Trim().Length > 0)).ToList();
        if (records.Count == 0) return new("text", name, [], null, [], []);
        var header = records[0].Select(cell => cell.Trim()).ToArray();
        var guessed = Guess(header);
        var headed = guessed.Title != null;
        if (!headed && header.Length == 1 || records.All(record => record.Count == 1))
            return Lines(records.Select(record => record[0]).ToArray(), name);
        var columns = headed ? header : header.Select((_, index) => $"Column {index + 1}").ToArray();
        var use = mapping ?? (headed ? guessed : new PlaylistFileMapping(Title: 1, Artist: 0));
        var rows = new List<PlaylistFileRow>();
        var unreadable = new List<string>();
        foreach (var record in records.Skip(headed ? 1 : 0))
        {
            string? Cell(int? column) => column is { } index && index >= 0 && index < record.Count && record[index].Trim().Length > 0
                ? Clean(record[index]) : null;
            var title = Cell(use.Title);
            var artist = Cell(use.Artist);
            if (title == null || rows.Count >= MaximumRows) { Aside(unreadable, string.Join(delimiter, record)); continue; }
            var durationColumn = use.Duration is { } at && at < columns.Length ? columns[at] : "";
            rows.Add(new(rows.Count, title, Artists(artist), Cell(use.Album), Duration(Cell(use.Duration), durationColumn),
                IsrcText(Cell(use.Isrc)), Link(Cell(use.Link))));
        }
        return new(headed && header.Any(cell => cell.Equals("Track URI", StringComparison.OrdinalIgnoreCase)) ? "exportify-csv"
            : delimiter == '\t' ? "tsv" : "csv", name, columns, use, rows, unreadable);
    }

    // One song a line, as "Artist - Title".
    private static PlaylistFileRead Lines(IReadOnlyList<string> lines, string? name)
    {
        var rows = new List<PlaylistFileRow>();
        var unreadable = new List<string>();
        foreach (var line in lines.Select(Clean))
        {
            var parts = line.Split(" - ", 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && parts[0].Length > 0 && parts[1].Length > 0 && rows.Count < MaximumRows)
                rows.Add(new(rows.Count, parts[1], Artists(parts[0])));
            else Aside(unreadable, line);
        }
        return new("text", name, [], null, rows, unreadable);
    }

    private static PlaylistFileRead M3u(string text, string? name)
    {
        var rows = new List<PlaylistFileRow>();
        var unreadable = new List<string>();
        string? extinf = null, album = null, artist = null;
        long? seconds = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.Equals("#EXTM3U", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.StartsWith("#PLAYLIST:", StringComparison.OrdinalIgnoreCase)) { name = Clean(line[10..]); continue; }
            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                var comma = line.IndexOf(',');
                var length = comma < 0 ? line[8..] : line[8..comma];
                seconds = long.TryParse(length.Split(' ')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : null;
                extinf = comma < 0 ? null : Clean(line[(comma + 1)..]);
                continue;
            }
            if (line.StartsWith("#EXTALB:", StringComparison.OrdinalIgnoreCase)) { album = Clean(line[8..]); continue; }
            if (line.StartsWith("#EXTART:", StringComparison.OrdinalIgnoreCase)) { artist = Clean(line[8..]); continue; }
            if (line.StartsWith('#')) continue;
            // The line after the tags is the file or link: its name helps tell the title apart when the tags are unclear.
            var path = line.Replace('\\', '/');
            var link = Link(path);
            var file = link != null ? "" : Path.GetFileNameWithoutExtension(path.Split('/').Last());
            var folders = link != null ? Array.Empty<string>() : path.Split('/', StringSplitOptions.RemoveEmptyEntries).SkipLast(1).ToArray();
            var fileTitle = TrimTrackNumber(file);
            string? title = null, songArtist = artist;
            if (extinf != null)
            {
                var parts = extinf.Split(" - ", 2, StringSplitOptions.TrimEntries);
                if (parts.Length == 2 && parts[0].Length > 0 && parts[1].Length > 0)
                {
                    // "A - B" is usually artist then title; the file name says otherwise when it holds A as the song.
                    var swapped = fileTitle.Length > 0 && SameWords(fileTitle, parts[0]) && !SameWords(fileTitle, parts[1]);
                    title = swapped ? parts[0] : parts[1];
                    songArtist ??= swapped ? parts[1] : parts[0];
                }
                else title = extinf;
            }
            else if (fileTitle.Length > 0)
            {
                var parts = fileTitle.Split(" - ", 2, StringSplitOptions.TrimEntries);
                title = parts.Length == 2 ? parts[1] : fileTitle;
                songArtist ??= parts.Length == 2 ? parts[0] : folders.Length >= 2 ? folders[^2] : null;
                album ??= folders.Length >= 1 && parts.Length != 2 ? folders[^1] : null;
            }
            if (string.IsNullOrWhiteSpace(title) || rows.Count >= MaximumRows) Aside(unreadable, line);
            else rows.Add(new(rows.Count, title, Artists(songArtist), album, seconds * 1000, null, link));
            extinf = album = artist = null;
            seconds = null;
        }
        return new("m3u", name, [], null, rows, unreadable);
    }

    private static PlaylistFileRead Json(string text, string? name)
    {
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 16 });
        var root = document.RootElement;
        var songs = root;
        if (root.ValueKind == JsonValueKind.Object)
        {
            name = String(root, "name") ?? String(root, "title") ?? name;
            songs = root.TryGetProperty("songs", out var list) || root.TryGetProperty("tracks", out list) || root.TryGetProperty("items", out list)
                ? list : default;
        }
        if (songs.ValueKind != JsonValueKind.Array) throw new JsonException("No list of songs.");
        var rows = new List<PlaylistFileRow>();
        var unreadable = new List<string>();
        foreach (var song in songs.EnumerateArray())
        {
            var title = song.ValueKind == JsonValueKind.Object ? String(song, "title") ?? String(song, "name") ?? String(song, "trackName") : null;
            if (title == null || rows.Count >= MaximumRows) { Aside(unreadable, song.GetRawText()); continue; }
            IReadOnlyList<string> artists = song.TryGetProperty("artists", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() :
                    item.ValueKind == JsonValueKind.Object ? String(item, "name") : null).OfType<string>().Select(Clean).Where(item => item.Length > 0).ToArray()
                : Artists(String(song, "artist") ?? String(song, "artistName"));
            var milliseconds = Number(song, "durationMilliseconds") ?? Number(song, "durationMs") ?? Number(song, "duration_ms") ??
                Number(song, "duration") * 1000;
            rows.Add(new(rows.Count, title, artists, String(song, "album"), milliseconds, IsrcText(String(song, "isrc")),
                Link(String(song, "sourceUrl") ?? String(song, "url"))));
        }
        return new("json", name, [], null, rows, unreadable);
    }

    private static PlaylistFileMapping Guess(IReadOnlyList<string> header)
    {
        int? Find(string[] names)
        {
            foreach (var wanted in names)
                for (var index = 0; index < header.Count; index++)
                    if (header[index].Equals(wanted, StringComparison.OrdinalIgnoreCase)) return index;
            return null;
        }
        return new(Find(Headers[0]), Find(Headers[1]), Find(Headers[2]), Find(Headers[3]), Find(Headers[4]), Find(Headers[5]));
    }

    private static IEnumerable<List<string>> Records(string text, char delimiter)
    {
        var cell = new StringBuilder();
        var record = new List<string>();
        var quoted = false;
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (quoted)
            {
                if (character == '"' && index + 1 < text.Length && text[index + 1] == '"') { cell.Append('"'); index++; }
                else if (character == '"') quoted = false;
                else cell.Append(character);
            }
            else if (character == '"' && cell.Length == 0) quoted = true;
            else if (character == delimiter) { record.Add(cell.ToString()); cell.Clear(); }
            else if (character == '\n')
            {
                record.Add(cell.ToString().TrimEnd('\r'));
                cell.Clear();
                yield return record;
                record = [];
            }
            else cell.Append(character);
        }
        if (cell.Length > 0 || record.Count > 0)
        {
            record.Add(cell.ToString().TrimEnd('\r'));
            yield return record;
        }
    }

    private static List<string> Cells(string line, char delimiter) => Records(line, delimiter).FirstOrDefault() ?? [];

    private static IReadOnlyList<string> Artists(string? value) => string.IsNullOrWhiteSpace(value) ? [] :
        value.Split(value.Contains(';') ? ';' : ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(Clean).Where(item => item.Length > 0).Take(20).ToArray();

    private static long? Duration(string? value, string column)
    {
        if (value == null) return null;
        if (value.Contains(':'))
        {
            var parts = value.Split(':');
            long total = 0;
            foreach (var part in parts)
                if (long.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)) total = total * 60 + number;
                else return null;
            return total * 1000;
        }
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var amount) || amount <= 0) return null;
        // A length in milliseconds says so in its column name, or is too long to be seconds.
        return column.Contains("ms", StringComparison.OrdinalIgnoreCase) || amount > 36_000 ? (long)amount : (long)(amount * 1000);
    }

    private static string? IsrcText(string? value) => value is { Length: > 0 and <= 20 } ? value : null;

    private static string? Link(string? value) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" or "spotify" && uri.UserInfo.Length == 0
            ? uri.OriginalString : null;

    private static string TrimTrackNumber(string value)
    {
        var trimmed = value.Trim();
        var index = 0;
        while (index < trimmed.Length && (char.IsAsciiDigit(trimmed[index]) || index > 0 && trimmed[index] == '-' && char.IsAsciiDigit(trimmed[index - 1]))) index++;
        if (index is > 0 and <= 4 && index < trimmed.Length && trimmed[index] is ' ' or '.' or '-' or '_')
            return trimmed[index..].TrimStart(' ', '.', '-', '_').Trim();
        return trimmed;
    }

    private static bool SameWords(string left, string right) =>
        string.Equals(allstarr.Services.Common.FuzzyMatcher.NormalizeForMatching(left), allstarr.Services.Common.FuzzyMatcher.NormalizeForMatching(right), StringComparison.Ordinal);

    private static string? String(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { } text && Clean(text) is { Length: > 0 } clean ? clean : null;

    private static long? Number(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var number) && number > 0 ? number : null;

    private static string Clean(string value)
    {
        var text = new string(value.Where(character => !char.IsControl(character)).ToArray()).Trim();
        return text.Length > 500 ? text[..500] : text;
    }

    private static void Aside(List<string> unreadable, string line)
    {
        if (unreadable.Count < MaximumUnreadable) unreadable.Add(Clean(line));
        else if (unreadable.Count == MaximumUnreadable) unreadable.Add("…");
    }
}
