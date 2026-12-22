using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using allstarr.Core.Music;
using allstarr.Core.Settings;
using allstarr.Models.Domain;
using allstarr.Services.Jellyfin;
using allstarr.Services.Local;
using allstarr.Services.Subsonic;

namespace allstarr.Core.Protocols;

public sealed class CleanOnlyProtocolContent(IEffectiveProviderPolicyResolver policies,
    JellyfinProxyService jellyfin, IProtocolProviderGateway providers)
{
    public const string UnavailableMessage = "Only verified clean recordings are available for this listener.";

    // A playlist page waits this long in total for clean versions, the same as one search waits for its sources.
    internal static readonly TimeSpan CounterpartPageBudget = CleanCounterpartLookups.PageBudget;

    // Found clean versions, shared with the synced playlist pages, which search through the same providers.
    internal CleanCounterpartLookups Counterparts { get; } = new();

    /// <summary>
    /// The clean version of each explicit playlist song, looked up a few at a time. Only the songs answered within the
    /// page budget are returned; the rest keep looking in the background and are kept for the next visit.
    /// </summary>
    internal Task<IReadOnlyDictionary<string, Song?>> CounterpartsAsync(ProtocolExecutionContext protocol,
        IReadOnlyDictionary<string, Song> wanted) => Counterparts.FindAsync(protocol, wanted, providers);

    public async Task<bool> IsActiveAsync(ProtocolExecutionContext context) =>
        (context.Actor?.EffectiveUserId is { } user
            ? await policies.ResolveForUserAsync(user, context.CancellationToken)
            : context.Policy ?? await policies.ResolveAsync(context.CancellationToken)).Preferences.ExplicitFilter == "CleanOnly";

    public async Task<bool> AllowsAsync(HttpContext http, string id, bool artwork = false)
    {
        var context = http.GetProtocolExecutionContext();
        if (context == null) return (await policies.ResolveAsync(http.RequestAborted)).Preferences.ExplicitFilter != "CleanOnly";
        if (!await IsActiveAsync(context)) return true;
        var parsed = LocalLibraryService.ParseExternalResource(id);
        if (parsed.isExternal)
        {
            if (artwork && parsed.type == "album")
                return (await providers.GetAlbumAsync(context, parsed.provider!, parsed.externalId!))?.IsExplicit == false;
            if (artwork && parsed.type == "artist")
                return await providers.GetArtistAsync(context, parsed.provider!, parsed.externalId!) != null;
            if (parsed.type != "song") return false;
            var song = await providers.GetSongAsync(context, parsed.provider!, parsed.externalId!);
            return song != null && CleanRecordingPolicy.IsVerifiedClean(song);
        }
        try
        {
            JsonNode? item;
            if (context.Protocol == ProtocolKind.Jellyfin)
            {
                var (body, status) = await jellyfin.GetJsonAsync(
                    JellyfinItemRoutes.Item(context.VerifiedBackendPrincipalId, id),
                    queryParams: JellyfinCredentials(http), clientHeaders: http.Request.Headers, cancellationToken: http.RequestAborted);
                using (body)
                    item = status == 200 && body != null ? JsonNode.Parse(body.RootElement.GetRawText()) : null;
            }
            else
            {
                var parameters = http.Items.TryGetValue(allstarr.Filters.SubsonicAuthFilter.RequestParametersItemKey, out var value) &&
                    value is SubsonicRequestParameters supplied ? supplied : SubsonicRequestParameters.FromDictionary(
                        http.Request.Query.ToDictionary(pair => pair.Key, pair => pair.Value.ToString()));
                var response = await http.RequestServices.GetRequiredService<SubsonicProxyService>().RelayRawAsync("rest/getSong.view", parameters.SetValue("id", id).SetValue("f", "json"), http.RequestAborted);
                var envelope = response.IsSuccessStatusCode ? JsonNode.Parse(response.Body)?["subsonic-response"] as JsonObject : null;
                item = envelope != null && Text(envelope, "status") == "ok" ? envelope["song"] : null;
            }
            return item is JsonObject row && AllowsRow(row, id, context.Protocol, artwork);
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or HttpRequestException) { return false; }
    }

    /// <summary>
    /// Whether the media server's own row for this item is verified clean: the one check for a single item and for a
    /// list of them read together.
    /// </summary>
    internal static bool AllowsRow(JsonObject row, string id, ProtocolKind protocol, bool artwork = false) =>
        Text(row, protocol == ProtocolKind.Jellyfin ? "Id" : "id") == id &&
        (protocol != ProtocolKind.Jellyfin || Text(row, "Type") == "Audio" || artwork && Text(row, "Type") == "MusicAlbum") &&
        Rating(row, protocol) is 0 or 3;

    public async Task<bool> IsPlaylistAsync(HttpContext http)
    {
        if (http.Request.Path.Value?.Contains("playlist", StringComparison.OrdinalIgnoreCase) == true) return true;
        var parent = http.Request.Query["ParentId"].ToString();
        if (parent.Length == 0 || http.GetProtocolExecutionContext() is not { Protocol: ProtocolKind.Jellyfin } context) return false;
        const string key = "allstarr.clean-only.playlist-parent";
        if (http.Items.TryGetValue(key, out var known)) return known is true;
        var (body, status) = await jellyfin.GetJsonAsync(
            JellyfinItemRoutes.Item(context.VerifiedBackendPrincipalId, parent),
            queryParams: JellyfinCredentials(http), clientHeaders: http.Request.Headers, cancellationToken: http.RequestAborted);
        using (body)
        {
            var playlist = status == 200 && body != null && body.RootElement.TryGetProperty("Type", out var type) && type.GetString() == "Playlist";
            http.Items[key] = playlist;
            return playlist;
        }
    }

    private static Dictionary<string, string> JellyfinCredentials(HttpContext http) => http.Request.Query
        .Where(pair => pair.Key.Equals("api_key", StringComparison.OrdinalIgnoreCase) ||
            pair.Key.Equals("ApiKey", StringComparison.OrdinalIgnoreCase) || pair.Key.Equals("access_token", StringComparison.OrdinalIgnoreCase))
        .ToDictionary(pair => pair.Key, pair => pair.Value.ToString(), StringComparer.OrdinalIgnoreCase);

    internal static int? Rating(JsonObject row, ProtocolKind protocol) =>
        Rating(Text(row, protocol == ProtocolKind.Jellyfin ? "OfficialRating" : "explicitStatus"));

    internal static int? Rating(string? value) => value?.Trim().ToLowerInvariant() switch
    { "clean" or "notexplicit" or "not explicit" => 0, "edited" => 3, "explicit" => 1, _ => null };

    internal static string Text(JsonObject row, string key) => row[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    internal static Song Song(JsonObject row, ProtocolKind protocol) => protocol == ProtocolKind.Jellyfin
        ? new Song
        {
            Id = Text(row, "Id"),
            Title = Text(row, "Name"),
            Album = Text(row, "Album"),
            Artist = row["Artists"] is JsonArray artists ? artists.FirstOrDefault()?.GetValue<string>() ?? "" : Text(row, "AlbumArtist"),
            Duration = row["RunTimeTicks"] is JsonValue ticks && ticks.TryGetValue<long>(out var duration) ? (int)(duration / TimeSpan.TicksPerSecond) : null,
            ExplicitContentLyrics = Rating(row, protocol)
        }
        : new Song
        {
            Id = Text(row, "id"),
            Title = Text(row, "title"),
            Album = Text(row, "album"),
            Artist = Text(row, "artist"),
            Duration = row["duration"] is JsonValue seconds && seconds.TryGetValue<int>(out var secondsValue) ? secondsValue : null,
            ExplicitContentLyrics = Rating(row, protocol)
        };
}

/// <summary>
/// Clean versions of explicit songs, searched a few at a time within one page budget and kept per listener, so a page
/// with many explicit songs waits once rather than once per song.
/// </summary>
internal sealed class CleanCounterpartLookups
{
    // A playlist page waits this long in total for clean versions, the same as one search waits for its sources.
    internal static readonly TimeSpan PageBudget = TimeSpan.FromSeconds(3.5);
    private const int CounterpartSearches = 8;
    // A lookup the page stopped waiting for keeps going this long, so the next visit can take its answer.
    private static readonly TimeSpan CounterpartBackgroundBudget = TimeSpan.FromSeconds(30);
    // Found clean versions are kept as long as provider search answers are by default.
    private static readonly TimeSpan CounterpartKept = TimeSpan.FromHours(1);
    private const int CounterpartEntries = 5000;
    private readonly ConcurrentDictionary<string, CounterpartLookup> _counterparts = new(StringComparer.Ordinal);

    private sealed record CounterpartLookup(Lazy<Task<Song?>> Work, DateTimeOffset Started);

    /// <summary>
    /// The clean version of each explicit playlist song, looked up a few at a time. Only the songs answered within the
    /// page budget are returned; the rest keep looking in the background and are kept for the next visit.
    /// </summary>
    internal async Task<IReadOnlyDictionary<string, Song?>> FindAsync(ProtocolExecutionContext protocol,
        IReadOnlyDictionary<string, Song> wanted, IProtocolProviderGateway providers)
    {
        if (wanted.Count == 0) return new Dictionary<string, Song?>(StringComparer.Ordinal);
        var owner = $"{protocol.BackendInstanceId}\u001f{protocol.VerifiedBackendPrincipalId}\u001f{protocol.Actor?.EffectiveUserId}";
        var stop = new CancellationTokenSource(CounterpartBackgroundBudget);
        var background = allstarr.Core.ClientApiV2.V2AutoplayReader.Bounded(protocol, DateTimeOffset.UtcNow.Add(CounterpartBackgroundBudget), stop.Token);
        var slots = new SemaphoreSlim(CounterpartSearches);
        var work = wanted.ToDictionary(pair => pair.Key,
            pair => Counterpart(owner + "\u001f" + pair.Key, pair.Value, background, slots, providers), StringComparer.Ordinal);
        var all = Task.WhenAll(work.Values);
        _ = all.ContinueWith(_ => stop.Dispose(), TaskScheduler.Default);
        try { await all.WaitAsync(PageBudget, protocol.CancellationToken); }
        catch (TimeoutException) { }
        return work.Where(pair => pair.Value.IsCompletedSuccessfully)
            .ToDictionary(pair => pair.Key, pair => pair.Value.Result, StringComparer.Ordinal);
    }

    private Task<Song?> Counterpart(string slot, Song source, ProtocolExecutionContext background, SemaphoreSlim slots,
        IProtocolProviderGateway providers)
    {
        var now = DateTimeOffset.UtcNow;
        if (_counterparts.Count >= CounterpartEntries)
        {
            foreach (var pair in _counterparts)
                if (pair.Value.Started.Add(CounterpartKept) <= now) _counterparts.TryRemove(pair);
            if (_counterparts.Count >= CounterpartEntries)
                foreach (var pair in _counterparts)
                    if (pair.Value.Work.IsValueCreated && pair.Value.Work.Value.IsCompleted) _counterparts.TryRemove(pair);
        }
        var lookup = _counterparts.GetOrAdd(slot, _ => new(new Lazy<Task<Song?>>(SearchAsync), now));
        if (lookup.Started.Add(CounterpartKept) <= now)
        {
            _counterparts.TryRemove(KeyValuePair.Create(slot, lookup));
            lookup = _counterparts.GetOrAdd(slot, _ => new(new Lazy<Task<Song?>>(SearchAsync), now));
        }
        return Forget(lookup);

        // A failed or empty lookup is not kept, so the next visit asks again.
        async Task<Song?> Forget(CounterpartLookup lookup)
        {
            var replacement = await lookup.Work.Value;
            if (replacement == null) _counterparts.TryRemove(KeyValuePair.Create(slot, lookup));
            return replacement;
        }

        async Task<Song?> SearchAsync()
        {
            try
            {
                await slots.WaitAsync(background.CancellationToken);
                try
                {
                    var result = await providers.SearchAsync(background, CleanRecordingPolicy.CounterpartQuery(source), 20, 0, 0);
                    return result.Songs.FirstOrDefault(candidate => CleanRecordingPolicy.IsCounterpart(source, candidate));
                }
                finally { slots.Release(); }
            }
            catch (Exception) { return null; }
        }
    }
}
