using allstarr.Core.Caching;
using System.Globalization;
using System.Net;
using System.Text.Json;
using allstarr.Core.Capabilities;

namespace allstarr.Core.Providers.Lyrics;

// Apple Music lyrics through the public Zarz-LRC service, keyed by Apple song id.
public sealed class ZarzLrcLyricsCapabilityAdapter : MetadataLyricsCapabilityAdapter
{
    public const string HttpClientName = "ZarzLrcLyrics";
    internal const string LyricsEndpoint = "https://api.zarz.moe/apple-music/lyrics";
    internal const string SearchEndpoint = "https://itunes.apple.com/search";
    private static readonly ProviderError SearchThrottled = new(ProviderErrorKind.RateLimited, TimeSpan.FromMinutes(1));
    private readonly IApplicationCache? _cache;

    public ZarzLrcLyricsCapabilityAdapter(HttpClient http, IApplicationCache? cache, Func<TimeSpan>? lyricsTtl = null)
        : base(http, cache, TimeProvider.System, new(TimeProvider.System), null, lyricsTtl) => _cache = cache;

    public override string ProviderId => "zarzlrc";
    protected override bool RequiresArtist => false;
    protected override int MaximumResponseBytes => 4_000_000;
    // Two hops: the Apple id lookup, then the lyrics.
    protected override TimeSpan LookupBudget => TimeSpan.FromSeconds(4);
    private protected override LyricsSpeculationMode Speculation => LyricsSpeculationMode.RecentHealthy;
    protected override string CacheScope(ProviderLyricsRequest request) =>
        PlatformId(request) != null ? "platform:" + Hash(request.ProviderTrackId.Value) + ":" : "";

    protected override async Task<ProviderOutcome<ProviderLyricsResult>> ReadLyricsAsync(ProviderLyricsRequest request, CancellationToken token)
    {
        if (PlatformId(request) is { } known) return await ReadSongAsync(request, known, exact: true, token);
        // iTunes search cannot look up by ISRC, so a title match needs a duration to tell versions apart.
        if (string.IsNullOrWhiteSpace(request.TrackTitle) || request.ArtistNames.Count == 0 || request.DurationSeconds is not > 0)
            return Unavailable();
        var found = await FindSongIdsAsync(request, token);
        if (found.Error != null) return ProviderOutcome<ProviderLyricsResult>.Failure(found.Error);
        foreach (var id in found.Ids)
        {
            var result = await ReadSongAsync(request, id, exact: false, token);
            if (!result.IsSuccess || result.RequireValue().Availability == ProviderLyricsAvailabilityState.Available) return result;
        }
        return Unavailable();
    }

    private async Task<(IReadOnlyList<string> Ids, ProviderError? Error)> FindSongIdsAsync(ProviderLyricsRequest request, CancellationToken token)
    {
        var key = $"lyrics:v3:{ProviderId}:apple-id:" + Hash(JsonSerializer.Serialize(new
        {
            Title = request.TrackTitle!.Trim(),
            Artists = request.ArtistNames.Select(artist => artist.Trim()).ToArray(),
            request.DurationSeconds
        }));
        if (_cache != null && !request.Refresh)
        {
            try
            {
                if (await _cache.GetStringAsync(key) is { } cached)
                    return (cached.Split(',', StringSplitOptions.RemoveEmptyEntries), null);
            }
            catch (Exception exception) when (exception is not OperationCanceledException) { }
        }
        var term = Uri.EscapeDataString(request.ArtistNames[0] + " " + request.TrackTitle);
        var response = await GetResponseAsync(new($"{SearchEndpoint}?term={term}&media=music&entity=song&limit=10"), token, "application/json");
        // The iTunes Search API answers 403 when a caller goes over its request allowance.
        if (response.StatusCode == HttpStatusCode.Forbidden) return (Array.Empty<string>(), SearchThrottled);
        if (response.Error != null) return (Array.Empty<string>(), response.Error);
        var ids = response.Content == null ? Array.Empty<string>() : ReadSearch(request, response.Content);
        if (_cache != null)
        {
            try { await _cache.SetStringAsync(key, string.Join(',', ids), ids.Count > 0 ? TimeSpan.FromDays(30) : TimeSpan.FromDays(1)); }
            catch (Exception exception) when (exception is not OperationCanceledException) { }
        }
        return (ids, null);
    }

    private static IReadOnlyList<string> ReadSearch(ProviderLyricsRequest request, string content)
    {
        using var document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 16 });
        if (!document.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            throw new JsonException("Expected search results.");
        var matches = new List<(string Id, double Gap)>();
        foreach (var item in results.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || Text(item, "kind") != "song" ||
                !item.TryGetProperty("trackId", out var trackId) || trackId.ValueKind != JsonValueKind.Number ||
                !trackId.TryGetInt64(out var id) || id <= 0 ||
                !item.TryGetProperty("trackTimeMillis", out var length) || length.ValueKind != JsonValueKind.Number ||
                !length.TryGetInt64(out var ms) || ms <= 0) continue;
            var seconds = ms / 1000d;
            if (!MatchesIdentity(request, Text(item, "trackName"), Text(item, "artistName"), seconds, Text(item, "collectionName"))) continue;
            matches.Add((id.ToString(CultureInfo.InvariantCulture), Math.Abs(seconds - request.DurationSeconds!.Value)));
        }
        return matches.OrderBy(match => match.Gap).Select(match => match.Id).Distinct(StringComparer.Ordinal).Take(2).ToArray();
    }

    private async Task<ProviderOutcome<ProviderLyricsResult>> ReadSongAsync(ProviderLyricsRequest request, string id, bool exact, CancellationToken token)
    {
        var response = await GetAsync(new($"{LyricsEndpoint}?id={id}&v=2"), token, "application/json");
        if (response.Error != null) return ProviderOutcome<ProviderLyricsResult>.Failure(response.Error);
        if (string.IsNullOrWhiteSpace(response.Content)) return Unavailable();
        using var document = JsonDocument.Parse(response.Content, new JsonDocumentOptions { MaxDepth = 64 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("metadata", out _)) return ContractFailure();
        var track = root.TryGetProperty("trackInfo", out var info) && info.ValueKind == JsonValueKind.Object ? info : default;
        long? durationMs = track.ValueKind == JsonValueKind.Object && track.TryGetProperty("durationInMillis", out var length) &&
            length.ValueKind == JsonValueKind.Number && length.TryGetInt64(out var ms) && ms > 0 ? ms : null;
        if (request.DurationSeconds is > 0 && durationMs is { } known && Math.Abs(known / 1000d - request.DurationSeconds.Value) > 5)
            return Unavailable();
        var isrc = Text(track, "isrc");
        if (!string.IsNullOrWhiteSpace(request.Isrc) && !string.IsNullOrWhiteSpace(isrc) &&
            !string.Equals(request.Isrc, isrc, StringComparison.OrdinalIgnoreCase)) return Unavailable();
        if (!exact && request.DurationSeconds is > 0 && durationMs == null) return Unavailable();

        var result = Unavailable();
        if (Text(root, "ttmlContent") is { Length: > 0 } ttml)
        {
            result = ParseTtml(ttml);
            if (!result.IsSuccess) return result;
        }
        if (result.RequireValue().Availability != ProviderLyricsAvailabilityState.Available)
        {
            var synced = Text(root, "syncType") is not ("Unsynced" or null) ? Text(root, "lrc") : null;
            if (!string.IsNullOrWhiteSpace(synced) && allstarr.Core.Music.MusicLyrics.ParseSyncedLines(synced).Count > 0)
                result = ProviderOutcome<ProviderLyricsResult>.Success(new(ProviderLyricsAvailabilityState.Available, ProviderId,
                    ProviderLyricsFormat.LineTimed, synced, "sha256:" + Hash(synced)));
            else if (Text(root, "plain") is { } plain && !string.IsNullOrWhiteSpace(plain))
                result = ProviderOutcome<ProviderLyricsResult>.Success(new(ProviderLyricsAvailabilityState.Available, ProviderId,
                    ProviderLyricsFormat.PlainText, plain, "sha256:" + Hash(plain)));
            else return Unavailable();
        }
        return ProviderOutcome<ProviderLyricsResult>.Success(result.RequireValue() with
        {
            Metadata = new(id, Text(track, "name"), Text(track, "artistName"), Text(track, "albumName"), durationMs)
        });
    }

    private static string? PlatformId(ProviderLyricsRequest request)
    {
        var value = request.ProviderTrackId.Value;
        if (!value.StartsWith("apple:", StringComparison.Ordinal)) return null;
        var id = value[6..];
        return id.Length is > 0 and <= 20 && id[0] != '0' && id.All(char.IsAsciiDigit) ? id : null;
    }

    private static string? Text(JsonElement element, string key) => element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
