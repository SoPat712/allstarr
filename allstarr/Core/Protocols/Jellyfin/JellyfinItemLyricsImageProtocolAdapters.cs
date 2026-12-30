using allstarr.Core.Artwork;
using allstarr.Core.Playback;
using allstarr.Core.Music;
using allstarr.Providers.Contracts;
using System.Text.Json;
using allstarr.Models.Domain;
using allstarr.Models.Lyrics;
using allstarr.Services.Jellyfin;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Core.Protocols.Jellyfin;

public interface IJellyfinItemProtocolAdapter
{
    IActionResult ShapeSong(Song song);
    IActionResult ShapeAlbum(Album album);
    IActionResult ShapeArtist(Artist artist, List<Album> albums);
    IActionResult ShapeNotFound(string itemType);
}

public sealed class JellyfinItemProtocolAdapter(JellyfinResponseBuilder responseBuilder,
    IHttpContextAccessor? httpContextAccessor = null,
    IPlaybackDeliveryActivitySource? playbackActivity = null, IProviderRegistry? registry = null)
    : IJellyfinItemProtocolAdapter
{
    public IActionResult ShapeSong(Song song)
    {
        var http = httpContextAccessor?.HttpContext;
        var context = http?.GetProtocolExecutionContext();
        var source = context == null || song.IsLocal ? null : playbackActivity?.StreamFor(
            context.Actor?.EffectiveUserId, context.Client.DeviceId, song.Id);
        if (source == null || !source.Matches(context!.Protocol.ToString().ToLowerInvariant(),
            context.BackendInstanceId))
            return responseBuilder.CreateSongResponse(song);

        var item = responseBuilder.ConvertSongToJellyfinItem(song,
            ExternalTrackPresentation.Preferences(http), null, includeAllFields: true);
        var label = $"Last played from {ProviderNames.Find(registry, source.ProviderId) ?? source.ProviderId}{(source.Cached ? " (saved copy)" : "")}";
        item["Overview"] = $"{item.GetValueOrDefault("Overview") ?? ExternalTrackPresentation.PlaybackDescription}\n{label}.";
        if (item.GetValueOrDefault("MediaSources") is Dictionary<string, object?>[] mediaSources)
            foreach (var media in mediaSources) media["Name"] = label;
        http!.Response.Headers.CacheControl = "private, no-store";
        return responseBuilder.CreateJsonResponse(item);
    }

    public IActionResult ShapeAlbum(Album album) => responseBuilder.CreateAlbumResponse(album);

    public IActionResult ShapeArtist(Artist artist, List<Album> albums) =>
        responseBuilder.CreateArtistResponse(artist, albums);

    public IActionResult ShapeNotFound(string itemType) =>
        responseBuilder.CreateError(StatusCodes.Status404NotFound, $"{itemType} not found");
}

public interface IJellyfinImageProtocolAdapter
{
    JellyfinImageProtocolResponse Shape(byte[] imageBytes, string contentType, IHeaderDictionary requestHeaders);
}

public sealed record JellyfinImageProtocolResponse(
    int StatusCode,
    string ContentType,
    byte[]? Body,
    string ETag);

public sealed class JellyfinImageProtocolAdapter : IJellyfinImageProtocolAdapter
{
    public JellyfinImageProtocolResponse Shape(
        byte[] imageBytes,
        string contentType,
        IHeaderDictionary requestHeaders)
    {
        ArgumentNullException.ThrowIfNull(imageBytes);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);

        var etag = ImageConditionalRequestHelper.ComputeStrongETag(imageBytes);
        var statusCode = ImageConditionalRequestHelper.MatchesIfNoneMatch(requestHeaders, etag)
            ? StatusCodes.Status304NotModified
            : StatusCodes.Status200OK;

        return new JellyfinImageProtocolResponse(
            statusCode,
            contentType,
            statusCode == StatusCodes.Status304NotModified ? null : imageBytes,
            etag);
    }
}

public interface IJellyfinLyricsProtocolAdapter
{
    JellyfinProtocolResponse Shape(LyricsInfo lyrics);
}

public sealed class JellyfinLyricsProtocolAdapter : IJellyfinLyricsProtocolAdapter
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = null,
        DictionaryKeyPolicy = null
    };

    public JellyfinProtocolResponse Shape(LyricsInfo lyrics)
    {
        ArgumentNullException.ThrowIfNull(lyrics);
        lyrics = LyricsCleanup.Clean(lyrics);

        var timed = LyricsTiming.ReadLines(lyrics);
        var structured = timed != null && (LyricsTiming.IsTimedText(lyrics.SyncedLyrics) ||
            timed.SelectMany(line => line.VocalParts ?? [line]).Any(line => line.Segments is { Count: > 0 }));
        var isSynced = structured || !string.IsNullOrEmpty(lyrics.SyncedLyrics);
        var lines = structured ? ShapeTimedLines(timed!) : isSynced
            ? ParseSyncedLines(lyrics.SyncedLyrics!)
            : ParsePlainLines(lyrics.PlainLyrics);

        var response = new JellyfinLyricsResponse(
            new JellyfinLyricsMetadata(
                lyrics.ArtistName,
                lyrics.AlbumName,
                lyrics.TrackName,
                lyrics.Duration * TimeSpan.TicksPerSecond,
                isSynced),
            lines);

        return new JellyfinProtocolResponse(
            StatusCodes.Status200OK,
            "application/json",
            JsonSerializer.Serialize(response, SerializerOptions));
    }

    private static IReadOnlyList<Dictionary<string, object>> ShapeTimedLines(
        IReadOnlyList<ProviderLyricsTimedLine> timed)
    {
        var lines = LyricsTiming.VocalLines(timed);
        var following = LyricsTiming.FollowingStarts(lines);
        return lines.Select((line, index) => new Dictionary<string, object>
        {
            ["Text"] = line.Text,
            ["Start"] = line.Start.Ticks,
            ["Cues"] = LyricsTiming.Cues(line, following[index]).Select(cue => new
            {
                cue.Position,
                cue.EndPosition,
                Start = cue.Start.Ticks,
                End = cue.End?.Ticks
            }).ToArray()
        }).ToArray();
    }

    private static IReadOnlyList<Dictionary<string, object>> ParseSyncedLines(string lyrics)
    {
        var lines = MusicLyrics.ParseSyncedLines(lyrics);
        return lines.Select((line, index) =>
        {
            var result = new Dictionary<string, object>
            {
                ["Text"] = line.Text,
                ["Start"] = line.StartMilliseconds * TimeSpan.TicksPerMillisecond
            };
            // Jellyfin always sends Cues, empty when the lyrics carry no word timing.
            result["Cues"] = (line.Cues ?? []).Select(cue => new
            {
                cue.Position,
                cue.EndPosition,
                Start = cue.StartMilliseconds * TimeSpan.TicksPerMillisecond,
                End = (cue.EndMilliseconds ?? (index + 1 < lines.Count ? lines[index + 1].StartMilliseconds : (long?)null))
                    * TimeSpan.TicksPerMillisecond
            }).ToArray();
            return result;
        }).ToList();
    }

    private static IReadOnlyList<Dictionary<string, object>> ParsePlainLines(string? lyrics)
    {
        var result = (lyrics ?? string.Empty)
            .Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => new Dictionary<string, object> { ["Text"] = line.Trim(), ["Cues"] = Array.Empty<object>() })
            .ToList();

        if (result.Count == 0)
        {
            result.Add(new Dictionary<string, object> { ["Text"] = string.Empty, ["Cues"] = Array.Empty<object>() });
        }

        return result;
    }

    private sealed record JellyfinLyricsResponse(
        JellyfinLyricsMetadata Metadata,
        IReadOnlyList<Dictionary<string, object>> Lyrics);

    private sealed record JellyfinLyricsMetadata(
        string Artist,
        string Album,
        string Title,
        long Length,
        bool IsSynced);
}
