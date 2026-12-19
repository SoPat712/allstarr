using allstarr.Core.Playlists;
using allstarr.Models.Domain;
using allstarr.Models.Subsonic;
using System.Text.Json;
using allstarr.Core.Capabilities;
using System.Globalization;

namespace allstarr.Core.Providers.Deezer;

public sealed partial class DeezerProvider(DeezerHttpClient http) : ProviderCatalogMetadata(StableProviderId)
{
    public const string StableProviderId = "deezer";
    private const string BaseUrl = "https://api.deezer.com";
    private const string DeezerApiHost = "api.deezer.com";
    private const int MetadataPageSize = 100;

    public override async Task<List<Song>> SearchSongsAsync(string query, int limit = 20, CancellationToken cancellationToken = default)
    {
        var normalizedLimit = NormalizeSearchLimit(limit);
        var allSongs = new List<Song>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var queryVariant in BuildSearchQueryVariants(query))
        {
            var songs = await SearchSongsSingleQueryAsync(queryVariant, normalizedLimit, cancellationToken);
            foreach (var song in songs)
            {
                var key = !string.IsNullOrWhiteSpace(song.ExternalId) ? song.ExternalId : song.Id;
                if (string.IsNullOrWhiteSpace(key) || !seenIds.Add(key))
                {
                    continue;
                }

                allSongs.Add(song);
                if (allSongs.Count >= normalizedLimit)
                {
                    break;
                }
            }

            if (allSongs.Count >= normalizedLimit)
            {
                break;
            }
        }

        return allSongs;
    }

    private async Task<List<Song>> SearchSongsSingleQueryAsync(string query, int limit, CancellationToken cancellationToken)
    {
        try
        {
            var url = BuildRankedSearchUrl("track", query, limit);
            using var response = await GetAsync(url, cancellationToken);

            if (!response.IsSuccessStatusCode) return new List<Song>();

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var result = JsonDocument.Parse(json);

            var songs = new List<Song>();
            if (result.RootElement.TryGetProperty("data", out var data))
            {
                foreach (var track in data.EnumerateArray())
                {
                    var song = ParseDeezerTrack(track);
                    songs.Add(song);
                }
            }

            return songs;
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or HttpRequestException))
        {
            return new List<Song>();
        }
    }

    public override async Task<Song?> FindSongByIsrcAsync(string isrc, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(isrc))
        {
            return null;
        }

        try
        {
            var normalizedIsrc = isrc.Trim();
            var url = $"{BaseUrl}/track/isrc:{Uri.EscapeDataString(normalizedIsrc)}";
            using var response = await GetAsync(url, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var result = JsonDocument.Parse(json);
            if (result.RootElement.TryGetProperty("error", out _) ||
                !result.RootElement.TryGetProperty("id", out _))
            {
                return null;
            }

            var song = ParseDeezerTrackFull(result.RootElement);
            return string.Equals(song.Isrc, normalizedIsrc, StringComparison.OrdinalIgnoreCase)
                ? song
                : null;
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or HttpRequestException))
        {
            return null;
        }
    }

    public override async Task<List<Album>> SearchAlbumsAsync(string query, int limit = 20, CancellationToken cancellationToken = default)
    {
        var normalizedLimit = NormalizeSearchLimit(limit);
        var allAlbums = new List<Album>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var queryVariant in BuildSearchQueryVariants(query))
        {
            var albums = await SearchAlbumsSingleQueryAsync(queryVariant, normalizedLimit, cancellationToken);
            foreach (var album in albums)
            {
                var key = !string.IsNullOrWhiteSpace(album.ExternalId) ? album.ExternalId : album.Id;
                if (string.IsNullOrWhiteSpace(key) || !seenIds.Add(key))
                {
                    continue;
                }

                allAlbums.Add(album);
                if (allAlbums.Count >= normalizedLimit)
                {
                    break;
                }
            }

            if (allAlbums.Count >= normalizedLimit)
            {
                break;
            }
        }

        return allAlbums;
    }

    private async Task<List<Album>> SearchAlbumsSingleQueryAsync(string query, int limit, CancellationToken cancellationToken)
    {
        try
        {
            var url = BuildRankedSearchUrl("album", query, limit);
            using var response = await GetAsync(url, cancellationToken);

            if (!response.IsSuccessStatusCode) return new List<Album>();

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var result = JsonDocument.Parse(json);

            var albums = new List<Album>();
            if (result.RootElement.TryGetProperty("data", out var data))
            {
                foreach (var album in data.EnumerateArray())
                {
                    albums.Add(ParseDeezerAlbum(album));
                }
            }

            return albums;
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or HttpRequestException))
        {
            return new List<Album>();
        }
    }

    public override async Task<List<Artist>> SearchArtistsAsync(string query, int limit = 20, CancellationToken cancellationToken = default)
    {
        var normalizedLimit = NormalizeSearchLimit(limit);
        var allArtists = new List<Artist>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var queryVariant in BuildSearchQueryVariants(query))
        {
            var artists = await SearchArtistsSingleQueryAsync(queryVariant, normalizedLimit, cancellationToken);
            foreach (var artist in artists)
            {
                var key = !string.IsNullOrWhiteSpace(artist.ExternalId) ? artist.ExternalId : artist.Id;
                if (string.IsNullOrWhiteSpace(key) || !seenIds.Add(key))
                {
                    continue;
                }

                allArtists.Add(artist);
                if (allArtists.Count >= normalizedLimit)
                {
                    break;
                }
            }

            if (allArtists.Count >= normalizedLimit)
            {
                break;
            }
        }

        return allArtists;
    }

    private async Task<List<Artist>> SearchArtistsSingleQueryAsync(string query, int limit, CancellationToken cancellationToken)
    {
        try
        {
            var url = BuildRankedSearchUrl("artist", query, limit);
            using var response = await GetAsync(url, cancellationToken);

            if (!response.IsSuccessStatusCode) return new List<Artist>();

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var result = JsonDocument.Parse(json);

            var artists = new List<Artist>();
            if (result.RootElement.TryGetProperty("data", out var data))
            {
                foreach (var artist in data.EnumerateArray())
                {
                    artists.Add(ParseDeezerArtist(artist));
                }
            }

            return artists;
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or HttpRequestException))
        {
            return new List<Artist>();
        }
    }

    private static IReadOnlyList<string> BuildSearchQueryVariants(string query)
    {
        var variants = new List<string>();

        AddQueryVariant(variants, query);

        if (query.Contains('&'))
        {
            AddQueryVariant(variants, query.Replace("&", " and "));
        }

        return variants;
    }

    private static void AddQueryVariant(List<string> variants, string candidate)
    {
        var normalized = System.Text.RegularExpressions.Regex.Replace(candidate, @"\s+", " ").Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return;
        }

        if (!variants.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            variants.Add(normalized);
        }
    }

    private static int NormalizeSearchLimit(int limit)
    {
        return Math.Max(1, limit);
    }

    private static string BuildRankedSearchUrl(string searchType, string query, int limit)
    {
        return $"{BaseUrl}/search/{searchType}?q={Uri.EscapeDataString(query)}&limit={limit}&order=RANKING";
    }

    public override async Task<Song?> GetSongAsync(string externalProvider, string externalId, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(externalProvider, "deezer", StringComparison.OrdinalIgnoreCase)) return null;

        var url = $"{BaseUrl}/track/{externalId}";
        using var response = await GetAsync(url, cancellationToken);

        if (!response.IsSuccessStatusCode) return null;

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        using var trackDocument = JsonDocument.Parse(json);
        var track = trackDocument.RootElement;

        if (track.TryGetProperty("error", out _)) return null;

        // For an individual track, get full metadata
        var song = ParseDeezerTrackFull(track);

        // Get additional info from album (genre, total track count, label, copyright)
        if (track.TryGetProperty("album", out var albumRef) &&
            albumRef.TryGetProperty("id", out var albumIdEl))
        {
            var albumId = albumIdEl.GetInt64().ToString(CultureInfo.InvariantCulture);
            try
            {
                var albumUrl = $"{BaseUrl}/album/{albumId}";
                using var albumResponse = await GetAsync(albumUrl, cancellationToken);
                if (albumResponse.IsSuccessStatusCode)
                {
                    var albumJson = await albumResponse.Content.ReadAsStringAsync(cancellationToken);
                    using var albumDocument = JsonDocument.Parse(albumJson);
                    var albumData = albumDocument.RootElement;

                    if (song.AlbumArtists.Count == 0)
                        song.AlbumArtists = CatalogDescriptiveMetadata.AlbumArtists(albumData, "deezer");

                    // Genre
                    if (DeezerGenres(albumData) is { Count: > 0 } genres)
                    {
                        song.Genres = genres;
                        song.Genre = genres[0];
                    }

                    // Total track count
                    if (albumData.TryGetProperty("nb_tracks", out var nbTracks))
                    {
                        song.TotalTracks = nbTracks.GetInt32();
                    }

                    // Label
                    if (albumData.TryGetProperty("label", out var label))
                    {
                        song.Label = label.GetString();
                    }

                    // Cover art XL if not already set
                    if (string.IsNullOrEmpty(song.CoverArtUrlLarge))
                    {
                        if (albumData.TryGetProperty("cover_xl", out var coverXl))
                        {
                            song.CoverArtUrlLarge = coverXl.GetString();
                        }
                        else if (albumData.TryGetProperty("cover_big", out var coverBig))
                        {
                            song.CoverArtUrlLarge = coverBig.GetString();
                        }
                    }
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // If we can't get the album, continue with track info only
            }
        }

        return song;
    }

    public override async Task<Album?> GetAlbumAsync(string externalProvider, string externalId, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(externalProvider, "deezer", StringComparison.OrdinalIgnoreCase)) return null;

        var url = $"{BaseUrl}/album/{externalId}";
        using var response = await GetAsync(url, cancellationToken);

        if (!response.IsSuccessStatusCode) return null;

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        using var albumDocument = JsonDocument.Parse(json);
        var albumElement = albumDocument.RootElement;

        if (albumElement.TryGetProperty("error", out _)) return null;

        var album = ParseDeezerAlbum(albumElement);

        var trackIndex = 1;
        var embeddedTrackCount = 0;

        void AddTrack(JsonElement track, List<Song> songs)
        {
            // Pass the album artist to ensure proper folder organization
            var song = ParseDeezerTrack(track, trackIndex, album.Artist);

            // Ensure album metadata is set (tracks in album response may not have full album object)
            song.Album = album.Title;
            song.AlbumId = album.Id;
            song.AlbumArtist = album.Artist;

            songs.Add(song);

            trackIndex++;
        }

        // Deezer album details embed the first page of tracks.
        if (albumElement.TryGetProperty("tracks", out var tracks) &&
            tracks.TryGetProperty("data", out var tracksData))
        {
            foreach (var track in tracksData.EnumerateArray())
            {
                embeddedTrackCount++;
                AddTrack(track, album.Songs);
            }
        }

        if (album.SongCount.HasValue && embeddedTrackCount < album.SongCount.Value ||
            album.Songs.Any(song => string.IsNullOrWhiteSpace(song.Isrc)))
        {
            var pagedSongs = new List<Song>();
            trackIndex = 1;

            try
            {
                var pagedTrackCount = await ReadPagedDataAsync(
                    index => BuildMetadataPageUrl($"album/{Uri.EscapeDataString(externalId)}/tracks", index),
                    track => AddTrack(track, pagedSongs),
                    cancellationToken);

                if (pagedTrackCount > embeddedTrackCount || pagedTrackCount == embeddedTrackCount &&
                    pagedSongs.Zip(album.Songs).All(pair => pair.First.ExternalId == pair.Second.ExternalId))
                {
                    album.Songs.Clear();
                    album.Songs.AddRange(pagedSongs);
                }
            }
            catch (Exception exception) when (embeddedTrackCount >= album.SongCount &&
                                              exception is HttpRequestException or JsonException)
            {
                // Full embedded tracks remain usable when optional recording evidence is unavailable.
            }
        }

        return album;
    }

    public override async Task<Artist?> GetArtistAsync(string externalProvider, string externalId, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(externalProvider, "deezer", StringComparison.OrdinalIgnoreCase)) return null;

        var url = $"{BaseUrl}/artist/{externalId}";
        using var response = await GetAsync(url, cancellationToken);

        if (!response.IsSuccessStatusCode) return null;

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        using var artistDocument = JsonDocument.Parse(json);
        var artist = artistDocument.RootElement;

        if (artist.TryGetProperty("error", out _)) return null;

        return ParseDeezerArtist(artist);
    }

    public override async Task<ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>> GetArtistAlbumsAsync(
        ProviderExecutionContext context, ProviderArtistItemsRequest request)
    {
        var failure = ValidateContext(context);
        if (failure != null) return ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>.Failure(failure);
        if (request.Id.ProviderId != ProviderId || request.Id.ResourceKind != ProviderResourceKind.Artist)
            return ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>.Failure(new(ProviderErrorKind.Forbidden));
        if (request.ExpectedSnapshotVersion != null ||
            !int.TryParse(request.Page.Cursor ?? "0", NumberStyles.None, CultureInfo.InvariantCulture, out var offset) ||
            offset > int.MaxValue - request.Page.Limit)
            return ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>.Failure(new(ProviderErrorKind.NotSupported));
        try
        {
            var limit = Math.Min(request.Page.Limit, MetadataPageSize);
            using var response = await GetAsync(
                $"{BaseUrl}/artist/{Uri.EscapeDataString(request.Id.Value)}/albums?index={offset}&limit={limit}", context.CancellationToken);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(context.CancellationToken));
            var root = document.RootElement;
            if (root.TryGetProperty("error", out _) || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>.Failure(new(ProviderErrorKind.TransientFailure));
            var records = data.EnumerateArray().Take(limit).ToArray();
            var albums = MapValid(records, ParseDeezerAlbum);
            if (albums.Any(album => string.IsNullOrWhiteSpace(album.Artist)))
            {
                var name = CatalogDescriptiveMetadata.Text(root, "name") ??
                    (root.TryGetProperty("artist", out var artist) ? CatalogDescriptiveMetadata.Text(artist, "name") : null);
                name ??= (await GetArtistAsync(ProviderId, request.Id.Value, context.CancellationToken))?.Name;
                foreach (var album in albums.Where(album => string.IsNullOrWhiteSpace(album.Artist)))
                {
                    album.Artist = name ?? string.Empty;
                    album.ArtistId ??= BuildExternalArtistId(ProviderId, request.Id.Value);
                }
            }
            context.CancellationToken.ThrowIfCancellationRequested();
            var values = MapValid(albums, MapAlbum);
            var nextOffset = offset + records.Length;
            var hasNext = records.Length > 0 && (root.TryGetProperty("total", out var total) && total.TryGetInt32(out var count)
                ? nextOffset < count : GetNextPageUrl(root) != null || records.Length == limit);
            return ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>.Success(new(ProviderId, values,
                hasNext ? nextOffset.ToString(CultureInfo.InvariantCulture) : null, hasNext || values.Count < records.Length));
        }
        catch (OperationCanceledException) { return ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>.Failure(new(ProviderErrorKind.Canceled)); }
        catch (HttpRequestException exception) { return ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>.Failure(HttpError(exception)); }
        catch { return ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>.Failure(new(ProviderErrorKind.TransientFailure)); }
    }

    public override async Task<List<Album>> GetArtistAlbumsAsync(string externalProvider, string externalId, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(externalProvider, "deezer", StringComparison.OrdinalIgnoreCase)) return new List<Album>();

        var albums = new List<Album>();
        await ReadPagedDataAsync(
            index => BuildMetadataPageUrl($"artist/{Uri.EscapeDataString(externalId)}/albums", index),
            album => albums.Add(ParseDeezerAlbum(album)),
            cancellationToken);

        if (albums.Any(album => string.IsNullOrWhiteSpace(album.Artist)))
        {
            var artist = await GetArtistAsync(externalProvider, externalId, cancellationToken);
            if (artist != null)
            {
                foreach (var album in albums.Where(album => string.IsNullOrWhiteSpace(album.Artist)))
                {
                    album.Artist = artist.Name;
                    album.ArtistId = artist.Id;
                }
            }
        }

        return albums.Where(album => !string.IsNullOrWhiteSpace(album.Artist)).ToList();
    }

    public override async Task<ProviderOutcome<ProviderPage<ProviderTrackMetadata>>> GetArtistTracksAsync(
        ProviderExecutionContext context, ProviderArtistItemsRequest request)
    {
        if (request.Page.Limit >= 50) return await base.GetArtistTracksAsync(context, request);
        var failure = ValidateContext(context);
        if (failure != null) return ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(failure);
        if (request.Id.ProviderId != ProviderId || request.Id.ResourceKind != ProviderResourceKind.Artist)
            return ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(new(ProviderErrorKind.Forbidden));
        if (request.ExpectedSnapshotVersion != null ||
            !int.TryParse(request.Page.Cursor ?? "0", NumberStyles.None, CultureInfo.InvariantCulture, out var offset) ||
            offset > int.MaxValue - request.Page.Limit)
            return ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(new(ProviderErrorKind.NotSupported));
        try
        {
            var limit = request.Page.Limit;
            using var response = await GetAsync(
                $"{BaseUrl}/artist/{Uri.EscapeDataString(request.Id.Value)}/top?index={offset}&limit={limit}", context.CancellationToken);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(context.CancellationToken));
            var root = document.RootElement;
            if (root.TryGetProperty("error", out _) || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(new(ProviderErrorKind.TransientFailure));
            var records = data.EnumerateArray().Take(limit).ToArray();
            var tracks = MapValid(records, track => ParseDeezerTrack(track));
            context.CancellationToken.ThrowIfCancellationRequested();
            var values = MapValid(tracks, MapTrack);
            var nextOffset = offset + records.Length;
            var hasNext = records.Length > 0 && (root.TryGetProperty("total", out var total) && total.TryGetInt32(out var count)
                ? nextOffset < count : GetNextPageUrl(root) != null || records.Length == limit);
            return ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new(ProviderId, values,
                hasNext ? nextOffset.ToString(CultureInfo.InvariantCulture) : null, hasNext || values.Count < records.Length));
        }
        catch (OperationCanceledException) { return ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(new(ProviderErrorKind.Canceled)); }
        catch (HttpRequestException exception) { return ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(HttpError(exception)); }
        catch { return ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(new(ProviderErrorKind.TransientFailure)); }
    }

    public override async Task<List<Song>> GetArtistTracksAsync(string externalProvider, string externalId, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(externalProvider, "deezer", StringComparison.OrdinalIgnoreCase)) return new List<Song>();

        var url = $"{BaseUrl}/artist/{externalId}/top?limit=50";
        using var response = await GetAsync(url, cancellationToken);

        if (!response.IsSuccessStatusCode) return new List<Song>();

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        using var result = JsonDocument.Parse(json);

        var tracks = new List<Song>();
        if (result.RootElement.TryGetProperty("data", out var data))
        {
            foreach (var track in data.EnumerateArray())
            {
                tracks.Add(ParseDeezerTrack(track));
            }
        }

        return tracks;
    }

    // Deezer recommends through the seed artist's radio, which mixes in related artists.
    public override async Task<List<Song>?> GetSimilarTracksAsync(string externalId, int limit, CancellationToken cancellationToken = default)
    {
        using var trackResponse = await GetAsync($"{BaseUrl}/track/{Uri.EscapeDataString(externalId)}", cancellationToken);
        if (!trackResponse.IsSuccessStatusCode) return [];
        using var track = JsonDocument.Parse(await trackResponse.Content.ReadAsStringAsync(cancellationToken));
        if (!track.RootElement.TryGetProperty("artist", out var artist) ||
            !artist.TryGetProperty("id", out var artistId)) return [];

        using var radioResponse = await GetAsync(
            $"{BaseUrl}/artist/{artistId.GetInt64()}/radio?limit={Math.Clamp(limit + 1, 1, 100)}", cancellationToken);
        if (!radioResponse.IsSuccessStatusCode) return [];
        using var radio = JsonDocument.Parse(await radioResponse.Content.ReadAsStringAsync(cancellationToken));
        if (!radio.RootElement.TryGetProperty("data", out var data)) return [];
        return data.EnumerateArray()
            .Select(item => ParseDeezerTrack(item))
            .Where(song => song.ExternalId != externalId)
            .Take(limit)
            .ToList();
    }

    public override async Task<List<Artist>?> GetSimilarArtistsAsync(string externalId, int limit, CancellationToken cancellationToken = default)
    {
        using var response = await GetAsync(
            $"{BaseUrl}/artist/{Uri.EscapeDataString(externalId)}/related?limit={Math.Clamp(limit, 1, 100)}", cancellationToken);
        if (!response.IsSuccessStatusCode) return [];
        using var related = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        if (!related.RootElement.TryGetProperty("data", out var data)) return [];
        return data.EnumerateArray()
            .Select(ParseDeezerArtist)
            .Where(artist => artist.ExternalId != externalId)
            .Take(limit)
            .ToList();
    }

    private Song ParseDeezerTrack(JsonElement track, int? fallbackTrackNumber = null, string? albumArtist = null)
    {
        var externalId = track.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture);

        // Try to get track_position from API, fallback to provided index
        int? trackNumber = track.TryGetProperty("track_position", out var trackPos)
            ? trackPos.GetInt32()
            : fallbackTrackNumber;

        // Explicit content lyrics value
        var explicitContentLyrics = ExplicitContent(track);

        return new Song
        {
            Id = BuildExternalSongId("deezer", externalId),
            Title = track.GetProperty("title").GetString() ?? "",
            Artist = track.TryGetProperty("artist", out var artist)
                ? artist.GetProperty("name").GetString() ?? ""
                : "",
            ArtistId = track.TryGetProperty("artist", out var artistForId)
                ? BuildExternalArtistId("deezer", artistForId.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture))
                : null,
            Album = track.TryGetProperty("album", out var album)
                ? album.GetProperty("title").GetString() ?? ""
                : "",
            AlbumId = track.TryGetProperty("album", out var albumForId)
                ? BuildExternalAlbumId("deezer", albumForId.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture))
                : null,
            Duration = track.TryGetProperty("duration", out var duration)
                ? duration.GetInt32()
                : null,
            Track = trackNumber,
            CoverArtUrl = track.TryGetProperty("album", out var albumForCover) &&
                          albumForCover.TryGetProperty("cover_medium", out var cover)
                ? cover.GetString()
                : null,
            CoverArtUrlLarge = track.TryGetProperty("album", out var albumForLargeCover)
                ? DeezerText(albumForLargeCover, "cover_xl") ?? DeezerText(albumForLargeCover, "cover_big") : null,
            AlbumArtist = albumArtist,
            AlbumArtists = CatalogDescriptiveMetadata.EmbeddedAlbumArtists(track, "deezer"),
            Isrc = track.TryGetProperty("isrc", out var isrc)
                ? isrc.GetString()
                : null,
            IsLocal = false,
            ExternalProvider = "deezer",
            ExternalId = externalId,
            ExplicitContentLyrics = explicitContentLyrics
        };
    }

    /// <summary>
    /// Parses a Deezer track with all available metadata
    /// Used for GetSongAsync which returns complete data
    /// </summary>
    private Song ParseDeezerTrackFull(JsonElement track)
    {
        var externalId = track.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture);
        var albumFacts = track.TryGetProperty("album", out var embeddedAlbum) && embeddedAlbum.ValueKind == JsonValueKind.Object
            ? embeddedAlbum : default;
        var genres = DeezerGenres(albumFacts);

        // Track position et disc number
        int? trackNumber = track.TryGetProperty("track_position", out var trackPos)
            ? trackPos.GetInt32()
            : null;
        int? discNumber = track.TryGetProperty("disk_number", out var diskNum)
            ? diskNum.GetInt32()
            : null;

        // BPM
        int? bpm = track.TryGetProperty("bpm", out var bpmVal) && bpmVal.ValueKind == JsonValueKind.Number
            ? (int)bpmVal.GetDouble()
            : null;

        // ISRC
        string? isrc = track.TryGetProperty("isrc", out var isrcVal)
            ? isrcVal.GetString()
            : null;

        // Release date from album
        string? releaseDate = null;
        int? year = null;
        if (track.TryGetProperty("release_date", out var relDate))
        {
            releaseDate = relDate.GetString();
            year = ParseYearFromDateString(releaseDate);
        }
        else if (track.TryGetProperty("album", out var albumForDate) &&
                 albumForDate.TryGetProperty("release_date", out var albumRelDate))
        {
            releaseDate = albumRelDate.GetString();
            year = ParseYearFromDateString(releaseDate);
        }

        // Contributors (all artists including features)
        var contributors = new List<string>();
        var contributorIds = new List<string>();
        if (track.TryGetProperty("contributors", out var contribs))
        {
            foreach (var contrib in contribs.EnumerateArray())
            {
                if (contrib.TryGetProperty("name", out var contribName))
                {
                    var name = contribName.GetString();
                    if (!string.IsNullOrEmpty(name))
                    {
                        contributors.Add(name);
                        contributorIds.Add(contrib.TryGetProperty("id", out var contribId) &&
                                           contribId.ValueKind is JsonValueKind.Number or JsonValueKind.String
                            ? BuildExternalArtistId("deezer", contribId.ToString()) : string.Empty);
                    }
                }
            }
        }

        // Album artist (first artist from album, or main track artist)
        string? albumArtist = null;
        if (track.TryGetProperty("album", out var albumForArtist) &&
            albumForArtist.TryGetProperty("artist", out var albumArtistEl))
        {
            albumArtist = albumArtistEl.TryGetProperty("name", out var aName)
                ? aName.GetString()
                : null;
        }

        // Cover art URLs (different sizes)
        string? coverMedium = null;
        string? coverLarge = null;
        if (track.TryGetProperty("album", out var albumForCover))
        {
            coverMedium = albumForCover.TryGetProperty("cover_medium", out var cm)
                ? cm.GetString()
                : null;
            coverLarge = albumForCover.TryGetProperty("cover_xl", out var cxl)
                ? cxl.GetString()
                : (albumForCover.TryGetProperty("cover_big", out var cb) ? cb.GetString() : null);
        }

        // Explicit content lyrics value
        var explicitContentLyrics = ExplicitContent(track);

        return new Song
        {
            Id = BuildExternalSongId("deezer", externalId),
            Title = track.GetProperty("title").GetString() ?? "",
            Artist = track.TryGetProperty("artist", out var artist)
                ? artist.GetProperty("name").GetString() ?? ""
                : "",
            ArtistId = track.TryGetProperty("artist", out var artistForId)
                ? BuildExternalArtistId("deezer", artistForId.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture))
                : null,
            Artists = contributors.Count > 0 ? contributors : new List<string>(),
            ArtistIds = contributorIds.Count > 0 ? contributorIds : new List<string>(),
            Album = track.TryGetProperty("album", out var album)
                ? album.GetProperty("title").GetString() ?? ""
                : "",
            AlbumId = track.TryGetProperty("album", out var albumForId)
                ? BuildExternalAlbumId("deezer", albumForId.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture))
                : null,
            Duration = track.TryGetProperty("duration", out var duration)
                ? duration.GetInt32()
                : null,
            Track = trackNumber,
            DiscNumber = discNumber,
            TotalTracks = DeezerPositive(track, "total_tracks") ?? DeezerPositive(albumFacts, "nb_tracks"),
            TotalDiscs = DeezerPositive(track, "total_discs") ?? DeezerPositive(albumFacts, "nb_disk"),
            Upc = DeezerText(track, "upc") ?? DeezerText(albumFacts, "upc"),
            Genre = genres.FirstOrDefault(),
            Genres = genres,
            Label = albumFacts.ValueKind == JsonValueKind.Object ? CatalogDescriptiveMetadata.Label(albumFacts) : null,
            Copyright = DeezerText(track, "copyright") ?? DeezerText(albumFacts, "copyright"),
            Notes = DeezerText(track, "description") ?? DeezerText(albumFacts, "description"),
            Year = year,
            Bpm = bpm,
            Isrc = isrc,
            ReleaseDate = releaseDate,
            AlbumArtist = albumArtist,
            AlbumArtists = CatalogDescriptiveMetadata.EmbeddedAlbumArtists(track, "deezer"),
            Contributors = contributors,
            CoverArtUrl = coverMedium,
            CoverArtUrlLarge = coverLarge,
            IsLocal = false,
            ExternalProvider = "deezer",
            ExternalId = externalId,
            ExplicitContentLyrics = explicitContentLyrics
        };
    }

    private static string? DeezerText(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(name, out var item) && item.ValueKind is JsonValueKind.String or JsonValueKind.Number
            ? item.ToString() : null;

    private static int? DeezerPositive(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var number) && number > 0
            ? number : null;

    private static List<string> DeezerGenres(JsonElement album) => album.ValueKind == JsonValueKind.Object &&
        album.TryGetProperty("genres", out var genres) && genres.ValueKind == JsonValueKind.Object &&
        genres.TryGetProperty("data", out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().Select(item => DeezerText(item, "name")).Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name!).Distinct(StringComparer.OrdinalIgnoreCase).ToList() : [];

    private static int? ExplicitContent(JsonElement track)
    {
        if (track.TryGetProperty("explicit_content_lyrics", out var rating) && rating.ValueKind != JsonValueKind.Null)
            return rating.ValueKind == JsonValueKind.Number && rating.TryGetInt32(out var value) ? value : null;
        return track.TryGetProperty("explicit_lyrics", out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? flag.GetBoolean() ? 1 : 0 : null;
    }

    private Album ParseDeezerAlbum(JsonElement album)
    {
        var externalId = album.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture);
        var releaseType = DeezerText(album, "record_type")?.ToLowerInvariant();
        if (releaseType == "compile") releaseType = "compilation";

        return new Album
        {
            Id = BuildExternalAlbumId("deezer", externalId),
            Title = album.GetProperty("title").GetString() ?? "",
            Artist = album.TryGetProperty("artist", out var artist)
                ? DeezerText(artist, "name") ?? ""
                : "",
            ArtistId = album.TryGetProperty("artist", out var artistForId)
                ? BuildExternalArtistId("deezer", artistForId.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture))
                : null,
            ReleaseDate = album.TryGetProperty("release_date", out var fullReleaseDate) ? fullReleaseDate.GetString() : null,
            Year = album.TryGetProperty("release_date", out var releaseDate)
                ? ParseYearFromDateString(releaseDate.GetString())
                : null,
            SongCount = album.TryGetProperty("nb_tracks", out var nbTracks)
                ? nbTracks.GetInt32()
                : null,
            CoverArtUrl = DeezerText(album, "cover_xl") ?? DeezerText(album, "cover_big") ?? DeezerText(album, "cover_medium"),
            Genre = album.TryGetProperty("genres", out var genres) &&
                    genres.TryGetProperty("data", out var genresData) &&
                    genresData.GetArrayLength() > 0
                ? genresData[0].GetProperty("name").GetString()
                : null,
            Artists = CatalogDescriptiveMetadata.AlbumArtists(album, "deezer"),
            Label = CatalogDescriptiveMetadata.Label(album),
            Notes = CatalogDescriptiveMetadata.Text(album, "description"),
            IsExplicit = album.TryGetProperty("explicit_lyrics", out var explicitValue) &&
                         explicitValue.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? explicitValue.GetBoolean() : null,
            Upc = DeezerText(album, "upc"),
            Edition = DeezerText(album, "edition"),
            ReleaseType = releaseType,
            ExclusionReason = releaseType == "compilation" ? "compilation" : null,
            IsLocal = false,
            ExternalProvider = "deezer",
            ExternalId = externalId
        };
    }

    private Artist ParseDeezerArtist(JsonElement artist)
    {
        var externalId = artist.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture);

        return new Artist
        {
            Id = BuildExternalArtistId("deezer", externalId),
            Name = artist.GetProperty("name").GetString() ?? "",
            ImageUrl = DeezerText(artist, "picture_xl") ?? DeezerText(artist, "picture_big") ?? DeezerText(artist, "picture_medium"),
            AlbumCount = artist.TryGetProperty("nb_album", out var nbAlbum)
                ? nbAlbum.GetInt32()
                : null,
            IsLocal = false,
            ExternalProvider = "deezer",
            ExternalId = externalId
        };
    }

    public override async Task<List<ExternalPlaylist>> SearchPlaylistsAsync(string query, int limit = 20, CancellationToken cancellationToken = default)
    {
        var normalizedLimit = NormalizeSearchLimit(limit);
        var allPlaylists = new List<ExternalPlaylist>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var queryVariant in BuildSearchQueryVariants(query))
        {
            var playlists = await SearchPlaylistsSingleQueryAsync(queryVariant, normalizedLimit, cancellationToken);
            foreach (var playlist in playlists)
            {
                var key = !string.IsNullOrWhiteSpace(playlist.ExternalId) ? playlist.ExternalId : playlist.Id;
                if (string.IsNullOrWhiteSpace(key) || !seenIds.Add(key))
                {
                    continue;
                }

                allPlaylists.Add(playlist);
                if (allPlaylists.Count >= normalizedLimit)
                {
                    break;
                }
            }

            if (allPlaylists.Count >= normalizedLimit)
            {
                break;
            }
        }

        return allPlaylists;
    }

    private async Task<List<ExternalPlaylist>> SearchPlaylistsSingleQueryAsync(string query, int limit, CancellationToken cancellationToken)
    {
        try
        {
            var url = BuildRankedSearchUrl("playlist", query, limit);
            using var response = await GetAsync(url, cancellationToken);

            if (!response.IsSuccessStatusCode) return new List<ExternalPlaylist>();

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var result = JsonDocument.Parse(json);

            var playlists = new List<ExternalPlaylist>();
            if (result.RootElement.TryGetProperty("data", out var data))
            {
                foreach (var playlist in data.EnumerateArray())
                {
                    playlists.Add(ParseDeezerPlaylist(playlist));
                }
            }

            return playlists;
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or HttpRequestException))
        {
            return new List<ExternalPlaylist>();
        }
    }

    public override async Task<ExternalPlaylist?> GetPlaylistAsync(string externalProvider, string externalId, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(externalProvider, "deezer", StringComparison.OrdinalIgnoreCase)) return null;

        try
        {
            var url = $"{BaseUrl}/playlist/{externalId}";
            using var response = await GetAsync(url, cancellationToken);

            if (!response.IsSuccessStatusCode) return null;

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var playlistDocument = JsonDocument.Parse(json);
            var playlistElement = playlistDocument.RootElement;

            if (playlistElement.TryGetProperty("error", out _)) return null;

            return ParseDeezerPlaylist(playlistElement);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or HttpRequestException))
        {
            return null;
        }
    }

    public override async Task<List<Song>> GetPlaylistTracksAsync(string externalProvider, string externalId, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(externalProvider, "deezer", StringComparison.OrdinalIgnoreCase)) return new List<Song>();

        try
        {
            var url = $"{BaseUrl}/playlist/{externalId}";
            using var response = await GetAsync(url, cancellationToken);

            if (!response.IsSuccessStatusCode) return new List<Song>();

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var playlistDocument = JsonDocument.Parse(json);
            var playlistElement = playlistDocument.RootElement;

            if (playlistElement.TryGetProperty("error", out _)) return new List<Song>();

            var songs = new List<Song>();

            // Get playlist name for album field
            var playlistName = playlistElement.TryGetProperty("title", out var titleEl)
                ? titleEl.GetString() ?? "Unknown Playlist"
                : "Unknown Playlist";
            var trackIndex = 1;
            var embeddedTrackCount = 0;

            void AddTrack(JsonElement track, List<Song> tracks)
            {
                // For playlists, use the track's own artist (not a single album artist)
                var song = ParseDeezerTrack(track, trackIndex);

                // Override album name to be the playlist name
                song.Album = playlistName;

                // Playlists should not have disc numbers - always set to null.
                // This prevents Jellyfin from splitting the playlist into multiple "discs".
                song.DiscNumber = null;

                tracks.Add(song);

                trackIndex++;
            }

            if (playlistElement.TryGetProperty("tracks", out var tracks) &&
                tracks.TryGetProperty("data", out var tracksData))
            {
                foreach (var track in tracksData.EnumerateArray())
                {
                    embeddedTrackCount++;
                    AddTrack(track, songs);
                }
            }

            if (playlistElement.TryGetProperty("nb_tracks", out var trackCountElement) &&
                trackCountElement.TryGetInt32(out var trackCount) &&
                embeddedTrackCount < trackCount)
            {
                var pagedSongs = new List<Song>();
                trackIndex = 1;

                var pagedTrackCount = await ReadPagedDataAsync(
                    index => BuildMetadataPageUrl($"playlist/{Uri.EscapeDataString(externalId)}/tracks", index),
                    track => AddTrack(track, pagedSongs),
                    cancellationToken);

                if (pagedTrackCount > embeddedTrackCount)
                {
                    songs.Clear();
                    songs.AddRange(pagedSongs);
                }
            }

            return songs;
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or HttpRequestException))
        {
            return new List<Song>();
        }
    }

    private async Task<int> ReadPagedDataAsync(
        Func<int, string> buildIndexedPageUrl,
        Action<JsonElement> addItem,
        CancellationToken cancellationToken)
    {
        string? pageUrl = buildIndexedPageUrl(0);
        var itemCount = 0;
        var seenPageUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (IsOfficialDeezerApiUrl(pageUrl) && seenPageUrls.Add(pageUrl!))
        {
            using var response = await GetAsync(pageUrl!, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                break;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var result = JsonDocument.Parse(json);
            if (result.RootElement.TryGetProperty("error", out _) ||
                !result.RootElement.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Array)
            {
                break;
            }

            var pageItemCount = 0;
            foreach (var item in data.EnumerateArray())
            {
                addItem(item);
                itemCount++;
                pageItemCount++;
            }

            pageUrl = GetNextPageUrl(result.RootElement) ??
                      GetIndexedNextPageUrl(result.RootElement, buildIndexedPageUrl, itemCount, pageItemCount);
        }

        return itemCount;
    }

    private async Task<HttpResponseMessage> GetAsync(string url, CancellationToken cancellationToken)
    {
        var response = await http.GetAsync(url, cancellationToken);
        if (response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return response;
        try { response.EnsureSuccessStatusCode(); }
        finally { response.Dispose(); }
        return response;
    }

    private static string BuildMetadataPageUrl(string endpoint, int index)
    {
        return $"{BaseUrl}/{endpoint.TrimStart('/')}?index={index}&limit={MetadataPageSize}";
    }

    private static string? GetNextPageUrl(JsonElement result)
    {
        if (!result.TryGetProperty("next", out var next) ||
            next.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var pageUrl = next.GetString();
        return IsOfficialDeezerApiUrl(pageUrl) ? pageUrl : null;
    }

    private static string? GetIndexedNextPageUrl(
        JsonElement result,
        Func<int, string> buildIndexedPageUrl,
        int itemCount,
        int pageItemCount)
    {
        if (pageItemCount == 0)
        {
            return null;
        }

        if (result.TryGetProperty("total", out var total) &&
            total.TryGetInt32(out var totalCount))
        {
            return itemCount < totalCount
                ? buildIndexedPageUrl(itemCount)
                : null;
        }

        return pageItemCount >= MetadataPageSize
            ? buildIndexedPageUrl(itemCount)
            : null;
    }

    private static bool IsOfficialDeezerApiUrl(string? url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
               string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(uri.Host, DeezerApiHost, StringComparison.OrdinalIgnoreCase);
    }

    private ExternalPlaylist ParseDeezerPlaylist(JsonElement playlist)
    {
        var externalId = playlist.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture);

        // Get curator/creator name
        string? curatorName = null;
        if (playlist.TryGetProperty("user", out var user) &&
            user.TryGetProperty("name", out var userName))
        {
            curatorName = userName.GetString();
        }
        else if (playlist.TryGetProperty("creator", out var creator) &&
                 creator.TryGetProperty("name", out var creatorName))
        {
            curatorName = creatorName.GetString();
        }

        // Get creation date
        DateTime? createdDate = null;
        if (playlist.TryGetProperty("creation_date", out var creationDateEl))
        {
            var dateStr = creationDateEl.GetString();
            if (!string.IsNullOrEmpty(dateStr) && DateTime.TryParse(dateStr, out var date))
            {
                createdDate = date;
            }
        }

        return new ExternalPlaylist
        {
            Id = PlaylistIdHelper.CreatePlaylistId("deezer", externalId),
            Name = playlist.GetProperty("title").GetString() ?? "",
            Description = playlist.TryGetProperty("description", out var desc)
                ? desc.GetString()
                : null,
            CuratorName = curatorName,
            Provider = "deezer",
            ExternalId = externalId,
            TrackCount = playlist.TryGetProperty("nb_tracks", out var nbTracks)
                ? nbTracks.GetInt32()
                : 0,
            Duration = playlist.TryGetProperty("duration", out var duration)
                ? duration.GetInt32()
                : 0,
            CoverUrl = playlist.TryGetProperty("picture_medium", out var picture)
                ? picture.GetString()
                : (playlist.TryGetProperty("picture_big", out var pictureBig)
                    ? pictureBig.GetString()
                    : null),
            CreatedDate = createdDate
        };
    }
}
