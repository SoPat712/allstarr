using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.Caching;
using allstarr.Core.Capabilities;
using allstarr.Core.Music;
using allstarr.Core.Providers.Deezer;

namespace allstarr.Core.Providers.Charts;

/// <summary>
/// Public music charts a synced playlist can follow with no account: Deezer's chart playlists (worldwide and per
/// country) and genre charts, and Apple Music's most-played songs per storefront. Playlist ids are
/// <c>deezer:&lt;playlist id&gt;</c>, <c>deezer-genre:&lt;genre id&gt;</c> (0 is the overall chart) and
/// <c>apple:&lt;storefront&gt;</c>. Listing with source user "deezer" or "apple" shows that service's charts.
/// </summary>
public sealed class PublicChartsPlaylistCapabilityAdapter(DeezerPublicCatalog deezer, IHttpClientFactory clients,
    IApplicationCache? cache = null) : IProviderPlaylistCapability
{
    public const string StableProviderId = "charts";
    public const string AppleClientName = "PublicChartsApple";
    // Apple's public feeds have a storefront per country; these are the ones a household is most likely to want.
    internal static readonly string[] AppleStorefronts =
        ["us", "gb", "ca", "au", "ie", "nz", "de", "fr", "es", "it", "nl", "se", "no", "dk", "fi", "pl", "br", "mx", "ar", "jp", "kr", "in", "za"];
    public string ProviderId => StableProviderId;
    public ProviderCapabilityKind Capability => ProviderCapabilityKind.Playlist;

    public Task<ProviderOutcome<ProviderPage<ProviderPlaylistSummary>>> GetUserPlaylistsAsync(
        ProviderExecutionContext context, ProviderUserPlaylistsRequest request) =>
        ExecuteAsync(context, async token => Page(await CatalogAsync(request.SourceUserId, token), request.Page));

    public Task<ProviderOutcome<ProviderPage<ProviderPlaylistSummary>>> SearchPlaylistsAsync(
        ProviderExecutionContext context, ProviderPlaylistSearchRequest request) => ExecuteAsync(context, async token =>
        {
            var words = request.Query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var matches = (await CatalogAsync(null, token)).Where(item =>
                words.All(word => item.Name.Contains(word, StringComparison.OrdinalIgnoreCase))).ToArray();
            return Page(matches, request.Page);
        });

    public Task<ProviderOutcome<ProviderPlaylistTrackPage>> GetPlaylistTracksAsync(
        ProviderExecutionContext context, ProviderPlaylistTracksRequest request) => ExecuteAsync(context, async token =>
    {
        context.RequireResourceOwner(request.PlaylistId, ProviderResourceKind.Playlist);
        var (name, description, tracks) = await ReadAsync(request.PlaylistId.Value, token);
        var revision = Hash(string.Join('\n', tracks.Select(Key)));
        var summary = new ProviderPlaylistSummary(request.PlaylistId, name, Owner(request.PlaylistId.Value), revision,
            tracks.Count == 0 ? description + " The chart had no songs when it was read." : description, trackCount: tracks.Count);
        var offset = Offset(request.Page.Cursor);
        var items = tracks.Skip(offset).Take(request.Page.Limit).Select((track, index) =>
        {
            var id = new ProviderExternalResourceId(ProviderId, ProviderResourceKind.Track, Hash(Key(track)));
            var metadata = new ProviderTrackMetadata(id, track.Title, [new(track.Artist)], albumTitle: track.Album,
                duration: track.DurationSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null, isrc: track.Isrc);
            return new ProviderPlaylistTrack(offset + index, id, metadata: metadata);
        }).ToArray();
        var next = offset + items.Length < tracks.Count ? (offset + items.Length).ToString(CultureInfo.InvariantCulture) : null;
        return new ProviderPlaylistTrackPage(summary, new(ProviderId, items, next, next != null, revision));
    });

    /// <summary>Every chart one source offers, or both sources' charts when no source is named.</summary>
    private async Task<IReadOnlyList<ProviderPlaylistSummary>> CatalogAsync(string? source, CancellationToken token)
    {
        source = source?.Trim().ToLowerInvariant();
        if (source is not (null or "" or "all" or "deezer" or "apple")) throw new SourceFailure(new(ProviderErrorKind.NotFound));
        var result = new List<ProviderPlaylistSummary>();
        if (source is not "apple")
        {
            result.Add(Summary("deezer-genre:0", "Deezer Top 100", "The overall Deezer chart.", 100));
            foreach (var genre in (await deezer.GenresAsync(token)).Where(item => item.Id != 0))
                result.Add(Summary($"deezer-genre:{genre.Id}", $"Deezer Top {genre.Name}", $"Deezer's {genre.Name} chart.", 100));
            // The charts account also keeps yearly archives and an empty favourites list; only the live charts follow well.
            foreach (var playlist in (await deezer.ChartPlaylistsAsync(token)).Where(item => item.TrackCount > 0 &&
                         item.Title.StartsWith("Top ", StringComparison.Ordinal) && !char.IsDigit(item.Title[^1])))
                result.Add(Summary($"deezer:{playlist.Id}", "Deezer " + playlist.Title, $"Deezer's {playlist.Title} chart playlist.", playlist.TrackCount));
        }
        if (source is not "deezer")
            foreach (var storefront in AppleStorefronts)
                result.Add(Summary($"apple:{storefront}", $"Apple Music Top Songs ({storefront.ToUpperInvariant()})",
                    $"Apple Music's most-played songs in storefront {storefront.ToUpperInvariant()}.", 100));
        return result;
    }

    private async Task<(string Name, string Description, IReadOnlyList<DeezerPublicTrack> Tracks)> ReadAsync(string id, CancellationToken token)
    {
        var separator = id.IndexOf(':', StringComparison.Ordinal);
        var kind = separator > 0 ? id[..separator] : "";
        var value = separator > 0 ? id[(separator + 1)..] : "";
        switch (kind)
        {
            case "deezer" when long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var playlistId) && playlistId > 0:
                var playlist = await deezer.PlaylistAsync(playlistId, token) ?? throw new SourceFailure(new(ProviderErrorKind.NotFound));
                return ("Deezer " + playlist.Title, $"Deezer's {playlist.Title} chart playlist.", playlist.Tracks);
            case "deezer-genre" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var genreId):
                if (genreId == 0) return ("Deezer Top 100", "The overall Deezer chart.", await deezer.ChartTracksAsync(0, token));
                var genre = (await deezer.GenresAsync(token)).Where(item => item.Id == genreId).Select(item => item.Name).FirstOrDefault()
                    ?? throw new SourceFailure(new(ProviderErrorKind.NotFound));
                return ($"Deezer Top {genre}", $"Deezer's {genre} chart.", await deezer.ChartTracksAsync(genreId, token));
            case "apple" when AppleStorefronts.Contains(value, StringComparer.Ordinal):
                return ($"Apple Music Top Songs ({value.ToUpperInvariant()})",
                    $"Apple Music's most-played songs in storefront {value.ToUpperInvariant()}.", await AppleTopSongsAsync(value, token));
            default:
                throw new SourceFailure(new(ProviderErrorKind.NotFound));
        }
    }

    /// <summary>Apple's public marketing feed of the most-played songs; it sometimes answers a gateway error, so it is tried three times.</summary>
    private async Task<IReadOnlyList<DeezerPublicTrack>> AppleTopSongsAsync(string storefront, CancellationToken token)
    {
        var key = "playlist:charts:apple:" + storefront;
        if (cache != null && await cache.GetStringAsync(key) is { Length: > 0 } cached) return AppleTracks(cached);
        var url = $"https://rss.marketingtools.apple.com/api/v2/{storefront}/music/most-played/100/songs.json";
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd(AppIdentity.ContactUserAgent);
            using var response = await clients.CreateClient(AppleClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (attempt < 3 && response.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
                continue;
            if (response.StatusCode == HttpStatusCode.TooManyRequests) throw new SourceFailure(new(ProviderErrorKind.RateLimited, TimeSpan.FromMinutes(5)));
            if (!response.IsSuccessStatusCode)
                throw new SourceFailure(new((int)response.StatusCode >= 500 ? ProviderErrorKind.TransientFailure : ProviderErrorKind.PermanentFailure));
            await response.Content.LoadIntoBufferAsync(1024 * 1024, token);
            var body = await response.Content.ReadAsStringAsync(token);
            var tracks = AppleTracks(body);
            if (cache != null) await cache.SetStringAsync(key, body, TimeSpan.FromHours(5));
            return tracks;
        }
    }

    private static IReadOnlyList<DeezerPublicTrack> AppleTracks(string body)
    {
        using var document = JsonDocument.Parse(body);
        if (!document.RootElement.TryGetProperty("feed", out var feed) || !feed.TryGetProperty("results", out var results) ||
            results.ValueKind != JsonValueKind.Array) throw new JsonException("The Apple chart feed is malformed.");
        return results.EnumerateArray().Select(item => Text(item, "name") is { } title && Text(item, "artistName") is { } artist
            ? new DeezerPublicTrack(0, title, artist, null, null, null) : null).OfType<DeezerPublicTrack>().ToArray();
    }

    private async Task<ProviderOutcome<T>> ExecuteAsync<T>(ProviderExecutionContext context, Func<CancellationToken, Task<T>> operation)
    {
        if (context.ProviderId != ProviderId) return ProviderOutcome<T>.Failure(new(ProviderErrorKind.Forbidden));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        deadline.CancelAfter(context.Remaining(DateTimeOffset.UtcNow));
        try { return ProviderOutcome<T>.Success(await operation(deadline.Token)); }
        catch (SourceFailure failure) { return ProviderOutcome<T>.Failure(failure.Error); }
        catch (PublicSourceException failure)
        {
            return ProviderOutcome<T>.Failure(failure.State == "rate-limited"
                ? new(ProviderErrorKind.RateLimited, TimeSpan.FromSeconds(30)) : new(ProviderErrorKind.TransientFailure));
        }
        catch (OperationCanceledException)
        {
            return ProviderOutcome<T>.Failure(new(context.CancellationToken.IsCancellationRequested
                ? ProviderErrorKind.Canceled : ProviderErrorKind.TransientFailure));
        }
        catch (HttpRequestException) { return ProviderOutcome<T>.Failure(new(ProviderErrorKind.TransientFailure)); }
        catch (JsonException) { return ProviderOutcome<T>.Failure(ProviderError.CompatibilityContractChanged()); }
        catch (ArgumentException) { return ProviderOutcome<T>.Failure(new(ProviderErrorKind.PermanentFailure)); }
    }

    private ProviderPage<ProviderPlaylistSummary> Page(IReadOnlyList<ProviderPlaylistSummary> items, ProviderPageRequest page)
    {
        var offset = Offset(page.Cursor);
        var slice = items.Skip(offset).Take(page.Limit).ToArray();
        var next = offset + slice.Length < items.Count ? (offset + slice.Length).ToString(CultureInfo.InvariantCulture) : null;
        return new(ProviderId, slice, next, next != null);
    }

    private static ProviderPlaylistSummary Summary(string id, string name, string description, int count) =>
        new(Resource(id), name, Owner(id), "catalog", description, trackCount: count);

    private static ProviderPlaylistOwner Owner(string id) => id.StartsWith("apple:", StringComparison.Ordinal)
        ? new("apple", "Apple Music") : new("deezer", "Deezer");

    private static ProviderExternalResourceId Resource(string id) => new(StableProviderId, ProviderResourceKind.Playlist, id);
    private static int Offset(string? cursor) => cursor == null ? 0 :
        int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value is >= 0 and <= 1000
            ? value : throw new ArgumentException("Invalid chart cursor.");
    private static string Key(DeezerPublicTrack track) => $"{track.Artist.Trim().ToLowerInvariant()}\n{track.Title.Trim().ToLowerInvariant()}";
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string? Text(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(property.GetString())
            ? property.GetString()!.Trim() : null;

    public static ProviderRegistration CreateRegistration(PublicChartsPlaylistCapabilityAdapter adapter) => new(
        new ProviderDescriptor(StableProviderId, "Public charts",
            "Deezer and Apple Music chart playlists that a synced playlist can follow without an account.",
            ProviderOrigin.BuiltIn, sdkVersion: "1", compatibilityVersion: "public-charts-v1",
            capabilities: [new(ProviderCapabilityKind.Playlist, ProviderCapabilitySupportState.Supported,
                ProviderAccountRequirement.None, "1", ["getUserPlaylists", "getPlaylistTracks", "searchPlaylists"], supportsPublicRead: true)],
            new ProviderPermissionDescriptor([new Uri("https://api.deezer.com/"), new Uri("https://rss.marketingtools.apple.com/")], cache: true)),
        [adapter]);

    private sealed class SourceFailure(ProviderError error) : Exception
    {
        public ProviderError Error { get; } = error;
    }
}
