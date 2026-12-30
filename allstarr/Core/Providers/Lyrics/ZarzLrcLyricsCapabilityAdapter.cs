using allstarr.Core.Caching;
using System.Text.Json;
using allstarr.Providers.Contracts;

namespace allstarr.Core.Providers.Lyrics;

// Apple Music lyrics through the public Zarz-LRC service, keyed by Apple song id.
public sealed class ZarzLrcLyricsCapabilityAdapter(HttpClient http, IApplicationCache? cache, Func<TimeSpan>? lyricsTtl = null)
    : AppleSongLyricsCapabilityAdapter(http, cache, lyricsTtl)
{
    public const string HttpClientName = "ZarzLrcLyrics";
    internal const string LyricsEndpoint = "https://api.zarz.moe/apple-music/lyrics";

    public override string ProviderId => "zarzlrc";

    protected override async Task<ProviderOutcome<ProviderLyricsResult>> ReadSongAsync(
        ProviderLyricsRequest request, string id, bool exact, CancellationToken token)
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
}
