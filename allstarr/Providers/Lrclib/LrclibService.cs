using allstarr.Core.Caching;
using allstarr.Core.Providers.Lyrics;
using allstarr.Core.Music;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using allstarr.Models.Lyrics;
using allstarr.Models.Settings;
using allstarr.Services.Common;
using Microsoft.Extensions.Options;

namespace allstarr.Providers.Lrclib;

public class LrclibService
{
    private readonly HttpClient _httpClient;
    private readonly IApplicationCache _cache;
    private readonly ILogger<LrclibService> _logger;
    private readonly TimeSpan _lyricsTtl;
    internal const string CachePrefix = "lrclib:automatic:v3:";
    private const string BaseUrl = "https://lrclib.net/api";
    private const double MinimumSearchScore = 60;
    // Services give the length of the same recording up to a few seconds apart.
    private const double SameEditSeconds = 5;

    public LrclibService(
        IHttpClientFactory httpClientFactory,
        IApplicationCache cache,
        IOptions<CacheSettings> cacheSettings,
        ILogger<LrclibService> logger)
    {
        _httpClient = httpClientFactory.CreateClient("Lrclib");
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(AppIdentity.UserAgent);
        _cache = cache;
        _lyricsTtl = cacheSettings.Value.LyricsTTL;
        _logger = logger;
    }

    internal async Task<LyricsInfo?> GetLyricsAsync(string trackName, string[] artistNames, string albumName, int durationSeconds,
        LyricsCompletionMode completion, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(trackName) || artistNames.Length == 0)
        {
            _logger.LogDebug("Invalid parameters for lyrics search: trackName={TrackName}, artistCount={ArtistCount}",
                trackName, artistNames.Length);
            return null;
        }

        var song = new RequestedSong(trackName, artistNames, string.Join(", ", artistNames), albumName, durationSeconds);
        var cacheKey = CachePrefix + CacheKeyBuilder.BuildLyricsKey(song.ArtistName, trackName, albumName, durationSeconds);
        if (ReadCached(await LyricsAwait.CompleteAsync(_cache.GetStringAsync(cacheKey), completion, token)) is { } cached)
            return cached;
        if (completion == LyricsCompletionMode.CacheOnly)
            return null;

        try
        {
            if (await SearchAsync(song, token) is { } found)
            {
                await LyricsAwait.CompleteAsync(CacheLyricsAsync(cacheKey, found), completion, token);
                return found;
            }
            token.ThrowIfCancellationRequested();
            if (await GetExactAsync(song, token) is not { } exact) return null;
            await LyricsAwait.CompleteAsync(CacheLyricsAsync(cacheKey, exact), completion, token);
            _logger.LogDebug("Retrieved lyrics via exact match for {Artist} - {Track} (ID: {Id})", song.ArtistName, trackName, exact.Id);
            return exact;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            // The service is away, refuses or takes too long; other lyrics sources answer meanwhile.
            _logger.LogWarning("LRCLIB did not answer for {Artist} - {Track} ({Reason})", song.ArtistName, trackName,
                (ex as HttpRequestException)?.HttpRequestError.ToString() ?? "Timeout");
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching lyrics for {Artist} - {Track}", song.ArtistName, trackName);
            return null;
        }
    }

    private LyricsInfo? ReadCached(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            var lyrics = JsonSerializer.Deserialize<LyricsInfo>(json, JsonOptions);
            return lyrics?.Versions is { Count: > 0 } ? lyrics : null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to deserialize cached lyrics");
            return null;
        }
    }

    private async Task<LyricsInfo?> SearchAsync(RequestedSong song, CancellationToken token)
    {
        foreach (var query in LyricsCandidateMatcher.Readings(song.Title, song.Artists))
        {
            var url = $"{BaseUrl}/search?" +
                      $"track_name={Uri.EscapeDataString(query.Title)}&" +
                      $"artist_name={Uri.EscapeDataString(string.Join(" ", query.Artists))}";
            _logger.LogDebug("Searching LRCLIB: {Url} (expecting {ArtistCount} artists)", url, song.Artists.Length);

            using var response = await _httpClient.GetAsync(url, token);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) continue;
            // A busy or failing service has not said the song has no lyrics.
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(token);
            var results = JsonSerializer.Deserialize<List<LrclibResponse>>(json, JsonOptions);
            if (results is { Count: > 0 } && ChooseResult(song, results) is { } lyrics) return lyrics;
        }
        return null;
    }

    private LyricsInfo? ChooseResult(RequestedSong song, List<LrclibResponse> results)
    {
        var ranked = results
            .Where(result => LyricsCandidateMatcher.Matches(song.Title, song.Artists, song.Album, result.TrackName, result.ArtistName, result.AlbumName))
            .Select(result => (Response: result, Score: Score(song, result)))
            .OrderByDescending(candidate => candidate.Score)
            .ThenByDescending(candidate => candidate.Response.HasWordSync)
            .ToList();
        var accepted = ranked.Where(candidate => candidate.Score >= MinimumSearchScore).ToList();
        if (accepted.Count == 0)
        {
            _logger.LogDebug("Best match score too low ({Score:F1}), trying exact match", ranked.FirstOrDefault().Score);
            return null;
        }

        var (best, bestScore) = accepted[0];
        _logger.LogDebug("Found lyrics via search for {Artist} - {Track} (ID: {Id}, score: {Score:F1}, synced: {HasSynced})",
            song.ArtistName, song.Title, best.Id, bestScore, !string.IsNullOrEmpty(best.SyncedLyrics));
        return WithVersions(accepted
            .Select(candidate => ToLyricsInfo(candidate.Response, song))
            .DistinctBy(version => LyricsVersions.SourceId("lrclib", version.Metadata))
            .Take(5)
            .ToArray());
    }

    private double Score(RequestedSong song, LrclibResponse result)
    {
        var trackScore = FuzzyMatcher.CalculateSimilarity(song.Title, result.TrackName ?? "");
        var artistCount = CountArtists(result.ArtistName ?? "");
        var artistScore = CalculateArtistSimilarity(song.Artists, result.ArtistName ?? "");
        var artistCountBonus = artistCount == song.Artists.Length ? 50.0 : 0.0;
        var durationDiff = result.Duration.HasValue ? Math.Abs(result.Duration.Value - song.DurationSeconds) : 999;
        var durationScore = durationDiff <= SameEditSeconds ? 100.0 : Math.Max(0, 100 - (durationDiff * 2));
        var synced = !string.IsNullOrEmpty(result.SyncedLyrics) && !IsAnotherEdit(song, result);
        var score = (trackScore * 0.3) + (artistScore * 0.3) + (durationScore * 0.15) + artistCountBonus + (synced ? 15.0 : 0.0);
        _logger.LogDebug("Candidate: {Track} by {Artist} ({ArtistCount} artists) - Score: {Score:F1} (track:{TrackScore:F1}, artist:{ArtistScore:F1}, duration:{DurationScore:F1}, countBonus:{CountBonus:F1}, synced:{Synced})",
            result.TrackName, result.ArtistName, artistCount, score, trackScore, artistScore, durationScore, artistCountBonus, synced);
        return score;
    }

    private async Task<LyricsInfo?> GetExactAsync(RequestedSong song, CancellationToken token)
    {
        var url = $"{BaseUrl}/get?" +
                  $"track_name={Uri.EscapeDataString(song.Title)}&" +
                  $"artist_name={Uri.EscapeDataString(song.ArtistName)}&" +
                  $"album_name={Uri.EscapeDataString(song.Album)}&" +
                  $"duration={song.DurationSeconds}";
        _logger.LogDebug("Trying exact match from LRCLIB: {Url}", url);

        using var response = await _httpClient.GetAsync(url, token);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            _logger.LogDebug("Lyrics not found for {Artist} - {Track}", song.ArtistName, song.Title);
            return null;
        }
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(token);
        var lyrics = JsonSerializer.Deserialize<LrclibResponse>(json, JsonOptions);
        if (lyrics == null || !LyricsCandidateMatcher.Matches(song.Title, song.Artists, song.Album,
                lyrics.TrackName ?? song.Title, lyrics.ArtistName ?? song.ArtistName, lyrics.AlbumName))
            return null;

        return WithVersions([ToLyricsInfo(lyrics, song)]);
    }

    private static LyricsInfo WithVersions(IReadOnlyList<LyricsInfo> versions)
    {
        var best = versions[0].Copy();
        best.Versions = versions;
        return best;
    }

    private static int CountArtists(string artistString)
    {
        if (string.IsNullOrWhiteSpace(artistString))
            return 0;

        var count = artistString
            .Split([',', '&'], StringSplitOptions.RemoveEmptyEntries)
            .Sum(part => part.Split(" e ", StringSplitOptions.RemoveEmptyEntries).Length);
        return Math.Max(1, count);
    }

    private static double CalculateArtistSimilarity(string[] expectedArtists, string resultArtistString)
    {
        if (expectedArtists.Length == 0 || string.IsNullOrWhiteSpace(resultArtistString))
            return 0;

        var resultLower = resultArtistString.ToLowerInvariant();
        var matchedCount = 0;

        foreach (var artist in expectedArtists)
        {
            var artistLower = artist.ToLowerInvariant();

            if (resultLower.Contains(artistLower))
            {
                matchedCount++;
            }
            else
            {
                var artistTokens = artistLower.Split([' ', '-', '_'], StringSplitOptions.RemoveEmptyEntries);
                var matchedTokens = artistTokens.Count(token => resultLower.Contains(token));

                if (matchedTokens >= artistTokens.Length * 0.7)
                {
                    matchedCount++;
                }
            }
        }

        return (matchedCount * 100.0) / expectedArtists.Length;
    }

    private Task CacheLyricsAsync(string cacheKey, LyricsInfo lyrics) =>
        _cache.SetStringAsync(
            cacheKey,
            JsonSerializer.Serialize(lyrics, JsonOptions),
            _lyricsTtl);

    private static bool IsAnotherEdit(RequestedSong song, LrclibResponse result) =>
        song.DurationSeconds > 0 && result.Duration is > 0 && Math.Abs(result.Duration.Value - song.DurationSeconds) > SameEditSeconds;

    private static LyricsInfo ToLyricsInfo(LrclibResponse lyrics, RequestedSong song)
    {
        // The words of a radio edit are right for the album version too, but its times aren't.
        var wrongTimes = IsAnotherEdit(song, lyrics) && !string.IsNullOrEmpty(lyrics.PlainLyrics);
        var words = !wrongTimes && lyrics is { HasWordSync: true, Lyricsfile: { } file } ? Lyricsfile.ReadLines(file) : null;
        return new()
        {
            Id = lyrics.Id,
            TrackName = lyrics.TrackName ?? song.Title,
            ArtistName = lyrics.ArtistName ?? song.ArtistName,
            AlbumName = lyrics.AlbumName ?? song.Album,
            Duration = lyrics.Duration.HasValue ? (int)Math.Round(lyrics.Duration.Value) : song.DurationSeconds,
            Instrumental = lyrics.Instrumental,
            PlainLyrics = lyrics.PlainLyrics,
            SyncedLyrics = wrongTimes ? null : lyrics.SyncedLyrics,
            TimedLines = words,
            Revision = words == null ? null : "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(lyrics.Lyricsfile!))),
            Metadata = new(lyrics.Id > 0 ? lyrics.Id.ToString(CultureInfo.InvariantCulture) : null, lyrics.TrackName, lyrics.ArtistName,
                lyrics.AlbumName, lyrics.Duration.HasValue ? (long)Math.Round(lyrics.Duration.Value * 1000) : null)
        };
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed record RequestedSong(string Title, string[] Artists, string ArtistName, string Album, int DurationSeconds);

    private class LrclibResponse
    {
        public int Id { get; set; }
        public string? TrackName { get; set; }
        public string? ArtistName { get; set; }
        public string? AlbumName { get; set; }
        public double? Duration { get; set; }
        public bool Instrumental { get; set; }
        public string? PlainLyrics { get; set; }
        public string? SyncedLyrics { get; set; }
        public bool HasWordSync { get; set; }
        public string? Lyricsfile { get; set; }
    }
}
