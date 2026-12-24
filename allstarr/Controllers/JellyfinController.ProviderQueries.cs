using System.Text.Json;
using allstarr.Core.Favorites;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using allstarr.Services.Jellyfin;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

public partial class JellyfinController
{
    private sealed record ExternalArtistQueryData(List<Song> Tracks, List<Album> Albums, Artist? Artist);
    private readonly Dictionary<string, ExternalArtistQueryData> _artistQueryData = new(StringComparer.Ordinal);

    private readonly Dictionary<string, List<Dictionary<string, object?>>> _curatorQueryRows = new(StringComparer.OrdinalIgnoreCase);

    private async Task<List<Dictionary<string, object?>>> ReadCuratorQueryRowsAsync(string externalId)
    {
        var name = externalId.Replace("curator-", "", StringComparison.OrdinalIgnoreCase);
        if (_curatorQueryRows.TryGetValue(name, out var cached)) return cached;
        var playlists = await _providerGateway.SearchPlaylistsAsync(HttpContext.RequireProtocolExecutionContext(), name, 50);
        var rows = playlists.Where(playlist => string.Equals(playlist.CuratorName, name, StringComparison.OrdinalIgnoreCase))
            .Select(_responseBuilder.ConvertPlaylistToAlbumItem).ToList();
        _curatorQueryRows[name] = rows;
        return rows;
    }

    // Where a service album's songs stand on it. A library copy among them keeps the media server's own numbers, which are
    // its place on the library's album, so the list is ordered by these instead.
    private readonly Dictionary<Dictionary<string, object?>, (int Disc, int Track)> _albumPlaces = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Dictionary<string, object?>, double> _searchFit = new(ReferenceEqualityComparer.Instance);

    // The service album rows of this request with their songs, so a listener's own copies can stand in for them.
    private readonly Dictionary<Dictionary<string, object?>, Song> _albumSongs = new(ReferenceEqualityComparer.Instance);

    private readonly Dictionary<string, Guid> _queryRecordings = new(JellyfinItemIdComparer.Instance);

    private Dictionary<string, object?> QuerySong(Song song)
    {
        if (song.CanonicalRecordingId is { } recording && recording != Guid.Empty) _queryRecordings.TryAdd(song.Id, recording);
        return _responseBuilder.ConvertSongToJellyfinItem(song,
            ExternalTrackPresentation.Preferences(HttpContext), null, includeAllFields: true);
    }

    private async Task<IActionResult> ReadArtistSearchAsync(string cleanQuery, int limit)
    {
        var nativeTask = GetLocalArtistsResultForCurrentRequest(cleanQuery);
        var providerTask = _providerGateway.SearchAsync(HttpContext.RequireProtocolExecutionContext(), cleanQuery, 0, 0, 200);
        await Task.WhenAll(nativeTask, providerTask);
        var (native, _) = await nativeTask;
        using (native)
        {
            if (native != null) CaptureNativeQueryRows(native.RootElement);
            var rows = native != null && native.RootElement.TryGetProperty("Items", out var items)
                ? items.EnumerateArray().Select(item => item.Deserialize<Dictionary<string, object?>>() ?? []).ToList() : [];
            // A service artist hides behind a library artist only when matched songs link them; names alone never do.
            var libraryNames = rows.Select(item => JellyfinProviderQuery.Text(item, "Name")).ToArray();
            _musicSearch.ProbeArtists(HttpContext.RequireProtocolExecutionContext(), (await providerTask).Artists, libraryNames);
            var providerArtists = (await providerTask).Artists.Where(artist => !_musicSearch.IsEmptyArtist(artist)).ToList();
            var linked = await _musicSearch.LinkedProviderArtistsAsync(HttpContext.RequireProtocolExecutionContext(),
                libraryNames, providerArtists, HttpContext.RequestAborted);
            foreach (var row in rows) _searchFit[row] = SearchRelevanceRanker.ScoreArtist(cleanQuery, JellyfinProviderQuery.Text(row, "Name"));
            foreach (var artist in MusicSearchService.OneServiceArtistPerName(providerArtists.Where(artist => !MusicSearchService.IsLinked(artist, linked))))
            {
                var row = _responseBuilder.ConvertArtistForQuery(artist);
                // The name an app shows can carry a label for songs that aren't in the library.
                _searchFit[row] = SearchRelevanceRanker.ScoreArtist(cleanQuery, artist.Name);
                rows.Add(row);
            }
            return await ShapeProviderQueryAsync(rows, nativeAlreadyFiltered: true, defaultLimit: limit,
                searchPaginationScope: SearchPaginationScope(Request.Path.Value));
        }
    }

    private async Task<ContentResult> ShapeProviderQueryAsync(IEnumerable<Dictionary<string, object?>> rows,
        string? defaultSort = null, bool deduplicate = true, bool nativeAlreadyFiltered = false, int defaultLimit = int.MaxValue,
        int? totalRecordCount = null, string? searchPaginationScope = null, bool oneAlbum = false)
    {
        var items = rows.ToList();
        var context = HttpContext.RequireProtocolExecutionContext();
        var requestedUser = Request.RouteValues.TryGetValue("userId", out var routeUser) ? routeUser?.ToString() : Request.Query["UserId"].ToString();
        if (_favoriteViews != null && items.Any(IsProviderQueryItem) &&
            (string.IsNullOrWhiteSpace(requestedUser) || requestedUser == context.VerifiedBackendPrincipalId))
        {
            var favorites = await _favoriteViews.ReadForRequestAsync(HttpContext);
            var ids = favorites.Select(item => item.ItemId).ToHashSet(FavoriteViewReader.ItemComparer(favorites));
            foreach (var item in items.Where(IsProviderQueryItem))
                if (ids.Contains(JellyfinProviderQuery.Text(item, "Id")) &&
                    item.GetValueOrDefault("UserData") is IDictionary<string, object> data)
                    data["IsFavorite"] = true;
        }
        var query = new JellyfinProviderQuery(Request.Query, GetEffectiveSearchTerm(Request.Query["SearchTerm"], Request.QueryString.Value), defaultLimit)
        { AlbumPlaces = _albumPlaces, SearchFit = _searchFit.Count == 0 ? null : _searchFit };
        Func<IEnumerable<Dictionary<string, object?>>, IEnumerable<Dictionary<string, object?>>>? reconcile =
            // One album's list keeps every place on it, even two of one recording, so it holds as many songs as the album says.
            deduplicate && !oneAlbum ? ReconcileQueryRows : null;
        var ordered = query.FilterAndSort(items, defaultSort, deduplicate, nativeAlreadyFiltered, reconcile);
        if (searchPaginationScope != null)
            ordered = _musicSearch.PreserveSearchOrder(context,
                GetEffectiveSearchTerm(Request.Query["SearchTerm"], Request.QueryString.Value) ?? "",
                searchPaginationScope, query.StartIndex, query.Limit, ordered,
                item => GetItemType(item) + ":" + GetItemStringValue(item, "Id")).ToList();
        if (!HttpContext.Items.ContainsKey(JellyfinItemFields.PlaylistMembersKey))
            foreach (var item in ordered.Where(IsProviderQueryItem)) new JellyfinItemFields(Request.Query).Apply(item);
        if (_providerGateway is ProtocolProviderGateway gateway)
            gateway.QueueAlbumPrefetch(context, ordered.Skip(query.StartIndex).Take(query.Limit)
                .Where(item => GetItemType(item) == "MusicAlbum").Select(item => GetItemStringValue(item, "Id")));
        var response = _searchProtocolAdapter.ShapeItemsResponse(ordered, query.StartIndex, query.Limit, totalRecordCount);
        return new ContentResult
        {
            Content = PreserveNativeQueryRows(response.Body),
            ContentType = response.ContentType,
            StatusCode = response.StatusCode
        };
    }

    private static bool IsProviderQueryItem(Dictionary<string, object?> item) =>
        JellyfinItemIdComparer.IsExternalId(JellyfinProviderQuery.Text(item, "Id"));

    private async Task<IActionResult?> TryReadExternalQueryAsync(string? includeItemTypes, string? userId)
    {
        string[] relations = ["ArtistIds", "AlbumArtistIds", "ContributingArtistIds", "AlbumIds"];
        var requested = relations.ToDictionary(key => key, key => JellyfinProviderQuery.Values(Request.Query[key].ToString()));
        var external = requested.ToDictionary(pair => pair.Key, pair => pair.Value
            .Where(id => _localLibraryService.ParseExternalId(id).isExternal).ToArray());
        if (!external.Values.Any(ids => ids.Length > 0)) return null;

        var rows = new List<Dictionary<string, object?>>();
        var cache = new Dictionary<string, List<Dictionary<string, object?>>>(StringComparer.Ordinal);
        var groups = new Dictionary<string, HashSet<string>>();
        foreach (var (relation, ids) in external)
        {
            var members = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in ids.Distinct(JellyfinItemIdComparer.Instance))
            {
                var parsed = _localLibraryService.ParseExternalId(id);
                var role = relation == "AlbumArtistIds" ? ExternalArtistRelation.AlbumArtist :
                    relation == "ContributingArtistIds" ? ExternalArtistRelation.ContributingArtist : ExternalArtistRelation.All;
                var key = $"{JellyfinItemIdComparer.IdentityKey(id)}:role:{role}";
                if (!cache.TryGetValue(key, out var children))
                {
                    children = await ReadExternalChildRowsAsync(parsed.provider!, relation == "AlbumIds" ? "album" : "artist", parsed.externalId!,
                        includeItemTypes, HttpContext.RequestAborted, id, role) ?? [];
                    cache[key] = children;
                }
                rows.AddRange(children);
                members.UnionWith(children.SelectMany(QueryIdentities));
            }
            if (requested[relation].Length > 0) groups[relation] = members;
        }

        var nativeIds = requested.ToDictionary(pair => pair.Key, pair => pair.Value
            .Where(id => !_localLibraryService.ParseExternalId(id).isExternal).ToArray());
        if (nativeIds.Values.Any(ids => ids.Length > 0))
        {
            var query = Request.Query.ToDictionary(pair => pair.Key, pair => pair.Value.ToString(), StringComparer.OrdinalIgnoreCase);
            foreach (var relation in relations)
            {
                query.Remove(relation);
                if (nativeIds[relation].Length > 0) query[relation] = string.Join(',', nativeIds[relation]);
            }
            query["StartIndex"] = "0";
            query["Limit"] = int.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var endpoint = userId == null ? "Items" : JellyfinItemRoutes.Items(userId);
            var (native, status) = await _proxyService.GetJsonAsync(endpoint, query, Request.Headers);
            using (native)
            {
                if (status == 200 && native != null && native.RootElement.TryGetProperty("Items", out var items))
                {
                    CaptureNativeQueryRows(native.RootElement);
                    rows.InsertRange(0, items.EnumerateArray().Select(item => item.Deserialize<Dictionary<string, object?>>() ?? []));
                }
            }
        }
        var selected = rows.Where(item => groups.All(group =>
            QueryIdentities(item).Any(group.Value.Contains) ||
            nativeIds[group.Key].Length > 0 && (!IsProviderQueryItem(item) || MatchesNativeRelation(item, group.Key, nativeIds[group.Key])))).ToList();
        // A song listed both by the album and by one of its artists is its place on the album.
        var onAlbum = selected.Where(_albumSongs.ContainsKey).SelectMany(QueryIdentities).ToHashSet(StringComparer.Ordinal);
        selected.RemoveAll(item => IsProviderQueryItem(item) && !_albumSongs.ContainsKey(item) && QueryIdentities(item).Any(onAlbum.Contains));
        // The listener's copies stand in last: until then a song is matched by the ids its service gives it.
        selected = await WithLibraryCopiesAsync(selected, HttpContext.RequestAborted);
        return await ShapeProviderQueryAsync(selected, "ParentIndexNumber,IndexNumber,SortName", nativeAlreadyFiltered: true,
            oneAlbum: requested["AlbumIds"].Length == 1 && nativeIds.Values.All(ids => ids.Length == 0));
    }

    private static bool MatchesNativeRelation(Dictionary<string, object?> item, string relation, string[] ids)
    {
        var root = JsonSerializer.SerializeToElement(item);
        bool Contains(string key) => root.TryGetProperty(key, out var artists) && artists.ValueKind == JsonValueKind.Array &&
            artists.EnumerateArray().Any(artist => artist.TryGetProperty("Id", out var id) && ids.Contains(id.GetString(), JellyfinItemIdComparer.Instance));
        return relation switch
        {
            "AlbumIds" => ids.Contains(JellyfinProviderQuery.Text(item, "AlbumId"), JellyfinItemIdComparer.Instance),
            "AlbumArtistIds" => Contains("AlbumArtists"),
            "ContributingArtistIds" => Contains("ArtistItems") && !Contains("AlbumArtists"),
            _ => Contains("ArtistItems") || Contains("AlbumArtists")
        };
    }

    private IEnumerable<Dictionary<string, object?>> ReconcileQueryRows(IEnumerable<Dictionary<string, object?>> rows)
    {
        var candidates = rows.ToList();
        var native = candidates.Where(item => !IsProviderQueryItem(item)).ToArray();
        var identities = native.SelectMany(QueryIdentities).ToHashSet(StringComparer.Ordinal);
        foreach (var item in native) yield return item;
        foreach (var item in candidates.Where(IsProviderQueryItem))
        {
            var keys = QueryIdentities(item).ToArray();
            if (keys.Any(identities.Contains)) continue;
            identities.UnionWith(keys);
            yield return item;
        }
    }

    private IEnumerable<string> QueryIdentities(Dictionary<string, object?> item)
    {
        var id = JellyfinProviderQuery.Text(item, "Id");
        yield return "id:" + JellyfinItemIdComparer.IdentityKey(id);
        if (_queryRecordings.TryGetValue(id, out var recording)) yield return $"recording:{recording:N}";
        if (!item.TryGetValue("ProviderIds", out var providerIds)) yield break;
        var ids = JsonSerializer.SerializeToElement(providerIds);
        if (ids.ValueKind != JsonValueKind.Object) yield break;
        var type = JellyfinProviderQuery.Text(item, "Type");
        foreach (var pair in ids.EnumerateObject())
            if (!string.IsNullOrWhiteSpace(pair.Value.ToString()) && NamesItem(type, pair.Name))
                yield return JellyfinItemIdComparer.MetadataKey(type, pair.Name, pair.Value.ToString());
    }

    // Only an identifier of the item itself makes two rows one. A song also carries its album's barcode and its album's
    // and artists' ids, and an album its artists', which every other song or album of theirs shares: read as the song's
    // own, they kept one song of an album's tracklist and dropped the rest.
    internal static bool NamesItem(string type, string key)
    {
        var name = new string(key.Where(char.IsAsciiLetterOrDigit).ToArray()).ToLowerInvariant();
        if (name.Length == 0 || name == "allstarrsource") return false;
        if (name.Contains("artist", StringComparison.Ordinal)) return type.Equals("MusicArtist", StringComparison.OrdinalIgnoreCase);
        return !type.Equals("Audio", StringComparison.OrdinalIgnoreCase) ||
               !(name is "upc" or "barcode" || name.Contains("album", StringComparison.Ordinal) || name.Contains("release", StringComparison.Ordinal));
    }

    private async Task<List<Dictionary<string, object?>>?> ReadExternalChildRowsAsync(string provider, string type,
        string externalId, string? includeItemTypes, CancellationToken cancellationToken,
        string? selectedArtistId = null, ExternalArtistRelation artistRelation = ExternalArtistRelation.All)
    {
        if (type == "artist" && externalId.StartsWith("curator-", StringComparison.OrdinalIgnoreCase))
            return artistRelation == ExternalArtistRelation.ContributingArtist ? [] : await ReadCuratorQueryRowsAsync(externalId);
        var types = ParseItemTypes(includeItemTypes);
        var unspecified = types == null || types.Length == 0;
        var includeTracks = types?.Contains("Audio", StringComparer.OrdinalIgnoreCase) == true;
        if (type == "album")
        {
            if (!unspecified && !includeTracks) return [];
            using var slow = ServiceAlbumReads.Watch(_logger, "album songs", provider);
            var album = await GetProviderAlbumAsync(provider, externalId, cancellationToken);
            if (album == null) return null;
            var excludedArtists = JellyfinProviderQuery.Values(Request.Query["ExcludeArtistIds"].ToString());
            if (album.ArtistId != null && excludedArtists.Contains(album.ArtistId, JellyfinItemIdComparer.Instance)) return [];
            var requestedAlbumId = selectedArtistId ?? $"ext-{provider}-album-{externalId}";
            var albumName = !string.IsNullOrWhiteSpace(album.Title)
                ? (ExternalTrackPresentation.Name(album.Title, ExternalTrackPresentation.Preferences(HttpContext)) ?? album.Title)
                : null;
            var rows = new List<Dictionary<string, object?>>();
            var songs = album.Songs;
            for (var index = 0; index < songs.Count; index++)
            {
                var song = songs[index];
                var trackNumber = song.Track is > 0 ? song.Track.Value : (index + 1);
                var discNumber = song.DiscNumber is > 0 ? song.DiscNumber.Value : 1;
                var row = QuerySong(song);
                row["AlbumId"] = requestedAlbumId;
                if (!string.IsNullOrWhiteSpace(albumName))
                    row["Album"] = albumName;
                row["ParentId"] = requestedAlbumId;
                row["IndexNumber"] = trackNumber;
                row["ParentIndexNumber"] = discNumber;
                row["SortName"] = JellyfinSortName.Song(discNumber, trackNumber, JellyfinProviderQuery.Text(row, "Name"));
                if (!row.ContainsKey("AlbumPrimaryImageTag") || row["AlbumPrimaryImageTag"] == null)
                    row["AlbumPrimaryImageTag"] = JellyfinItemArtwork.AlbumImageTag(requestedAlbumId, false);
                _albumSongs[row] = song;
                _albumPlaces[row] = (discNumber, trackNumber);
                rows.Add(row);
            }
            return rows;
        }
        if (type != "artist") return [];
        var includeAlbums = unspecified || types!.Contains("MusicAlbum", StringComparer.OrdinalIgnoreCase);
        if (!includeTracks && !includeAlbums) return [];
        selectedArtistId ??= $"ext-{provider}-artist-{externalId}";
        var key = JellyfinItemIdComparer.ExternalResourceKey(provider, "artist", externalId);
        if (!_artistQueryData.TryGetValue(key, out var data))
        {
            var contributes = artistRelation == ExternalArtistRelation.ContributingArtist ||
                JellyfinProviderQuery.Values(Request.Query["ContributingArtistIds"].ToString())
                    .Contains(selectedArtistId, JellyfinItemIdComparer.Instance);
            var tracksTask = includeTracks || contributes
                ? GetProviderArtistTracksAsync(provider, externalId, cancellationToken) : Task.FromResult(new List<Song>());
            var artistTask = includeAlbums ? GetProviderArtistAsync(provider, externalId, cancellationToken) : Task.FromResult<Artist?>(null);
            // An artist's own album list also shows the same artist's albums from other services; guest appearances don't.
            var albumsTask = GetProviderArtistAlbumsAsync(provider, externalId, cancellationToken,
                includeAlbums && artistRelation != ExternalArtistRelation.ContributingArtist ? artistTask : null);
            await Task.WhenAll(tracksTask, albumsTask, artistTask);
            var allTracks = await tracksTask;
            var allAlbums = (await albumsTask).ToList();
            if (contributes)
            {
                var known = allAlbums.Select(album => album.Id).ToHashSet(JellyfinItemIdComparer.Instance);
                var lookups = allTracks.Select(track => track.AlbumId)
                    .Where(id => !string.IsNullOrWhiteSpace(id) && !known.Contains(id))
                    .Distinct(JellyfinItemIdComparer.Instance)
                    .Select(id => _localLibraryService.ParseExternalId(id!))
                    .Where(parsed => parsed.isExternal && parsed.type == "album" &&
                        string.Equals(JellyfinItemIdComparer.NormalizeProvider(parsed.provider!),
                            JellyfinItemIdComparer.NormalizeProvider(provider), StringComparison.Ordinal))
                    .Take(200)
                    .Select(parsed => GetProviderAlbumAsync(provider, parsed.externalId!, cancellationToken));
                allAlbums.AddRange((await Task.WhenAll(lookups)).OfType<Album>());
            }
            if (await artistTask is { } named)
                allAlbums = allAlbums.Select(album => StreamingArtistCatalog.FiledUnder(album, named.Id, named.Name)).ToList();
            data = new(allTracks, allAlbums, await artistTask);
            _artistQueryData[key] = data;
        }
        var tracks = data.Tracks.ToList();
        var albums = data.Albums.ToList();
        var artist = data.Artist;
        bool IsPrimaryAlbum(Album album) => !string.IsNullOrWhiteSpace(album.ArtistId)
            ? JellyfinItemIdComparer.Instance.Equals(album.ArtistId, selectedArtistId)
            : artist != null && string.Equals(album.Artist, artist.Name, StringComparison.OrdinalIgnoreCase);
        if (includeTracks)
        {
            tracks.AddRange(albums.SelectMany(album => album.Songs.Where(track => IsPrimaryAlbum(album) ||
                JellyfinItemIdComparer.Instance.Equals(track.ArtistId, selectedArtistId) ||
                track.ArtistIds.Contains(selectedArtistId, JellyfinItemIdComparer.Instance))));
            var excludedArtists = JellyfinProviderQuery.Values(Request.Query["ExcludeArtistIds"].ToString());
            var excludedAlbums = albums.Where(album => album.ArtistId != null && excludedArtists.Contains(album.ArtistId, JellyfinItemIdComparer.Instance))
                .Select(album => album.Id).ToHashSet(JellyfinItemIdComparer.Instance);
            tracks = tracks.Where(track => track.AlbumId == null || !excludedAlbums.Contains(track.AlbumId)).ToList();
        }
        if (artistRelation != ExternalArtistRelation.All)
        {
            albums = albums.Where(album => (!string.IsNullOrWhiteSpace(album.ArtistId) || artist != null && !string.IsNullOrWhiteSpace(album.Artist)) &&
                IsPrimaryAlbum(album) == (artistRelation == ExternalArtistRelation.AlbumArtist)).ToList();
            var albumIds = albums.Select(album => album.Id).ToHashSet(JellyfinItemIdComparer.Instance);
            tracks = tracks.Where(track => track.AlbumId != null && albumIds.Contains(track.AlbumId)).ToList();
        }
        var result = new List<Dictionary<string, object?>>();
        foreach (var album in includeAlbums ? albums : [])
        {
            if (!album.IsLocal && artist != null && artistRelation != ExternalArtistRelation.ContributingArtist)
            {
                if (string.IsNullOrEmpty(album.Artist)) album.Artist = artist.Name;
                if (string.IsNullOrEmpty(album.ArtistId)) album.ArtistId = artist.Id;
            }
            var item = _responseBuilder.ConvertAlbumForQuery(album);
            result.Add(item);
        }
        result.AddRange((includeTracks ? tracks : []).Select(QuerySong));
        return result;
    }
}
