using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using allstarr.Core.Capabilities;
using allstarr.Core.Music;
using allstarr.Models.Domain;
using allstarr.Models.Lyrics;
using allstarr.Models.Subsonic;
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
        var taggedWords = lyrics is { TimedLines: not { Count: > 0 } } && !LyricsTiming.IsTimedText(lyrics.SyncedLyrics);
        if (lyrics != null) lyrics = LyricsCleanup.Clean(lyrics);
        if (!string.IsNullOrWhiteSpace(lyrics?.SyncedLyrics))
        {
            var lines = ParseSynced(lyrics.SyncedLyrics);
            if (lines.Count > 0)
            {
                return WithWordTiming(CreateLyrics(song, true, lines), lyrics, taggedWords);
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
        MusicLyrics.ParseSyncedLines(value).Select(line => new SubsonicLyricLine(line.StartMilliseconds, line.Text)).ToList();

    /// <summary>
    /// Adds the word times. Every voice on a line gets words of its own, and an app shows those in place of the line, so
    /// a line where the words of one voice aren't timed goes without.
    /// </summary>
    private static SubsonicStructuredLyrics WithWordTiming(SubsonicStructuredLyrics lyrics, LyricsInfo source, bool taggedWords)
    {
        var parts = LyricsTiming.VocalLines(source.TimedLines ?? []);
        if (!parts.Any(part => part.Segments is { Count: > 0 })) return lyrics;
        var following = LyricsTiming.FollowingStarts(parts);
        var vocals = lyrics.Lines.Select(_ => new List<SubsonicLyricLine>()).ToArray();
        for (var index = 0; index < parts.Count; index++)
        {
            var part = parts[index];
            if (string.IsNullOrWhiteSpace(part.Text) || LineOf(part, lyrics.Lines, vocals) is not { } line) continue;
            var nextStart = KnowsWordEnds(part.Segments ?? [], taggedWords)
                ? following[index] ?? (source.Duration > 0 ? TimeSpan.FromSeconds(source.Duration) : null) : null;
            vocals[line].Add(new(Milliseconds(part.Start), part.Text, Cues(part, nextStart), AgentId(part)));
        }
        foreach (var line in vocals.Where(line => line.Any(vocal => vocal.Cues == null))) line.Clear();
        var agents = Agents(parts, vocals.SelectMany(line => line).Select(vocal => vocal.AgentId!).ToHashSet(StringComparer.Ordinal));
        var order = agents.Select((agent, index) => (agent.Id, index)).ToDictionary(agent => agent.Id, agent => agent.index, StringComparer.Ordinal);
        return lyrics with
        {
            Lines = lyrics.Lines.Select((line, index) => vocals[index] switch
            {
                [] => line,
                [var only] when only.Text == line.Text => line with { Cues = only.Cues, AgentId = only.AgentId },
                var several => line with { Vocals = several.OrderBy(vocal => order[vocal.AgentId!]).ToArray() }
            }).ToList(),
            // Lyrics with one unnamed voice have nobody to tell apart.
            Agents = agents.Count > 1 || agents.Any(agent => agent.Name != null) ? agents : null
        };
    }

    // The line that is just this voice's words. When voices share one line of text, a lead starts with it, and any other
    // voice's words are in it; a source may also leave background words out of the text, and then they are sung over the
    // line that started last.
    private static int? LineOf(ProviderLyricsTimedLine part, IReadOnlyList<SubsonicLyricLine> lines, List<SubsonicLyricLine>[] vocals)
    {
        var start = Milliseconds(part.Start);
        int? together = null, holding = null, latest = null;
        for (var index = 0; index < lines.Count && lines[index].StartMilliseconds <= start; index++)
        {
            var starts = lines[index].StartMilliseconds == start;
            if (starts && lines[index].Text == part.Text && vocals[index].Count == 0) return index;
            if (starts && part.IsBackground != true) together = index;
            if (lines[index].Text.Contains(part.Text, StringComparison.Ordinal)) holding = index;
            if (part.IsBackground == true) latest = index;
        }
        return together ?? holding ?? latest;
    }

    // The spec has a missing end filled when the source gives others on the line, and every end left out when it gives
    // none. A tag in LRC only says when the next word starts, so there a gap between two words is what gives an end.
    private static bool KnowsWordEnds(IReadOnlyList<ProviderLyricsTimedSegment> words, bool tagged) =>
        words.Where((word, index) => word.Duration is { } duration &&
            (!tagged || index + 1 < words.Count && word.Start + duration < words[index + 1].Start)).Any();

    private static string AgentId(ProviderLyricsTimedLine part) => (part.Voice ?? "lead") + (part.IsBackground == true ? "-bg" : "");

    // The voice heard first leads. The spec wants exactly one main agent, even when only the background is timed by word.
    private static List<SubsonicLyricAgent> Agents(IReadOnlyList<ProviderLyricsTimedLine> parts, HashSet<string> heard)
    {
        var agents = parts.GroupBy(AgentId, StringComparer.Ordinal).Where(voice => heard.Contains(voice.Key))
            .Select(voice => new SubsonicLyricAgent(voice.Key, voice.First().IsBackground == true ? "bg" : "voice",
                voice.Select(part => part.Singer).FirstOrDefault(name => name != null))).ToList();
        if (agents.Count == 0) return agents;
        var main = agents.FindIndex(agent => agent.Role == "voice");
        var lead = main < 0 ? new SubsonicLyricAgent("lead", "main") : agents[main] with { Role = "main" };
        if (main >= 0) agents.RemoveAt(main);
        return [lead, .. agents.OrderBy(agent => agent.Role == "bg")];
    }

    // songLyrics 2 cues address the line by inclusive UTF-8 byte offsets and never overlap.
    private static List<SubsonicLyricCue>? Cues(ProviderLyricsTimedLine line, TimeSpan? nextStart)
    {
        var words = LyricsTiming.Cues(line, nextStart);
        var cues = words.Select((word, index) =>
        {
            var text = line.Text[word.Position..word.EndPosition];
            var byteStart = System.Text.Encoding.UTF8.GetByteCount(line.Text.AsSpan(0, word.Position));
            var end = index + 1 < words.Count && word.End > words[index + 1].Start ? words[index + 1].Start : word.End;
            return new SubsonicLyricCue(Milliseconds(word.Start), end is { } known ? Milliseconds(known < word.Start ? word.Start : known) : null,
                byteStart, byteStart + System.Text.Encoding.UTF8.GetByteCount(text) - 1, text);
        }).ToList();
        return cues.Count > 0 ? cues : null;
    }

    private static long Milliseconds(TimeSpan time) => (long)time.TotalMilliseconds;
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
                })
                { WaitForFirstLyrics = true });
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
        var found = await _lyrics.FindAsync(protocol, MusicLyrics.ForLookup(song), $"subsonic-lyrics:{artist}\n{title}",
            new ProtocolLyricsSources { WaitForFirstLyrics = true });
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
