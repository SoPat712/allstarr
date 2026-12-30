using allstarr.Core.Caching;
using System.Text.Json;
using allstarr.Providers.Contracts;

namespace allstarr.Core.Providers.Lyrics;

public sealed class LrcRedCapabilityAdapter(
    HttpClient http, IApplicationCache? cache, Func<TimeSpan>? lyricsTtl = null, TimeProvider? timeProvider = null)
    : PublicLyricsCapabilityAdapter(http, cache, lyricsTtl)
{
    public const string HttpClientName = "LrcRed";
    protected override TimeProvider Clock => timeProvider ?? TimeProvider.System;
    private protected override LyricsSpeculationMode Speculation => LyricsSpeculationMode.Unrestricted;
    public override string ProviderId => "lrcred";
    // Lyrics stored before a found song was compared with the asked one may be another version's.
    protected override string CacheScope(ProviderLyricsRequest request) => "compared:";

    protected override async Task<ProviderOutcome<ProviderLyricsResult>> ReadAsync(ProviderLyricsRequest request, CancellationToken token)
    {
        ProviderOutcome<ProviderLyricsResult>? direct = null;
        if (!string.IsNullOrWhiteSpace(request.Isrc))
        {
            direct = await ReadTtmlAsync(request.Isrc, token);
            if (direct.IsSuccess && direct.RequireValue().Content != null ||
                direct.Error is { Kind: ProviderErrorKind.RateLimited }) return direct;
        }
        if (direct == null && !string.IsNullOrWhiteSpace(request.TrackTitle) && request.ArtistNames.Count == 0)
            return ProviderOutcome<ProviderLyricsResult>.Failure(ProviderError.LyricsArtistRequired());
        if (string.IsNullOrWhiteSpace(request.TrackTitle) || request.ArtistNames.Count == 0) return direct ?? Unavailable();
        var response = await GetAsync(new("https://lrc.red/match.json?" + MetadataQuery(request, "track")), token);
        if (response.Error != null) return ProviderOutcome<ProviderLyricsResult>.Failure(response.Error);
        if (response.Content == null) return direct is { IsSuccess: false } ? direct : Unavailable();
        using var document = JsonDocument.Parse(response.Content, new JsonDocumentOptions { MaxDepth = 16 });
        if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("hits", out var hits) || hits.ValueKind != JsonValueKind.Array) return ContractFailure();
        var isrc = MatchingIsrc(request, hits);
        if (string.IsNullOrEmpty(isrc) || isrc == request.Isrc) return direct is { IsSuccess: false } ? direct : Unavailable();
        return await ReadTtmlAsync(isrc, token);
    }

    // The service lists other versions and other artists' songs of the name as well, not always the asked one first.
    private static string? MatchingIsrc(ProviderLyricsRequest request, JsonElement hits)
    {
        var matches = new List<(string Isrc, int Guests, double Gap)>();
        foreach (var hit in hits.EnumerateArray())
        {
            if (hit.ValueKind != JsonValueKind.Object) throw new JsonException("Expected a song.");
            double? length = hit.TryGetProperty("duration", out var duration) && duration.ValueKind == JsonValueKind.Number ? duration.GetDouble() : null;
            var (title, artist) = (Text(hit, "title"), Text(hit, "artist"));
            if (Text(hit, "isrc")?.Trim() is not { Length: > 0 } isrc ||
                !MetadataLyricsCapabilityAdapter.MatchesIdentity(request, title, artist, length, Text(hit, "album"))) continue;
            matches.Add((isrc, LyricsCandidateMatcher.OtherGuests(request, title, artist),
                request.DurationSeconds is > 0 && length != null ? Math.Abs(length.Value - request.DurationSeconds.Value) : 0));
        }
        return matches.OrderBy(match => match.Guests).ThenBy(match => match.Gap).Select(match => match.Isrc).FirstOrDefault();
    }

    private static string? Text(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private async Task<ProviderOutcome<ProviderLyricsResult>> ReadTtmlAsync(string isrc, CancellationToken token)
    {
        var response = await GetAsync(new($"https://lrc.red/s/{Uri.EscapeDataString(isrc)}.ttml"), token);
        return response.Error != null ? ProviderOutcome<ProviderLyricsResult>.Failure(response.Error)
            : response.Content == null ? Unavailable() : ParseTtml(response.Content);
    }
}
