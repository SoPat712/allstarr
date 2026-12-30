using System.Security.Cryptography;
using System.Text.Json;
using allstarr.Core.ClientApi;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;

namespace allstarr.Core.ClientApiV2;

/// <summary>A route's answer before it is written: a status and, for success, the body.</summary>
public readonly record struct V2Result(int Status, object? Body, string? ETag = null)
{
    public V2Result Conditional(string? ifNoneMatch)
    {
        if (Status != 200 || Body == null) return this;
        var etag = "\"" + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(Body, ClientApiContract.JsonOptions))) + "\"";
        var matches = ifNoneMatch?.Split(',').Any(value => value.Trim() is var tag && (tag == "*" ||
            (tag.StartsWith("W/", StringComparison.Ordinal) ? tag[2..] : tag) == etag)) == true;
        return new(matches ? 304 : 200, matches ? null : Body, etag);
    }
}

/// <summary>The track routes, shared by their controller and the batch call so both answer the same way.</summary>
public sealed class V2TrackEndpoints(V2TrackReader reader, V2TrackViewReader views, ItemLyricsReader lyrics,
    LyricsTranslation translation, IDurableRuntimeSettings settings, V2AutoplayReader autoplay, TimeProvider clock,
    V2TrackCredits? credits = null, ILogger<V2TrackEndpoints>? logger = null)
{
    public static readonly IReadOnlySet<string> Includes = new HashSet<string>(StringComparer.Ordinal) { "album" };

    public async Task<V2Result> TranslationAsync(HttpContext http, ProtocolExecutionContext execution, string id, string? to)
    {
        if (!V2Ids.TryDecode(id, V2IdKind.Track, out _)) return new(400, null);
        if (!(bool)(await settings.GetAsync("Lyrics:Translation:Enabled", execution.CancellationToken)).Value) return new(404, null);
        if (!LyricsTranslation.TryLanguage(to, out var language)) return new(400, null);
        var (result, sources) = await reader.ReadWithSourcesAsync(http, execution, [id], false);
        if (result.Tracks.Count == 0) return new(404, null);
        var trackId = result.Tracks[0].Id;
        var rich = await lyrics.ReadAsync(http, execution, sources[trackId]);
        if (rich == null) return new(404, null);
        return new(200, await translation.TranslateAsync(trackId, rich.Lines.Select(line => line.Text).ToArray(), language, execution.CancellationToken));
    }

    public async Task<V2Result> ListAsync(HttpContext http, ProtocolExecutionContext execution, string? ids, string? include, string? view = null)
    {
        if (!V2Query.TryIds(ids, out var requested) || !V2Query.TryNames(include, Includes, out var included) ||
            !V2Query.TryNames(view, new HashSet<string>(StringComparer.Ordinal) { "lyrics" }, out var requestedViews)) return new(400, null);
        // An id that is not a song, such as an album's, is reported missing like an unknown song rather than failing the list.
        var unreadable = requested.Where(id => !V2Ids.TryDecode(id, V2IdKind.Track, out _)).ToArray();
        var (read, sources) = await reader.ReadWithSourcesAsync(http, execution, requested.Except(unreadable).ToArray(), included.Contains("album"));
        var result = unreadable.Length == 0 ? read : read with { Missing = read.Missing.Concat(unreadable).ToArray() };
        if (requestedViews.Count == 0) return new(200, result);
        var readViews = new Dictionary<string, V2TrackViews>(StringComparer.Ordinal);
        var statuses = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var track in result.Tracks)
            (readViews[track.Id], statuses[track.Id]) = await views.ReadAsync(http, execution, sources[track.Id], requestedViews);
        return new(200, result with { Views = readViews, ViewStatus = statuses });
    }

    public async Task<V2Result> FactsAsync(HttpContext http, ProtocolExecutionContext execution, string? ids)
    {
        if (!V2Query.TryIds(ids, out var requested)) return new(400, null);
        var unreadable = requested.Where(id => !V2Ids.TryDecode(id, V2IdKind.Track, out _)).ToArray();
        var read = await reader.ReadFactsAsync(http, execution, requested.Except(unreadable).ToArray());
        return new(200, unreadable.Length == 0 ? read : read with { Missing = read.Missing.Concat(unreadable).ToArray() });
    }

    public async Task<V2Result> GetAsync(HttpContext http, ProtocolExecutionContext execution, string id, string? include, string? view)
    {
        if (!V2Ids.TryDecode(id, V2IdKind.Track, out _)) return new(400, null);
        if (!V2Query.TryNames(include, Includes, out var included) || !V2Query.TryNames(view, V2TrackViewReader.Names, out var requested))
            return new(400, null);
        var deadline = requested.Contains("autoplay") ? PageDeadline(execution) : execution.Deadline;
        using var timeout = requested.Contains("autoplay") ? new CancellationTokenSource(Remaining(deadline), clock) : null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(execution.CancellationToken, timeout?.Token ?? execution.CancellationToken);
        var bounded = timeout == null ? execution : V2AutoplayReader.Bounded(execution, deadline, stop.Token);
        (V2TracksResponse result, IReadOnlyDictionary<string, string> sources) readTrack;
        try { readTrack = await reader.ReadWithSourcesAsync(http, bounded, [id], included.Contains("album")).WaitAsync(stop.Token); }
        catch (OperationCanceledException) when (!execution.CancellationToken.IsCancellationRequested) { return new(503, null); }
        var (result, sources) = readTrack;
        if (result.Tracks.Count == 0) return new(404, null);
        var track = result.Tracks[0];
        var response = new V2TrackResponse(track) { Albums = result.Albums };
        if (requested.Count == 0) return new(200, response);
        (V2TrackViews Views, IReadOnlyDictionary<string, string> Status) readViews;
        try { readViews = await views.ReadAsync(http, bounded, sources[track.Id], requested).WaitAsync(stop.Token); }
        catch (OperationCanceledException) when (!execution.CancellationToken.IsCancellationRequested)
        {
            readViews = (new(), requested.Where(name => name is not ("autoplay" or "credits")).ToDictionary(name => name, _ => "unavailable", StringComparer.Ordinal));
        }
        var (read, status) = readViews;
        if (requested.Contains("credits"))
        {
            var (value, state) = await CreditsAsync(execution, track, sources[track.Id]);
            read = read with { Credits = value };
            status = new Dictionary<string, string>(status) { ["credits"] = state };
        }
        if (requested.Contains("autoplay"))
        {
            var (page, partial) = await autoplay.ReadAsync(http, V2AutoplayReader.Bounded(execution, deadline, execution.CancellationToken), track, sources[track.Id], new(id, 0, 0, []), 25);
            read = read with { Autoplay = page };
            status = new Dictionary<string, string>(status) { ["autoplay"] = partial ? "partial" : page.Tracks.Count == 0 ? "none" : "ok" };
        }
        return new(200, response with { Views = read, ViewStatus = status });
    }

    /// <summary>
    /// One autoplay page. <paramref name="seeds"/> are up to 3 of the listener's other recent songs, whose shared
    /// neighbours come first; <paramref name="exclude"/> are up to 200 songs never to return. Both are optional.
    /// </summary>
    public async Task<V2Result> AutoplayAsync(HttpContext http, ProtocolExecutionContext execution, string id, string? cursor, int limit,
        IEnumerable<string?>? seeds = null, IEnumerable<string?>? exclude = null)
    {
        // The page's time limits count from here, so reading the seed track is part of them.
        var started = clock.GetUtcNow();
        if (limit is < 1 or > 50 || !V2AutoplayReader.TryCursor(id, cursor, out var position) ||
            !V2AutoplayReader.TryHints(id, seeds ?? [], exclude ?? [], out var hints)) return new(400, null);
        var deadline = PageDeadline(execution);
        using var timeout = new CancellationTokenSource(Remaining(deadline), clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(execution.CancellationToken, timeout.Token);
        var bounded = V2AutoplayReader.Bounded(execution, deadline, stop.Token);
        (V2TracksResponse result, IReadOnlyDictionary<string, string> sources) readTrack;
        try
        {
            using (RequestTiming.Current?.Stage("resolve"))
                readTrack = await reader.ReadWithSourcesAsync(http, bounded, [id], false).WaitAsync(stop.Token);
        }
        catch (OperationCanceledException) when (!execution.CancellationToken.IsCancellationRequested) { return new(503, null); }
        var (result, sources) = readTrack;
        if (result.Tracks.Count == 0) return new(cursor == null ? 404 : 400, null);
        var track = result.Tracks[0];
        // A service song first seen by its source id gains a recording once a page remembers it, which changes the id
        // the track reads with; the cursor still names the same song when it carries the id it was asked by.
        if (cursor != null && !SameSeed(position.Seed, id, track)) return new(400, null);
        var (page, _) = await autoplay.ReadAsync(http, V2AutoplayReader.Bounded(execution, deadline, execution.CancellationToken), track, sources[track.Id], position, limit, hints,
            started);
        return new(200, page);
    }

    private static bool SameSeed(string seed, string requested, V2Track track) =>
        seed == V2AutoplayReader.Identity(track) || seed == requested || track.Aliases.Contains(seed, StringComparer.Ordinal) ||
        V2Ids.TryDecode(seed, V2IdKind.Track, out var decoded) && decoded.Source is { } source &&
        (source == requested || track.Aliases.Contains(source, StringComparer.Ordinal));

    private async Task<(V2TrackCreditsView? Value, string Status)> CreditsAsync(ProtocolExecutionContext execution, V2Track track, string source)
    {
        if (credits == null) return (null, "unavailable");
        try
        {
            var value = await credits.ReadAsync(execution, track, source);
            return value == null || value.Samples.Count + value.SampledBy.Count + value.Covers.Count + value.CoveredBy.Count == 0
                ? (null, "none") : (value, "ok");
        }
        catch (Exception error) when (error is allstarr.Providers.MusicBrainz.MusicBrainzLookupException or HttpRequestException ||
            error is OperationCanceledException && !execution.CancellationToken.IsCancellationRequested)
        {
            // MusicBrainz refused, was down or too slow; the track still answers and the app can ask again later.
            logger?.LogInformation("Track credits are unavailable ({ErrorType})", error.GetType().Name);
            return (null, "unavailable");
        }
    }

    private DateTimeOffset PageDeadline(ProtocolExecutionContext execution) =>
        execution.Deadline < clock.GetUtcNow().AddSeconds(5) ? execution.Deadline : clock.GetUtcNow().AddSeconds(5);

    private TimeSpan Remaining(DateTimeOffset deadline)
    {
        var duration = deadline - clock.GetUtcNow();
        return duration > TimeSpan.Zero ? duration : TimeSpan.Zero;
    }
}
