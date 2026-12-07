using System.Text.Json;
using System.Threading.RateLimiting;
using allstarr.Core.Caching;
using allstarr.Core.Music;
using allstarr.Services.Common;

namespace allstarr.Core.Providers.Deezer;

public sealed record DeezerPublicTrack(long Id, string Title, string Artist, string? Album, string? Isrc, int? DurationSeconds)
{
    public SimilarTrackSuggestion Suggestion => new(Artist, Title);
}

public sealed record DeezerPublicPlaylist(long Id, string Title, int TrackCount);

/// <summary>
/// Deezer's public catalog API, which answers without an account: artist radio, genre charts and public playlists.
/// It is shared by every listener on one address, so requests are paced below Deezer's limit of about 50 per
/// 5 seconds, answers are cached, and nothing about the listener is sent.
/// </summary>
public sealed class DeezerPublicCatalog(IHttpClientFactory clients, IApplicationCache? cache = null,
    ILogger<DeezerPublicCatalog>? logger = null) : IDisposable
{
    public const string ClientName = nameof(DeezerPublicCatalog);
    public const long ChartsAccountId = 637006841;
    private const int MaximumResponseBytes = 1024 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);
    // Leaves room under Deezer's per-address limit for the Deezer streaming provider on the same server.
    private readonly SlidingWindowRateLimiter _limit = new(new SlidingWindowRateLimiterOptions
    {
        PermitLimit = 40,
        Window = TimeSpan.FromSeconds(5),
        SegmentsPerWindow = 5,
        QueueLimit = 64,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst
    });

    public async Task<long?> FindArtistIdAsync(string name, CancellationToken token)
    {
        var wanted = FuzzyMatcher.NormalizeForMatching(name);
        if (wanted.Length == 0) return null;
        using var document = await GetAsync($"search/artist?q={Uri.EscapeDataString(name)}&limit=5", TimeSpan.FromDays(1), token);
        var id = Data(document.RootElement).Where(item => FuzzyMatcher.NormalizeForMatching(Text(item, "name") ?? "") == wanted)
            .Select(item => Number(item, "id")).FirstOrDefault(id => id > 0);
        return id > 0 ? id : null;
    }

    /// <summary>Deezer's radio for an artist: songs by the artist and by artists listened to alongside it.</summary>
    public async Task<IReadOnlyList<DeezerPublicTrack>> ArtistRadioAsync(long artistId, CancellationToken token)
    {
        using var document = await GetAsync($"artist/{artistId}/radio?limit=50", TimeSpan.FromHours(6), token);
        return Tracks(document.RootElement);
    }

    public async Task<IReadOnlyList<(int Id, string Name)>> GenresAsync(CancellationToken token)
    {
        using var document = await GetAsync("genre", TimeSpan.FromDays(1), token);
        return Data(document.RootElement).Select(item => ((int)Number(item, "id"), Text(item, "name") ?? ""))
            .Where(item => item.Item2.Length > 0).ToArray();
    }

    /// <summary>The top songs of a genre; genre 0 is the overall chart.</summary>
    public async Task<IReadOnlyList<DeezerPublicTrack>> ChartTracksAsync(int genreId, CancellationToken token)
    {
        using var document = await GetAsync($"chart/{genreId}/tracks?limit=100", TimeSpan.FromHours(5), token);
        return Tracks(document.RootElement);
    }

    public async Task<IReadOnlyList<DeezerPublicPlaylist>> SearchPlaylistsAsync(string query, CancellationToken token)
    {
        using var document = await GetAsync($"search/playlist?q={Uri.EscapeDataString(query)}&limit=10", TimeSpan.FromHours(12), token);
        return Playlists(document.RootElement);
    }

    /// <summary>The public chart playlists Deezer's own charts account publishes ("Top Worldwide", "Top France", …).</summary>
    public async Task<IReadOnlyList<DeezerPublicPlaylist>> ChartPlaylistsAsync(CancellationToken token)
    {
        using var document = await GetAsync($"user/{ChartsAccountId}/playlists?limit=200", TimeSpan.FromHours(12), token);
        return Playlists(document.RootElement);
    }

    public async Task<(string Title, IReadOnlyList<DeezerPublicTrack> Tracks)?> PlaylistAsync(long playlistId, CancellationToken token)
    {
        using var document = await GetAsync($"playlist/{playlistId}", TimeSpan.FromHours(5), token);
        var root = document.RootElement;
        if (Text(root, "title") is not { } title) return null;
        return (title, root.TryGetProperty("tracks", out var tracks) ? Tracks(tracks) : []);
    }

    private async Task<JsonDocument> GetAsync(string path, TimeSpan lifetime, CancellationToken token)
    {
        var key = "music:deezer-public:" + path;
        if (cache != null && await cache.GetStringAsync(key) is { Length: > 0 } cached) return JsonDocument.Parse(cached);
        using var lease = await _limit.AcquireAsync(1, token);
        if (!lease.IsAcquired) throw new PublicSourceException("rate-limited", "Deezer requests are queued past their limit.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(Timeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri("https://api.deezer.com/"), path));
        request.Headers.UserAgent.ParseAdd(AppIdentity.ContactUserAgent);
        using var response = await clients.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if ((int)response.StatusCode == 429) throw new PublicSourceException("rate-limited", "Deezer is limiting requests.");
        if (!response.IsSuccessStatusCode)
            throw new PublicSourceException("unavailable", $"Deezer answered HTTP {(int)response.StatusCode}.");
        await response.Content.LoadIntoBufferAsync(MaximumResponseBytes, deadline.Token);
        var body = await response.Content.ReadAsStringAsync(deadline.Token);
        var document = JsonDocument.Parse(body);
        if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("error", out var error))
        {
            var code = error.ValueKind == JsonValueKind.Object ? Number(error, "code") : 0;
            document.Dispose();
            // Code 4 is Deezer's quota answer; 800 means the item has no data, which is an empty answer, not a failure.
            if (code == 800) return JsonDocument.Parse("""{"data":[]}""");
            logger?.LogDebug("Deezer's public catalog refused a read with code {Code}", code);
            throw new PublicSourceException(code == 4 ? "rate-limited" : "unavailable", $"Deezer refused the read (code {code}).");
        }
        if (cache != null) await cache.SetStringAsync(key, body, lifetime);
        return document;
    }

    private static IEnumerable<JsonElement> Data(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
            ? data.EnumerateArray().ToArray() : [];

    private static IReadOnlyList<DeezerPublicTrack> Tracks(JsonElement root) => Data(root).Select(item =>
    {
        var artist = item.TryGetProperty("artist", out var credit) ? Text(credit, "name") : null;
        var album = item.TryGetProperty("album", out var release) ? Text(release, "title") : null;
        var duration = (int)Number(item, "duration");
        return Text(item, "title") is { Length: > 0 } title && artist is { Length: > 0 }
            ? new DeezerPublicTrack(Number(item, "id"), title, artist, album, Text(item, "isrc"), duration > 0 ? duration : null) : null;
    }).OfType<DeezerPublicTrack>().ToArray();

    private static IReadOnlyList<DeezerPublicPlaylist> Playlists(JsonElement root) => Data(root)
        .Select(item => new DeezerPublicPlaylist(Number(item, "id"), Text(item, "title") ?? "", (int)Number(item, "nb_tracks")))
        .Where(item => item.Id > 0 && item.Title.Length > 0).ToArray();

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static long Number(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ||
         value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out number)) ? number : 0;

    public void Dispose() => _limit.Dispose();
}
