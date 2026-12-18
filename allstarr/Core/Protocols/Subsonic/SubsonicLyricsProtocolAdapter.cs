using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using allstarr.Core.Music;
using allstarr.Models.Domain;
using allstarr.Models.Lyrics;
using allstarr.Models.Subsonic;
using allstarr.Services;
using allstarr.Services.Local;
using allstarr.Services.Subsonic;

namespace allstarr.Core.Protocols.Subsonic;

public interface ISubsonicLyricsLookup
{
    Task<SubsonicStructuredLyrics?> FindAsync(
        ProtocolExecutionContext protocol,
        string provider,
        string externalId,
        CancellationToken cancellationToken);
}

public sealed partial class SubsonicLyricsLookup : ISubsonicLyricsLookup
{
    private readonly IProtocolProviderGateway _providerGateway;
    private readonly IProtocolLyricsResolver _lyrics;

    public SubsonicLyricsLookup(
        IProtocolProviderGateway providerGateway,
        IProtocolLyricsResolver lyrics)
    {
        _providerGateway = providerGateway;
        _lyrics = lyrics;
    }

    public async Task<SubsonicStructuredLyrics?> FindAsync(
        ProtocolExecutionContext protocol,
        string provider,
        string externalId,
        CancellationToken cancellationToken)
    {
        var found = await MusicLyrics.FindForProviderSongAsync(
            _providerGateway, _lyrics, protocol, provider, externalId, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return found == null ? null : SubsonicStructuredLyricsMapper.Map(found.Song, found.Lyrics);
    }
}

public static partial class SubsonicStructuredLyricsMapper
{
    public static SubsonicStructuredLyrics? Map(Song song, LyricsInfo? lyrics)
    {
        ArgumentNullException.ThrowIfNull(song);
        if (lyrics != null) lyrics = LyricsCleanup.Clean(lyrics);
        if (!string.IsNullOrWhiteSpace(lyrics?.SyncedLyrics))
        {
            var lines = ParseSynced(lyrics.SyncedLyrics);
            if (lines.Count > 0)
            {
                return CreateLyrics(song, true, WithWordTiming(lines, lyrics));
            }
        }

        if (string.IsNullOrWhiteSpace(lyrics?.PlainLyrics))
        {
            return null;
        }

        var linesPlain = lyrics.PlainLyrics
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n')
            .Select(line => new SubsonicLyricLine(0, line.TrimEnd()))
            .ToList();
        return linesPlain.Count == 0
            ? null
            : CreateLyrics(song, false, linesPlain);
    }

    private static SubsonicStructuredLyrics CreateLyrics(
        Song song,
        bool synced,
        IReadOnlyList<SubsonicLyricLine> lines) => new(
        song.Artist,
        song.Title,
        "xxx",
        0,
        synced,
        lines);

    private static List<SubsonicLyricLine> ParseSynced(string value) =>
        MusicLyrics.ParseSyncedLines(value).Select(line => new SubsonicLyricLine(line.StartMilliseconds, line.Text,
            Cues(line.Text, (line.Cues ?? []).Select(cue => (cue.Position, cue.EndPosition, cue.StartMilliseconds, cue.EndMilliseconds))))).ToList();

    // Word timing kept as structured lines (rather than enhanced LRC) is matched to the line with the same start and text.
    private static List<SubsonicLyricLine> WithWordTiming(List<SubsonicLyricLine> lines, LyricsInfo lyrics)
    {
        var timed = LyricsTiming.ReadLines(lyrics);
        if (timed is not { Count: > 0 }) return lines;
        var lead = LyricsTiming.VocalLines(timed).Where(line => line.IsBackground != true && line.Segments is { Count: > 0 })
            .GroupBy(line => ((long)line.Start.TotalMilliseconds, line.Text))
            .ToDictionary(group => group.Key, group => group.First());
        return lines.Select(line => line.Cues == null && lead.TryGetValue((line.StartMilliseconds, line.Text), out var words)
            ? line with
            {
                Cues = Cues(line.Text, LyricsTiming.Cues(words, null).Select(cue => (cue.Position, cue.EndPosition,
                    (long)cue.Start.TotalMilliseconds, cue.End is { } end ? (long?)end.TotalMilliseconds : null)))
            }
            : line).ToList();
    }

    // songLyrics 2 cues address the line by inclusive UTF-8 byte offsets.
    private static IReadOnlyList<SubsonicLyricCue>? Cues(string line,
        IEnumerable<(int Position, int EndPosition, long Start, long? End)> source)
    {
        var cues = new List<SubsonicLyricCue>();
        foreach (var cue in source)
        {
            if (cue.Position < 0 || cue.EndPosition > line.Length || cue.EndPosition <= cue.Position) continue;
            var text = line[cue.Position..cue.EndPosition];
            var byteStart = System.Text.Encoding.UTF8.GetByteCount(line.AsSpan(0, cue.Position));
            cues.Add(new(cue.Start, cue.End, byteStart, byteStart + System.Text.Encoding.UTF8.GetByteCount(text) - 1, text));
        }
        return cues.Count > 0 ? cues : null;
    }
}

public sealed class SubsonicLyricsProtocolAdapter
{
    private readonly ILocalLibraryService _localLibraryService;
    private readonly ISubsonicLyricsLookup _lyricsLookup;
    private readonly SubsonicProxyService _proxyService;
    private readonly SubsonicResponseBuilder _responseBuilder;
    private readonly IProtocolLyricsResolver _lyrics;

    public SubsonicLyricsProtocolAdapter(
        ILocalLibraryService localLibraryService,
        ISubsonicLyricsLookup lyricsLookup,
        SubsonicProxyService proxyService,
        SubsonicResponseBuilder responseBuilder,
        IProtocolLyricsResolver lyrics)
    {
        _localLibraryService = localLibraryService;
        _lyricsLookup = lyricsLookup;
        _proxyService = proxyService;
        _responseBuilder = responseBuilder;
        _lyrics = lyrics;
    }

    public async Task<IActionResult> GetLyricsBySongIdAsync(
        SubsonicRequestParameters parameters,
        ProtocolExecutionContext protocol,
        CancellationToken cancellationToken)
    {
        var id = parameters.GetValueOrDefault("id", string.Empty);
        var format = parameters.GetValueOrDefault("f", "xml");
        var enhanced = parameters.GetValueOrDefault("enhanced", "false").Equals("true", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(id))
        {
            return _responseBuilder.CreateError(format, 10, "Missing id parameter");
        }

        var (isExternal, provider, externalId) = _localLibraryService.ParseSongId(id);
        if (!isExternal)
        {
            var metadata = await _proxyService.RelayRawAsync("rest/getSong",
                parameters.SetValue("f", "json"), cancellationToken);
            if ((int)metadata.StatusCode is < 200 or >= 300)
                return new SubsonicRelayResult(metadata.Body, metadata.ContentType ?? $"application/{format}", (int)metadata.StatusCode);
            var song = ParseNativeSong(metadata.Body, id);
            if (song == null) return _responseBuilder.CreateError(format, 70, "Song not found");
            SubsonicProxyResponse? backendLyrics = null;
            var selected = await _lyrics.FindAsync(protocol, MusicLyrics.ForLookup(song), id,
                new ProtocolLyricsSources(Backend: async token =>
                {
                    var response = await _proxyService.RelayRawAsync("rest/getLyricsBySongId", parameters, token);
                    backendLyrics = response;
                    if ((int)response.StatusCode is < 200 or >= 300) return null;
                    return BackendLyrics.ParseSubsonic(response.Body,
                        response.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) ?? format == "json");
                }));
            if ((selected == null || selected.Source == "backend" && !LyricsCleanup.NeedsCleanup(selected)) && backendLyrics != null)
                return new SubsonicRelayResult(backendLyrics.Body,
                    backendLyrics.ContentType ?? $"application/{format}", (int)backendLyrics.StatusCode);
            return _responseBuilder.CreateLyricsBySongIdResponse(format, SubsonicStructuredLyricsMapper.Map(song, selected), enhanced);
        }

        var lyrics = await _lyricsLookup.FindAsync(protocol, provider!, externalId!, cancellationToken);
        return _responseBuilder.CreateLyricsBySongIdResponse(format, lyrics, enhanced);
    }

    /// <summary>
    /// The classic lyrics call names a song by artist and title. The media server answers it for its own library only,
    /// so a service song's words, which getLyricsBySongId finds, came back empty; when the media server has none, the
    /// same lyrics sources are asked by artist and title.
    /// </summary>
    public async Task<IActionResult> GetLyricsAsync(
        SubsonicRequestParameters parameters,
        ProtocolExecutionContext protocol,
        CancellationToken cancellationToken)
    {
        var format = parameters.GetValueOrDefault("f", "xml");
        var artist = parameters.GetValueOrDefault("artist", string.Empty).Trim();
        var title = parameters.GetValueOrDefault("title", string.Empty).Trim();
        var backend = await _proxyService.RelayRawAsync("rest/getLyrics", parameters, cancellationToken);
        var relayed = new SubsonicRelayResult(backend.Body, backend.ContentType ?? $"application/{format}", (int)backend.StatusCode);
        if ((int)backend.StatusCode is < 200 or >= 300 || title.Length == 0 ||
            ClassicLyricsText(backend.Body, backend.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) ?? format == "json") is not "")
            return relayed;
        var song = new Song { Title = title, Artist = artist, Artists = artist.Length == 0 ? [] : [artist] };
        var found = await _lyrics.FindAsync(protocol, MusicLyrics.ForLookup(song), $"subsonic-lyrics:{artist}\n{title}", new ProtocolLyricsSources());
        cancellationToken.ThrowIfCancellationRequested();
        return SubsonicStructuredLyricsMapper.Map(song, found) is { Lines.Count: > 0 } lyrics
            ? _responseBuilder.CreateLyricsResponse(format, artist, title, string.Join("\n", lyrics.Lines.Select(line => line.Text)))
            : relayed;
    }

    // The words of a classic lyrics answer, empty when it has none; null when it isn't a successful answer at all.
    private static string? ClassicLyricsText(byte[] body, bool json)
    {
        if (body.Length > 2 * 1024 * 1024) return null;
        try
        {
            if (json)
            {
                using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
                if (!document.RootElement.TryGetProperty("subsonic-response", out var response) ||
                    !response.TryGetProperty("status", out var status) || status.GetString() != "ok") return null;
                return response.TryGetProperty("lyrics", out var lyrics) && lyrics.ValueKind == JsonValueKind.Object &&
                    lyrics.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String
                        ? value.GetString()!.Trim() : "";
            }
            var root = System.Xml.Linq.XDocument.Parse(System.Text.Encoding.UTF8.GetString(body)).Root;
            if (root?.Attribute("status")?.Value != "ok") return null;
            return root.Elements().FirstOrDefault(element => element.Name.LocalName == "lyrics")?.Value.Trim() ?? "";
        }
        catch (Exception exception) when (exception is JsonException or System.Xml.XmlException or InvalidOperationException) { return null; }
    }

    private static Song? ParseNativeSong(byte[] body, string expectedId)
    {
        if (body.Length > 2 * 1024 * 1024) return null;
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("subsonic-response", out var response) ||
                response.ValueKind != JsonValueKind.Object || Text(response, "status") != "ok" ||
                !response.TryGetProperty("song", out var song) || song.ValueKind != JsonValueKind.Object ||
                Text(song, "id") != expectedId || song.TryGetProperty("isVideo", out var video) && video.ValueKind == JsonValueKind.True ||
                song.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() != "music")
                return null;
            int? duration = song.TryGetProperty("duration", out var length) && length.TryGetInt32(out var seconds) && seconds >= 0
                ? seconds : null;
            return new Song
            {
                Id = expectedId,
                IsLocal = true,
                ExplicitContentLyrics = CleanOnlyProtocolContent.Rating(Text(song, "explicitStatus")),
                Title = Text(song, "title"),
                Artist = Text(song, "artist"),
                Album = Text(song, "album"),
                Duration = duration
            };
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException) { return null; }

        static string Text(JsonElement item, string property) => item.TryGetProperty(property, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    }

    private sealed class SubsonicRelayResult(
        byte[] body,
        string contentType,
        int statusCode) : IActionResult
    {
        public async Task ExecuteResultAsync(ActionContext context)
        {
            var response = context.HttpContext.Response;
            response.StatusCode = statusCode;
            response.ContentType = contentType;
            response.ContentLength = body.Length;
            await response.Body.WriteAsync(body, context.HttpContext.RequestAborted);
        }
    }
}
