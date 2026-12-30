using allstarr.Core.Providers;
// Catalog endpoints, the ISRC filter and artwork addresses follow binimum/hifi-api (main.py), revision
// bf46988bff97bd2609a4fe92c91b573b60c41b8f, a fork of sachinsenal0x64/hifi, licensed under MIT;
// the notice is in docs/architecture/reference-projects.md.
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Providers.Spotify;
using allstarr.Models.Domain;
using allstarr.Models.Subsonic;

namespace allstarr.Providers.Tidal;

/// <summary>
/// Tidal's catalog read with the selected listener's own account. Every call carries that account's access
/// token and country; without an account nothing is requested.
/// </summary>
public sealed class TidalProvider : ProviderCatalogMetadata
{
    public const string StableProviderId = "tidal";
    private const int PageSize = 100;
    private const int MaximumPages = 20;
    private readonly HttpClient _http;
    private readonly TidalAuthClient _auth;
    private readonly IProviderAccountSecretAccessor _secrets;
    private readonly ILogger _logger;
    private readonly Func<CancellationToken, Task<TidalSession>>? _renew;
    private TidalSession? _session;

    public TidalProvider(HttpClient http, TidalAuthClient auth, IProviderAccountSecretAccessor secrets, ILogger<TidalProvider> logger)
        : this(http, auth, secrets, logger, null, null) { }

    private TidalProvider(HttpClient http, TidalAuthClient auth, IProviderAccountSecretAccessor secrets, ILogger logger,
        TidalSession? session, Func<CancellationToken, Task<TidalSession>>? renew)
        : base(StableProviderId)
    {
        _http = http;
        _auth = auth;
        _secrets = secrets;
        _logger = logger;
        _session = session;
        _renew = renew;
    }

    internal override async Task<T> UseCatalogAsync<T>(
        ProviderExecutionContext context, Func<ProviderCatalogMetadata, Task<T>> operation)
    {
        var account = context.Account ?? throw new KeyNotFoundException("A Tidal account is required for catalog requests.");
        var credential = await ReadCredentialAsync(_secrets, account, context.CancellationToken);
        var session = await _auth.GetSessionAsync(account, credential, false, context.CancellationToken);
        return await operation(new TidalProvider(_http, _auth, _secrets, _logger, session,
            token => _auth.GetSessionAsync(account, credential, true, token)));
    }

    internal static async Task<TidalCredential> ReadCredentialAsync(
        IProviderAccountSecretAccessor secrets, ProviderAccountContext account, CancellationToken cancellationToken) =>
        await secrets.UseAsync(account, bytes => Task.FromResult(TidalCredential.TryRead(bytes.Span)), cancellationToken)
        ?? throw new HttpRequestException("The Tidal sign-in is incomplete.", null, HttpStatusCode.Unauthorized);

    public override Task<List<Song>> SearchSongsAsync(string query, int limit = 20, CancellationToken cancellationToken = default) =>
        SearchAsync("search/tracks", query, limit, ParseTrack, cancellationToken);

    public override Task<List<Album>> SearchAlbumsAsync(string query, int limit = 20, CancellationToken cancellationToken = default) =>
        SearchAsync("search/albums", query, limit, ParseAlbum, cancellationToken);

    public override Task<List<Artist>> SearchArtistsAsync(string query, int limit = 20, CancellationToken cancellationToken = default) =>
        SearchAsync("search/artists", query, limit, ParseArtist, cancellationToken);

    private async Task<List<T>> SearchAsync<T>(string path, string query, int limit, Func<JsonElement, T?> parse,
        CancellationToken cancellationToken) where T : class
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        using var document = await GetAsync(
            $"{path}?query={Uri.EscapeDataString(query.Trim())}&limit={Math.Clamp(limit, 1, PageSize)}&offset=0", cancellationToken);
        return document == null ? [] : Items(document.RootElement).Select(parse).OfType<T>().ToList();
    }

    public override async Task<Song?> GetSongAsync(string externalProvider, string externalId, CancellationToken cancellationToken = default)
    {
        if (externalProvider != StableProviderId || !ValidId(externalId)) return null;
        using var document = await GetAsync($"tracks/{externalId}", cancellationToken);
        return document == null ? null : ParseTrack(document.RootElement);
    }

    public override async Task<Song?> FindSongByIsrcAsync(string isrc, CancellationToken cancellationToken = default)
    {
        var code = isrc?.Replace("-", "", StringComparison.Ordinal).Trim().ToUpperInvariant();
        if (code is not { Length: 12 } || !code.All(char.IsAsciiLetterOrDigit)) return null;
        JsonDocument? document;
        try { document = await GetAsync($"tracks?isrc={code}&limit=10", cancellationToken); }
        catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.BadRequest) { return null; }
        using (document)
        {
            if (document == null) return null;
            var matches = Items(document.RootElement).Select(ParseTrack).OfType<Song>()
                .Where(song => code.Equals(song.Isrc, StringComparison.OrdinalIgnoreCase)).ToList();
            return matches.FirstOrDefault(song => song.Duration > 0) ?? matches.FirstOrDefault();
        }
    }

    public override async Task<Album?> GetAlbumAsync(string externalProvider, string externalId, CancellationToken cancellationToken = default)
    {
        if (externalProvider != StableProviderId || !ValidId(externalId)) return null;
        using var document = await GetAsync($"albums/{externalId}", cancellationToken);
        var album = document == null ? null : ParseAlbum(document.RootElement);
        if (album == null) return null;
        var songs = await PagedAsync($"albums/{externalId}/tracks", ParseTrack, cancellationToken);
        foreach (var song in songs)
        {
            song.AlbumArtist ??= album.Artist;
            song.Upc ??= album.Upc;
            song.Label ??= album.Label;
            song.ReleaseDate ??= album.ReleaseDate;
            song.Year ??= album.Year;
            song.TotalTracks ??= album.SongCount;
        }
        album.Songs = songs.OrderBy(song => song.DiscNumber ?? 1).ThenBy(song => song.Track ?? int.MaxValue).ToList();
        return album;
    }

    public override async Task<Artist?> GetArtistAsync(string externalProvider, string externalId, CancellationToken cancellationToken = default)
    {
        if (externalProvider != StableProviderId || !ValidId(externalId)) return null;
        using var document = await GetAsync($"artists/{externalId}", cancellationToken);
        return document == null ? null : ParseArtist(document.RootElement);
    }

    public override async Task<List<Album>> GetArtistAlbumsAsync(string externalProvider, string externalId, CancellationToken cancellationToken = default)
    {
        if (externalProvider != StableProviderId || !ValidId(externalId)) return [];
        var albums = await PagedAsync($"artists/{externalId}/albums", ParseAlbum, cancellationToken);
        albums.AddRange(await PagedAsync($"artists/{externalId}/albums?filter=EPSANDSINGLES", ParseAlbum, cancellationToken));
        return albums.DistinctBy(album => album.ExternalId, StringComparer.Ordinal).ToList();
    }

    public override async Task<List<Song>> GetArtistTracksAsync(string externalProvider, string externalId, CancellationToken cancellationToken = default)
    {
        if (externalProvider != StableProviderId || !ValidId(externalId)) return [];
        var songs = await PagedAsync($"artists/{externalId}/toptracks", ParseTrack, cancellationToken, maximumPages: 3);
        return songs.DistinctBy(song => song.ExternalId, StringComparer.Ordinal).ToList();
    }

    public override async Task<List<Song>?> GetSimilarTracksAsync(string externalId, int limit, CancellationToken cancellationToken = default)
    {
        if (!ValidId(externalId)) return [];
        using var document = await GetAsync($"tracks/{externalId}/recommendations?limit={Math.Clamp(limit, 1, PageSize)}", cancellationToken);
        if (document == null) return [];
        return Items(document.RootElement)
            .Select(item => item.TryGetProperty("track", out var track) ? ParseTrack(track) : ParseTrack(item))
            .OfType<Song>().ToList();
    }

    // Playlists are not offered by this source yet; the catalog contract still asks for these reads.
    public override Task<List<ExternalPlaylist>> SearchPlaylistsAsync(string query, int limit = 20, CancellationToken cancellationToken = default) =>
        Task.FromResult(new List<ExternalPlaylist>());

    public override Task<ExternalPlaylist?> GetPlaylistAsync(string externalProvider, string externalId, CancellationToken cancellationToken = default) =>
        Task.FromResult<ExternalPlaylist?>(null);

    public override Task<List<Song>> GetPlaylistTracksAsync(string externalProvider, string externalId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new List<Song>());

    private async Task<List<T>> PagedAsync<T>(string path, Func<JsonElement, T?> parse, CancellationToken cancellationToken,
        int maximumPages = MaximumPages) where T : class
    {
        var values = new List<T>();
        var separator = path.Contains('?') ? '&' : '?';
        for (var page = 0; page < maximumPages; page++)
        {
            using var document = await GetAsync(
                $"{path}{separator}limit={PageSize}&offset={values.Count.ToString(CultureInfo.InvariantCulture)}", cancellationToken);
            if (document == null) break;
            var items = Items(document.RootElement).ToArray();
            values.AddRange(items.Select(parse).OfType<T>());
            var total = document.RootElement.TryGetProperty("totalNumberOfItems", out var count) && count.TryGetInt32(out var value)
                ? value : (int?)null;
            if (items.Length == 0 || (total is { } known ? (page + 1) * PageSize >= known : items.Length < PageSize)) break;
        }
        return values;
    }

    private async Task<JsonDocument?> GetAsync(string path, CancellationToken cancellationToken)
    {
        // The unscoped instance never has a session: catalog reads only run inside an account's operation.
        if (_session == null) return null;
        for (var attempt = 0; ; attempt++)
        {
            var session = _session;
            var separator = path.Contains('?') ? '&' : '?';
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"{TidalAuthClient.ApiBaseUrl}{path}{separator}countryCode={session.CountryCode}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0 && _renew != null)
            {
                _session = await _renew(cancellationToken);
                continue;
            }
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Tidal catalog request failed with status {Status}.", (int)response.StatusCode);
                throw new HttpRequestException("Tidal catalog request failed.", null, response.StatusCode);
            }
            try
            {
                return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken),
                    new JsonDocumentOptions { MaxDepth = 32 });
            }
            catch (JsonException)
            {
                throw new HttpRequestException("Tidal returned an unreadable catalog response.", null, HttpStatusCode.BadGateway);
            }
        }
    }

    private static IEnumerable<JsonElement> Items(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray() : root.ValueKind == JsonValueKind.Array ? root.EnumerateArray() : [];

    internal Song? ParseTrack(JsonElement track)
    {
        if (track.ValueKind != JsonValueKind.Object || Id(track) is not { } id || Text(track, "title") is not { } title) return null;
        var version = Text(track, "version");
        if (!string.IsNullOrWhiteSpace(version) && !title.Contains(version, StringComparison.OrdinalIgnoreCase))
            title = $"{title} ({version})";
        var credits = Artists(track);
        var song = new Song
        {
            Id = BuildExternalSongId(StableProviderId, id),
            Title = title,
            Artist = credits.Count > 0 ? credits[0].Name : string.Empty,
            ArtistId = credits.Count > 0 ? credits[0].Id : null,
            Artists = credits.Select(credit => credit.Name).ToList(),
            ArtistIds = credits.Select(credit => credit.Id ?? string.Empty).ToList(),
            Duration = Positive(Int(track, "duration")),
            Track = Positive(Int(track, "trackNumber")),
            DiscNumber = Positive(Int(track, "volumeNumber")),
            Isrc = Text(track, "isrc")?.Trim().ToUpperInvariant(),
            Copyright = Text(track, "copyright"),
            Bpm = Positive(Int(track, "bpm")),
            ExplicitContentLyrics = track.TryGetProperty("explicit", out var explicitValue) &&
                                    explicitValue.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? explicitValue.GetBoolean() ? 1 : 0 : null,
            IsLocal = false,
            ExternalProvider = StableProviderId,
            ExternalId = id
        };
        if (track.TryGetProperty("album", out var album) && album.ValueKind == JsonValueKind.Object)
        {
            song.Album = Text(album, "title") ?? string.Empty;
            if (Id(album) is { } albumId) song.AlbumId = BuildExternalAlbumId(StableProviderId, albumId);
            song.CoverArtUrl = Image(Text(album, "cover"), "640x640");
            song.CoverArtUrlLarge = Image(Text(album, "cover"), "1280x1280");
            song.ReleaseDate = Text(album, "releaseDate");
            song.Year = ParseYearFromDateString(song.ReleaseDate);
        }
        var gain = Number(track, "replayGain");
        var peak = Number(track, "peak");
        if (gain != null || peak is >= 0)
            song.ReplayGain = new() { TrackGain = gain, TrackPeak = peak is >= 0 ? peak : null };
        ApplyQuality(song, track);
        return song;
    }

    internal Album? ParseAlbum(JsonElement album)
    {
        if (album.ValueKind != JsonValueKind.Object || Id(album) is not { } id || Text(album, "title") is not { } title) return null;
        var version = Text(album, "version");
        if (!string.IsNullOrWhiteSpace(version) && !title.Contains(version, StringComparison.OrdinalIgnoreCase))
            title = $"{title} ({version})";
        var credits = Artists(album);
        var releaseDate = Text(album, "releaseDate");
        return new Album
        {
            Id = BuildExternalAlbumId(StableProviderId, id),
            Title = title,
            Artist = credits.Count > 0 ? credits[0].Name : string.Empty,
            ArtistId = credits.Count > 0 ? credits[0].Id : null,
            Artists = credits.Select(credit => new Artist
            {
                Id = credit.Id ?? string.Empty,
                Name = credit.Name,
                ExternalProvider = credit.Id == null ? null : StableProviderId,
                ExternalId = credit.Id
            }).ToList(),
            Year = ParseYearFromDateString(releaseDate),
            ReleaseDate = releaseDate,
            SongCount = Positive(Int(album, "numberOfTracks")),
            CoverArtUrl = Image(Text(album, "cover"), "1280x1280"),
            Upc = Text(album, "upc"),
            Edition = string.IsNullOrWhiteSpace(version) ? null : version,
            ReleaseType = Text(album, "type")?.ToLowerInvariant() switch
            {
                "album" => "album",
                "ep" => "ep",
                "single" => "single",
                _ => null
            },
            IsExplicit = album.TryGetProperty("explicit", out var explicitValue) &&
                         explicitValue.ValueKind is JsonValueKind.True or JsonValueKind.False ? explicitValue.GetBoolean() : null,
            IsLocal = false,
            ExternalProvider = StableProviderId,
            ExternalId = id
        };
    }

    internal Artist? ParseArtist(JsonElement artist)
    {
        if (artist.ValueKind != JsonValueKind.Object || Id(artist) is not { } id || Text(artist, "name") is not { } name) return null;
        return new Artist
        {
            Id = BuildExternalArtistId(StableProviderId, id),
            Name = name,
            ImageUrl = Image(Text(artist, "picture"), "750x750") ?? Image(Text(artist, "selectedAlbumCoverFallback"), "750x750"),
            IsLocal = false,
            ExternalProvider = StableProviderId,
            ExternalId = id
        };
    }

    /// <summary>
    /// Quality labels from the catalog: hi-res masters are 24-bit FLAC (Tidal does not say the sample rate),
    /// lossless is CD-quality FLAC, anything else is AAC.
    /// </summary>
    private static void ApplyQuality(Song song, JsonElement track)
    {
        var tags = track.TryGetProperty("mediaMetadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object &&
                   metadata.TryGetProperty("tags", out var values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : [];
        var quality = Text(track, "audioQuality")?.ToUpperInvariant();
        if (tags.Contains("HIRES_LOSSLESS") || quality == "HI_RES_LOSSLESS")
        {
            song.Container = "flac";
            song.Codec = "flac";
            song.BitDepth = 24;
        }
        else if (tags.Contains("LOSSLESS") || quality is "LOSSLESS" or "HI_RES")
        {
            song.Container = "flac";
            song.Codec = "flac";
            song.BitDepth = 16;
            song.SampleRate = 44100;
        }
        else if (quality is "HIGH" or "LOW")
        {
            song.Container = "m4a";
            song.Codec = "aac";
            song.Bitrate = quality == "HIGH" ? 320_000 : 96_000;
        }
    }

    private List<(string Name, string? Id)> Artists(JsonElement element)
    {
        var credits = new List<(string Name, string? Id)>();
        if (element.TryGetProperty("artists", out var artists) && artists.ValueKind == JsonValueKind.Array)
            foreach (var artist in artists.EnumerateArray()
                         .OrderBy(item => Text(item, "type")?.Equals("MAIN", StringComparison.OrdinalIgnoreCase) == true ? 0 : 1))
                if (Text(artist, "name") is { } name)
                    credits.Add((name, Id(artist) is { } id ? BuildExternalArtistId(StableProviderId, id) : null));
        if (credits.Count == 0 && element.TryGetProperty("artist", out var single) && Text(single, "name") is { } only)
            credits.Add((only, Id(single) is { } id ? BuildExternalArtistId(StableProviderId, id) : null));
        return credits.DistinctBy(credit => credit.Id ?? credit.Name, StringComparer.Ordinal).ToList();
    }

    internal static string? Image(string? cover, string size) =>
        string.IsNullOrWhiteSpace(cover) || !Guid.TryParse(cover, out var parsed)
            ? null : $"https://resources.tidal.com/images/{parsed.ToString("D").Replace('-', '/')}/{size}.jpg";

    internal static bool ValidId(string? value) => value is { Length: > 0 and <= 20 } && value.All(char.IsAsciiDigit);

    private static string? Id(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty("id", out var id)
            ? id.ValueKind switch
            {
                JsonValueKind.Number when id.TryGetInt64(out var number) && number > 0 => number.ToString(CultureInfo.InvariantCulture),
                JsonValueKind.String when ValidId(id.GetString()) => id.GetString(),
                _ => null
            }
            : null;

    private static string? Text(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;

    private static int? Int(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number : null;

    private static int? Positive(int? value) => value > 0 ? value : null;

    private static double? Number(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) &&
        double.IsFinite(number) ? number : null;
}
