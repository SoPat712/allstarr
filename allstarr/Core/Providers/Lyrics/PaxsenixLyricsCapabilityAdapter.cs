using allstarr.Core.Caching;
using System.Text.Json;
using allstarr.Providers.Contracts;

namespace allstarr.Core.Providers.Lyrics;

// Apple Music lyrics through the public Paxsenix service, keyed by Apple song id.
public sealed class PaxsenixLyricsCapabilityAdapter(HttpClient http, IApplicationCache? cache, Func<TimeSpan>? lyricsTtl = null)
    : AppleSongLyricsCapabilityAdapter(http, cache, lyricsTtl)
{
    public const string HttpClientName = "PaxsenixLyrics";
    internal const string LyricsEndpoint = "https://lyrics.paxsenix.org/apple-music/lyrics";

    public override string ProviderId => "paxsenix";

    protected override async Task<ProviderOutcome<ProviderLyricsResult>> ReadSongAsync(
        ProviderLyricsRequest request, string id, bool exact, CancellationToken token)
    {
        var response = await GetAsync(new($"{LyricsEndpoint}?id={id}"), token, "application/json");
        if (response.Error != null) return ProviderOutcome<ProviderLyricsResult>.Failure(response.Error);
        if (string.IsNullOrWhiteSpace(response.Content)) return Unavailable();
        using var document = JsonDocument.Parse(response.Content, new JsonDocumentOptions { MaxDepth = 64 });
        var root = document.RootElement;
        if (Text(root, "type") is not { } timing) return ContractFailure();
        if (Text(root, "ttmlContent") is { Length: > 0 } ttml)
        {
            var result = ParseTtml(ttml);
            if (!result.IsSuccess || result.RequireValue().Availability == ProviderLyricsAvailabilityState.Available) return result;
        }
        var synced = timing is "Syllable" or "Line" ? Text(root, "lrc") : null;
        if (!string.IsNullOrWhiteSpace(synced) && allstarr.Core.Music.MusicLyrics.ParseSyncedLines(synced).Count > 0)
            return ProviderOutcome<ProviderLyricsResult>.Success(new(ProviderLyricsAvailabilityState.Available, ProviderId,
                ProviderLyricsFormat.LineTimed, synced, "sha256:" + Hash(synced)));
        return Text(root, "plain") is { } plain && !string.IsNullOrWhiteSpace(plain)
            ? ProviderOutcome<ProviderLyricsResult>.Success(new(ProviderLyricsAvailabilityState.Available, ProviderId,
                ProviderLyricsFormat.PlainText, plain, "sha256:" + Hash(plain)))
            : Unavailable();
    }
}
