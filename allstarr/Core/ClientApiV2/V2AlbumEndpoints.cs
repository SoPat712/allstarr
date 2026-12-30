using System.Text.Json;
using allstarr.Core.ClientApi;
using allstarr.Core.Music;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Services.Jellyfin;
using allstarr.Services.Local;
using Microsoft.AspNetCore.WebUtilities;
using static allstarr.Core.ClientApiV2.V2TrackReader;

namespace allstarr.Core.ClientApiV2;

/// <summary>Native album reads shared by the standalone route and batch dispatcher.</summary>
public sealed class V2AlbumEndpoints(V2TrackReader tracks, IProtocolProviderGateway providers, JellyfinProxyService jellyfin,
    SimilarAlbumsReader similar, ILibraryItemAccess libraryAccess, V2LibraryAlbums? libraryAlbums = null)
{
    private static readonly IReadOnlySet<string> Includes = new HashSet<string>(StringComparer.Ordinal) { "tracks" };
    private static readonly IReadOnlySet<string> Views = new HashSet<string>(StringComparer.Ordinal) { "more-by-artist" };

    public async Task<V2Result> SimilarAsync(HttpContext http, ProtocolExecutionContext execution, string id, int limit)
    {
        if (limit is < 1 or > 24 || !V2Ids.TryDecode(id, V2IdKind.Album, out var decoded)) return new(400, null);
        return await V2TrackResources.ReadAsync<V2SimilarAlbumsResponse>(async () =>
        {
            var result = await similar.ReadAsync(http, execution, decoded.Source!, limit);
            return new(V2Ids.Album(decoded.Source!), result.BasedOn, result.Albums.Select(album => new V2SimilarAlbum(
                V2Ids.Album(album.Id), album.Title,
                [new(V2Ids.ArtistRef(album.ArtistId), album.Artist)],
                album.Year, album.IsExternal, SimilarArtwork(album), album.SongCount, album.Source,
                album.Provider == null ? null : new(album.Provider.Id, album.Provider.Name, album.Provider.IconUrl, album.Provider.GlyphUrl))).ToArray());
        });
    }

    private static V2Artwork? SimilarArtwork(ClientSimilarAlbum album)
    {
        var queryStart = album.CoverUrl?.IndexOf('?') ?? -1;
        return V2ArtworkUrls.For(album.Id, queryStart < 0 ? null : QueryHelpers.ParseQuery(album.CoverUrl![queryStart..])["tag"].ToString());
    }

    public async Task<V2Result> GetAsync(HttpContext http, ProtocolExecutionContext execution, string id, string? include, string? views)
    {
        if (!V2Query.TryNames(include, Includes, out var included) || !V2Query.TryNames(views, Views, out var requested)) return new(400, null);
        if (!V2Ids.TryDecode(id, V2IdKind.Album, out var decoded)) return new(404, null);
        var source = decoded.Source!;
        var parsed = LocalLibraryService.ParseExternalResource(source);
        V2AlbumSummary? album;
        IReadOnlyList<string> songIds = [];
        Album? service = null;
        using var slow = ServiceAlbumReads.Watch(http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger<V2AlbumEndpoints>(),
            "album read", parsed.isExternal ? parsed.provider! : "library");
        if (parsed.isExternal)
        {
            var metadata = await providers.GetStoredAlbumAsync(execution, parsed.provider!, parsed.externalId!);
            // A search or an artist page stores an album's line without its songs; those come with the album itself, as do
            // the rest of a list the service cut short. A source that is cooling down, failing or slow gives way quickly.
            if (metadata == null || included.Contains("tracks") && (metadata.Songs.Count == 0 || ServiceAlbumReads.IsPartial(metadata)))
                metadata = await ServiceAlbumReads.ReadAsync(providers, execution, parsed.provider!, parsed.externalId!, () => Task.FromResult<Album?>(null)) ?? metadata;
            if (metadata == null) return new(404, null);
            album = Summary(source, metadata);
            service = metadata;
        }
        else
        {
            if (await LibraryAlbumAsync(http, execution, source, included.Contains("tracks")) is not { } own) return new(404, null);
            album = own.Album;
            if (included.Contains("tracks")) songIds = own.SongIds;
        }
        var response = new V2AlbumResponse(album);
        V2TracksResponse? read = null;
        if (included.Contains("tracks"))
        {
            read = service != null ? await ReadSongsAsync(tracks, http, execution, service) : await tracks.ReadAsync(http, execution, songIds, false);
            if (service != null) read = read with { Tracks = Placed(read.Tracks, service) };
            response = response with { Tracks = read.Tracks, Missing = read.Missing };
        }
        response = await TwinsAsync(http, execution, response, service, read, album, source, parsed);
        if (requested.Contains("more-by-artist"))
        {
            IReadOnlyList<V2AlbumSummary> more = [];
            if (V2Ids.TryDecode(album.Artists.FirstOrDefault(artist => artist.Id != null)?.Id, V2IdKind.Artist, out var artist))
            {
                var related = LocalLibraryService.ParseExternalResource(artist.Source!);
                more = related.isExternal
                    ? (await providers.GetArtistAlbumsAsync(execution, related.provider!, related.externalId!, 20))
                        .Where(item => V2Ids.IsValidSource(item.Id, V2IdKind.Album)).Select(item => Summary(item.Id, item)).ToArray()
                    : await LibraryAlbumsAsync(http, execution, new() { ["albumArtistIds"] = artist.Source!, ["recursive"] = "true" });
            }
            response = response with { Views = new(more.Where(item => item.Id != album.Id).DistinctBy(item => item.Id).Take(20).ToArray()) };
        }
        return new(200, response);
    }

    // A song is stored as it was last read, often from a search or a single, without its place on this album and
    // sometimes without its length. The album says both.
    private static IReadOnlyList<V2Track> Placed(IReadOnlyList<V2Track> tracks, Album album)
    {
        var listed = new Dictionary<string, Song>(StringComparer.Ordinal);
        foreach (var song in album.Songs) listed.TryAdd(song.Id, song);
        return [.. tracks.Select(track => track.Aliases.Prepend(track.Id).Select(id => listed.GetValueOrDefault(id)).FirstOrDefault(song => song != null) is not { } song
            ? track : track with
            {
                Disc = song.DiscNumber is > 0 && (track.IsExternal || track.Disc == null) ? song.DiscNumber : track.Disc,
                Track = song.Track is > 0 && (track.IsExternal || track.Track == null) ? song.Track : track.Track,
                DurationMs = track.DurationMs ?? LengthMs(song)
            })];
    }

    /// <summary>
    /// A library album this listener may open, with its song ids (the first of them, unless every song is asked for);
    /// null when there is none.
    /// </summary>
    internal async Task<(V2AlbumSummary Album, IReadOnlyList<string> SongIds)?> LibraryAlbumAsync(HttpContext http, ProtocolExecutionContext execution,
        string source, bool everySong = false)
    {
        // The media server answers an id it cannot read with its first albums, so only the album asked for counts.
        if ((await LibraryAlbumsAsync(http, execution, new() { ["ids"] = source }))
            .FirstOrDefault(item => SameItem(V2Ids.LibrarySource(item.Id, V2IdKind.Album), source)) is not { } album) return null;
        // The media server reads an album of any library by id, so the album counts only when the listener may read
        // its songs: an album of a library closed to them answers as missing.
        var ids = new List<string>();
        for (var offset = 0; ; offset += 1000)
        {
            using var document = await LibraryAsync(http, execution, new()
            {
                ["parentId"] = source,
                ["includeItemTypes"] = "Audio",
                ["recursive"] = "true",
                ["sortBy"] = "ParentIndexNumber,IndexNumber",
                ["sortOrder"] = "Ascending",
                ["limit"] = "1000",
                ["startIndex"] = offset.ToString(System.Globalization.CultureInfo.InvariantCulture)
            });
            var page = Items(document).Select(item => String(item, "Id")).OfType<string>().ToArray();
            ids.AddRange(page);
            if (page.Length < 1000 || !everySong) break;
        }
        return (await libraryAccess.ReadableSongsAsync(execution, ids)).Count == 0 ? null : (album, ids);
    }

    // The listener's own album this one is, or could be, and the album's other releases. Its songs are read only when
    // the library has an album of this name, so the answer is the same with and without include=tracks.
    private async Task<V2AlbumResponse> TwinsAsync(HttpContext http, ProtocolExecutionContext execution, V2AlbumResponse response,
        Album? service, V2TracksResponse? read, V2AlbumSummary album, string source, (bool isExternal, string? provider, string? type, string? externalId) parsed)
    {
        using var merging = RequestTiming.Current?.Stage("library");
        if (service is { } stored && libraryAlbums != null)
        {
            var (library, couldBe) = await libraryAlbums.IdentifyAsync(http, execution, this, stored, async () =>
            {
                if (read != null) return (stored, read.Tracks);
                var full = stored.Songs.Count > 0 && !ServiceAlbumReads.IsPartial(stored) ? stored
                    : await ServiceAlbumReads.ReadAsync(providers, execution, parsed.provider!, parsed.externalId!, () => Task.FromResult<Album?>(null)) ?? stored;
                service = full;
                return (full, (await ReadSongsAsync(tracks, http, execution, full)).Tracks);
            });
            response = response with { LibraryAlbum = library, CouldBe = couldBe };
            if (library == null)
            {
                var (versions, pending) = await libraryAlbums.ServiceVersionsAsync(execution, source, service ?? stored);
                response = response with { Versions = versions, VersionsPending = pending ? true : null };
            }
            // The album's other releases are its library album's: the library album and each service's release of it.
            if (library?.LibraryId is { } libraryId && await OwnedAlbumAsync(http, execution, libraryId) is { } owned)
                response = response with
                {
                    Versions = await VersionsAsync(http, execution, owned,
                        (await libraryAlbums.TwinAsync(http, execution, this, tracks, libraryId, owned, (source, service ?? stored))).Versions, album.Id)
                };
        }
        // A library album names the service album it is, so its missing songs can be streamed in their places. Its own
        // songs and tracks stay as the library gives them.
        else if (service == null && libraryAlbums != null)
        {
            var twin = await libraryAlbums.TwinAsync(http, execution, this, tracks, source, album);
            response = response with
            {
                ServiceAlbum = twin.Service,
                CouldBe = twin.CouldBe,
                MissingSongs = twin.MissingSongs,
                MissingSongsFrom = twin.MissingSongsFrom,
                Versions = await VersionsAsync(http, execution, album, twin.Versions, album.Id)
            };
        }
        return libraryAlbums?.NameServicesApart(response) ?? response;
    }

    // The media server not answering leaves a service album without its versions; it never fails the album read.
    private async Task<V2AlbumSummary?> OwnedAlbumAsync(HttpContext http, ProtocolExecutionContext execution, string libraryId)
    {
        try
        {
            return (await LibraryAlbumsAsync(http, execution, new() { ["ids"] = libraryId }))
                .FirstOrDefault(item => SameItem(V2Ids.LibrarySource(item.Id, V2IdKind.Album), libraryId));
        }
        catch (Exception error) when (error is JsonException || ServiceAlbumReads.IsTrouble(error, execution)) { return null; }
    }

    /// <summary>The library album first, then each service's release proven to be it, in the listener's search order.</summary>
    private static async Task<IReadOnlyList<V2AlbumTwinRef>> VersionsAsync(HttpContext http, ProtocolExecutionContext execution,
        V2AlbumSummary library, IReadOnlyList<V2AlbumTwinRef>? services, string current)
    {
        var brand = http.RequestServices.GetService<LibraryProviderResolver>() is { } resolver
            ? V2ProviderUrls.For(await resolver.ResolveAsync(http, execution)) : null;
        V2AlbumTwinRef first = new(library.Id, library.Title, library.Artwork)
        {
            Provider = brand == null ? new("jellyfin", "Jellyfin", null, null) : new(brand.Id, brand.Name, brand.IconUrl, brand.GlyphUrl),
            Artist = library.Artists.Count > 0 ? string.Join(", ", library.Artists.Select(artist => artist.Name)) : null,
            Year = library.Year,
            SongCount = library.SongCount,
            Available = true
        };
        return [.. (services ?? []).Prepend(first)
            .Select(version => version with { Current = version.Id == current, Available = version.Available ?? true })];
    }

    private static bool SameItem(string? left, string right) => left != null &&
        (Guid.TryParse(left, out var first) && Guid.TryParse(right, out var second) ? first == second : string.Equals(left, right, StringComparison.Ordinal));

    internal static string[] SongIds(ProtocolExecutionContext execution, Album album) =>
        album.Songs.Where(song => execution.Policy?.Includes(song) != false).Select(song => song.Id).ToArray();

    /// <summary>
    /// The songs of these service albums as this listener's tracks. The albums name them already, so a song nothing is
    /// stored for is read from its album: asking its service again takes longer than a page waits.
    /// </summary>
    internal static Task<V2TracksResponse> ReadSongsAsync(V2TrackReader tracks, HttpContext http, ProtocolExecutionContext execution, params IEnumerable<Album> albums)
    {
        var listed = new Dictionary<string, Song>(StringComparer.Ordinal);
        foreach (var song in albums.SelectMany(album => album.Songs)) listed.TryAdd(song.Id, song.Copy());
        return tracks.ReadAsync(http, execution, [.. albums.SelectMany(album => SongIds(execution, album)).Distinct(StringComparer.Ordinal)], false, listed);
    }

    // How many songs the album's page lists for this listener, as its media-server page does.
    internal static int Listed(ProtocolExecutionContext execution, Album album) =>
        ServiceAlbumReads.Places(album.Songs.Where(song => execution.Policy?.Includes(song) != false)).Count;

    // An album read with its songs counts them, so the count is what its page lists; one without counts as its service says.
    internal static V2AlbumSummary Summary(string source, Album album)
    {
        var artists = album.Artists.Where(artist => !string.IsNullOrWhiteSpace(artist.Name))
            .Select(artist => new V2Ref(V2Ids.ArtistRef(artist.Id), artist.Name)).ToArray();
        if (artists.Length == 0 && !string.IsNullOrWhiteSpace(album.Artist))
            artists = [new(V2Ids.ArtistRef(album.ArtistId), album.Artist)];
        return new(V2Ids.Album(source), album.Title, artists, album.Year, true,
            V2ArtworkUrls.ForServiceAlbum(source))
        {
            Explicit = album.IsExplicit,
            SongCount = album.Songs.Count > 0 || album.HiddenSongs > 0 ? ServiceAlbumReads.Places(album.Songs).Count : album.SongCount is > 0 ? album.SongCount : null
        };
    }

    internal async Task<IReadOnlyList<V2AlbumSummary>> LibraryAlbumsAsync(HttpContext http, ProtocolExecutionContext execution,
        Dictionary<string, string> query, int limit = 20)
    {
        query["includeItemTypes"] = "MusicAlbum";
        query.TryAdd("fields", "ChildCount");
        query["limit"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var document = await LibraryAsync(http, execution, query);
        return LibraryAlbums(document);
    }

    /// <summary>The media server albums in a listing, as album summaries.</summary>
    internal static IReadOnlyList<V2AlbumSummary> LibraryAlbums(JsonDocument? document) =>
        Items(document).Where(item => String(item, "Type") == "MusicAlbum" && String(item, "Id") is { } id && V2Ids.IsValidSource(id, V2IdKind.Album))
            .Select(item => new V2AlbumSummary(V2Ids.Album(String(item, "Id")!), String(item, "Name") ?? "", Refs(item, "AlbumArtists"),
                Int(item, "ProductionYear"), false, V2ArtworkUrls.For(String(item, "Id"), item.TryGetProperty("ImageTags", out var tags) ? String(tags, "Primary") : null))
            { SongCount = Int(item, "ChildCount") is > 0 and var songs ? songs : null }).ToArray();

    internal async Task<JsonDocument?> LibraryAsync(HttpContext http, ProtocolExecutionContext execution, Dictionary<string, string> query)
    {
        var (document, status) = await jellyfin.GetJsonAsync(JellyfinItemRoutes.Items(execution.VerifiedBackendPrincipalId),
            query, http.Request.Headers, execution.CancellationToken);
        if (status == 200) return document;
        document?.Dispose();
        if (status is 400 or 401 or 403 or 404) return null;
        throw new HttpRequestException("Library albums are unavailable.");
    }

    internal static IEnumerable<JsonElement> Items(JsonDocument? document) =>
        document?.RootElement.TryGetProperty("Items", out var items) == true && items.ValueKind == JsonValueKind.Array ? items.EnumerateArray() : [];
}
