using allstarr.Core.Caching;
using System.Globalization;
using System.Net;
using System.Text.Json;
using allstarr.Providers.Contracts;

namespace allstarr.Core.Providers.Lyrics;

/// <summary>
/// A public service that has Apple Music's lyrics by Apple song id. An Apple song brings its id; any other song is found
/// through the iTunes Search API, once for all of these services.
/// </summary>
public abstract class AppleSongLyricsCapabilityAdapter : MetadataLyricsCapabilityAdapter
{
    internal const string SearchEndpoint = "https://itunes.apple.com/search";
    private static readonly ProviderError SearchThrottled = new(ProviderErrorKind.RateLimited, TimeSpan.FromMinutes(1));
    // Two services asked about one song at the same time make one search: the second waits here and finds it stored.
    private static readonly SemaphoreSlim[] Searching = [.. Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1))];
    private readonly IApplicationCache? _cache;

    private protected AppleSongLyricsCapabilityAdapter(HttpClient http, IApplicationCache? cache, Func<TimeSpan>? lyricsTtl)
        : base(http, cache, TimeProvider.System, new(TimeProvider.System), null, lyricsTtl) => _cache = cache;

    protected override bool RequiresArtist => false;
    protected override int MaximumResponseBytes => 4_000_000;
    private protected override LyricsSpeculationMode Speculation => LyricsSpeculationMode.RecentHealthy;
    protected override string CacheScope(ProviderLyricsRequest request) =>
        PlatformId(request) != null ? "platform:" + Hash(request.ProviderTrackId.Value) + ":" : "";

    /// <param name="exact">Whether the id is the song's own, not one a search found.</param>
    protected abstract Task<ProviderOutcome<ProviderLyricsResult>> ReadSongAsync(
        ProviderLyricsRequest request, string id, bool exact, CancellationToken token);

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
        var key = "lyrics:v4:apple-id:" + Hash(JsonSerializer.Serialize(new
        {
            Title = request.TrackTitle!.Trim(),
            Artists = request.ArtistNames.Select(artist => artist.Trim()).ToArray(),
            request.DurationSeconds
        }));
        if (_cache == null) return await SearchSongIdsAsync(request, token);
        var gate = Searching[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)Searching.Length];
        await gate.WaitAsync(token);
        try
        {
            if (!request.Refresh)
            {
                try
                {
                    if (await _cache.GetStringAsync(key) is { } cached)
                        return (cached.Split(',', StringSplitOptions.RemoveEmptyEntries), null);
                }
                catch (Exception exception) when (exception is not OperationCanceledException) { }
            }
            var found = await SearchSongIdsAsync(request, token);
            if (found.Error != null) return found;
            try { await _cache.SetStringAsync(key, string.Join(',', found.Ids), found.Ids.Count > 0 ? TimeSpan.FromDays(30) : TimeSpan.FromDays(1)); }
            catch (Exception exception) when (exception is not OperationCanceledException) { }
            return found;
        }
        finally { gate.Release(); }
    }

    private async Task<(IReadOnlyList<string> Ids, ProviderError? Error)> SearchSongIdsAsync(ProviderLyricsRequest request, CancellationToken token)
    {
        var term = Uri.EscapeDataString(request.ArtistNames[0] + " " + request.TrackTitle);
        var response = await GetResponseAsync(new($"{SearchEndpoint}?term={term}&media=music&entity=song&limit=10"), token, "application/json");
        // The iTunes Search API answers 403 when a caller goes over its request allowance.
        if (response.StatusCode == HttpStatusCode.Forbidden) return (Array.Empty<string>(), SearchThrottled);
        if (response.Error != null) return (Array.Empty<string>(), response.Error);
        return (response.Content == null ? Array.Empty<string>() : ReadSearch(request, response.Content), null);
    }

    private static IReadOnlyList<string> ReadSearch(ProviderLyricsRequest request, string content)
    {
        using var document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 16 });
        if (!document.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            throw new JsonException("Expected search results.");
        var matches = new List<(string Id, int Guests, double Gap)>();
        foreach (var item in results.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || Text(item, "kind") != "song" ||
                !item.TryGetProperty("trackId", out var trackId) || trackId.ValueKind != JsonValueKind.Number ||
                !trackId.TryGetInt64(out var id) || id <= 0 ||
                !item.TryGetProperty("trackTimeMillis", out var length) || length.ValueKind != JsonValueKind.Number ||
                !length.TryGetInt64(out var ms) || ms <= 0) continue;
            var seconds = ms / 1000d;
            if (!MatchesIdentity(request, Text(item, "trackName"), Text(item, "artistName"), seconds, Text(item, "collectionName"))) continue;
            matches.Add((id.ToString(CultureInfo.InvariantCulture),
                LyricsCandidateMatcher.OtherGuests(request, Text(item, "trackName"), Text(item, "artistName")), Math.Abs(seconds - request.DurationSeconds!.Value)));
        }
        return matches.OrderBy(match => match.Guests).ThenBy(match => match.Gap).Select(match => match.Id).Distinct(StringComparer.Ordinal).Take(2).ToArray();
    }

    private static string? PlatformId(ProviderLyricsRequest request)
    {
        var value = request.ProviderTrackId.Value;
        if (!value.StartsWith("apple:", StringComparison.Ordinal)) return null;
        var id = value[6..];
        return id.Length is > 0 and <= 20 && id[0] != '0' && id.All(char.IsAsciiDigit) ? id : null;
    }

    protected static string? Text(JsonElement element, string key) => element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
