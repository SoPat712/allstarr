using System.Globalization;
using System.Text.Json;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using allstarr.Services.Jellyfin;
using allstarr.Services.Local;
using static allstarr.Core.ClientApiV2.V2TrackReader;

namespace allstarr.Core.ClientApiV2;

/// <summary>
/// One artist as a single page across the library, read on every visit, and the services, gathered once and kept in
/// <see cref="ArtistServicePages"/> so a page never waits long for them.
/// </summary>
public sealed partial class V2ArtistEndpoints
{
    private const int ReleaseLimit = 100, AppearsOnLimit = 50, SimilarLimit = 12, LibraryAlbumLimit = 200;

    private sealed record LibrarySide(string Id, string Name, V2Artwork? Artwork, IReadOnlyList<string> Genres, string? Overview, Guid? MusicBrainz);

    /// <param name="service">The service artist asked for, when the id names one.</param>
    /// <param name="libraryId">The library artist: the one asked for, or the one the service artist is proven to be.</param>
    /// <param name="provenBy">Why the service artist asked for is that library artist.</param>
    private async Task<V2ArtistPage?> PageAsync(HttpContext http, ProtocolExecutionContext execution, string source, Artist? service,
        string? libraryId, string? provenBy)
    {
        var library = libraryId == null ? null : await LibrarySideAsync(http, execution, libraryId);
        if (library == null && service == null) return null;
        var name = library?.Name ?? service!.Name;
        var requested = LocalLibraryService.ParseExternalResource(source);
        var links = new List<ArtistServiceLink>();
        if (service != null) links.Add(new(requested.provider!, requested.externalId!, library == null ? "id" : provenBy ?? "songs"));
        var due = library != null;
        // Asked before the links are read, so a comparison that ends in between counts as still going, not as having found nothing.
        var comparing = library != null && await IsComparingAsync(execution, library.Name);
        if (library != null && libraryArtists != null)
        {
            (var tied, due) = await libraryArtists.ServiceArtistsAsync(execution, library.Name, library.MusicBrainz, providers);
            foreach (var link in tied)
                if (!links.Any(known => ServiceCatalog.Same(known.Provider, known.ArtistId, link.Provider, link.ArtistId))) links.Add(link);
        }

        if (service != null && library != null && provenBy == "musicbrainz")
            await NoteServiceArtistAsync(execution, library.Name, service, requested.provider, requested.externalId);

        // The library's side and the services' side are read side by side.
        var servicesRead = servicePages == null
            ? Task.FromResult<(ArtistServiceCatalogue? Value, bool Complete)>((null, true))
            : servicePages.ReadAsync(execution, name, links, discover: library == null);
        var followingRead = releases.IsFollowingAsync(execution, library?.Id ?? source);
        Task<JsonDocument?>? ownedRead = null, appearsRead = null, songsRead = null;
        if (library != null)
        {
            Dictionary<string, string> Albums(string by, int limit) => new()
            {
                [by] = library.Id,
                ["includeItemTypes"] = "MusicAlbum",
                ["recursive"] = "true",
                ["fields"] = "ChildCount",
                ["sortBy"] = "ProductionYear,SortName",
                ["sortOrder"] = "Descending,Ascending",
                ["limit"] = limit.ToString(CultureInfo.InvariantCulture)
            };
            ownedRead = albums.LibraryAsync(http, execution, Albums("albumArtistIds", LibraryAlbumLimit));
            appearsRead = albums.LibraryAsync(http, execution, Albums("contributingArtistIds", AppearsOnLimit));
            songsRead = albums.LibraryAsync(http, execution, new()
            {
                ["artistIds"] = library.Id,
                ["includeItemTypes"] = "Audio",
                ["recursive"] = "true",
                ["sortBy"] = "PlayCount,SortName",
                ["sortOrder"] = "Descending,Ascending",
                ["limit"] = TrackLimit.ToString(CultureInfo.InvariantCulture)
            });
            if ((links.Count == 0 || due) && artistLinks != null && !execution.IsReadOnly && execution.Actor?.EffectiveUserId is { } owner)
                // Songs are matched in the background, so a later visit can show what the services have.
                try { await artistLinks.RequestAsync(owner, library.Name, execution.CancellationToken); }
                catch (Exception error) when (error is not OperationCanceledException || !execution.CancellationToken.IsCancellationRequested) { }
            // Without a single service the page isn't the whole artist until the comparison is through.
            comparing = links.Count == 0 && (comparing || await IsComparingAsync(execution, library.Name));
        }
        using var ownedDocument = ownedRead == null ? null : await ownedRead;
        using var appearsDocument = appearsRead == null ? null : await appearsRead;
        using var songsDocument = songsRead == null ? null : await songsRead;
        var (catalogue, answered) = await servicesRead;
        var following = await followingRead;

        var merging = RequestTiming.Current?.Stage("merge");
        var shown = catalogue?.Links ?? links;
        // The artist's own names: a service can spell the same act another way.
        var names = new[] { name }.Concat(shown.Select(link => catalogue?.Artists.GetValueOrDefault(link)?.Name).OfType<string>())
            .Select(FuzzyMatcher.NormalizeForMatching).Where(key => key.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        bool Leads(Album album) => album.ReleaseType?.Trim().ToLowerInvariant() is not ("compilation" or "compile" or "appearance" or "feature") &&
            (string.IsNullOrWhiteSpace(album.Artist) || names.Any(key => MusicCatalogMerge.LeadArtistMatches(album.Artist, key)));
        var serviceAlbums = (catalogue?.Albums ?? []).Where(album => V2Ids.IsValidSource(album.Id, V2IdKind.Album)).ToLookup(Leads);
        var summaries = new Dictionary<string, V2AlbumSummary>(StringComparer.Ordinal);
        var owned = LibraryAlbumModels(ownedDocument, name, summaries);
        var ownedIds = owned.Select(album => album.Id).ToHashSet(StringComparer.Ordinal);
        var guest = LibraryAlbumModels(appearsDocument, null, summaries).Where(album => !ownedIds.Contains(album.Id)).ToArray();
        // A release the artist leads is filed under the page's name, so the library's copy and each service's are one row.
        var led = Releases(owned.Concat(serviceAlbums[true].Select(album =>
        {
            var copy = album.Copy();
            copy.Artist = name;
            return copy;
        })), summaries);
        var ledIds = led.Select(album => album.Id).ToHashSet(StringComparer.Ordinal);
        var appearsOn = Releases(guest.Concat(serviceAlbums[false]), summaries).Where(album => !ledIds.Contains(album.Id)).Take(AppearsOnLimit).ToArray();

        var serviceSongs = (catalogue?.Songs ?? []).Where(song => execution.Policy?.Includes(song) != false).ToArray();
        var songIds = library == null ? serviceSongs.Select(song => song.Id) : TopSongIds(songsDocument, serviceSongs, names);
        var topIds = songIds.Distinct(StringComparer.Ordinal).Take(TrackLimit).ToArray();
        merging?.Dispose();
        var topSongs = (await tracks.ReadAsync(http, execution, topIds, false))
            .Tracks.DistinctBy(track => track.Id).ToArray();

        string ServiceId(ArtistServiceLink link) => catalogue?.Artists.GetValueOrDefault(link)?.Id is { Length: > 0 } id &&
            V2Ids.IsValidSource(id, V2IdKind.Artist) && V2Ids.IsExternal(id) ? id : $"ext-{link.Provider}-artist-{link.ArtistId}";
        var services = shown.Where(link => V2Ids.IsValidSource(ServiceId(link), V2IdKind.Artist)).Select(link => new V2ArtistService(
            V2Ids.Artist(ServiceId(link)), catalogue?.Artists.GetValueOrDefault(link)?.Name ?? name,
            libraryArtists?.ServiceProvider(V2Ids.Artist(ServiceId(link)), V2IdKind.Artist), link.By)).DistinctBy(item => item.Id).ToArray();
        // The library's photo first, then a service's photo of the artist.
        var photo = shown.Where(link => !string.IsNullOrWhiteSpace(catalogue?.Artists.GetValueOrDefault(link)?.ImageUrl)).Select(ServiceId)
            .FirstOrDefault(id => V2Ids.IsValidSource(id, V2IdKind.Artist)) ?? (service != null ? source : null);
        var artwork = library?.Artwork ?? (photo == null ? null : V2ArtworkUrls.For(photo, JellyfinItemArtwork.PrimaryImageTag(photo, false)));
        var found = shown.Select(link => catalogue?.Artists.GetValueOrDefault(link)).OfType<Artist>().ToArray();
        if (service != null && found.Length == 0) found = [service];
        var genres = library?.Genres is { Count: > 0 } own ? own : found.Select(artist => artist.Genres).FirstOrDefault(list => list.Count > 0) ?? [];
        var canonical = V2Ids.Artist(library?.Id ?? source);
        var artist = new V2ArtistSummary(canonical, name, library == null, artwork, genres, following)
        { Provider = library == null ? libraryArtists?.ServiceProvider(canonical, V2IdKind.Artist) : null };
        var pageIds = new[] { canonical }.Concat(services.Select(item => item.Id)).Distinct(StringComparer.Ordinal).ToArray();
        var similar = (catalogue?.Similar ?? []).Where(other => !string.IsNullOrWhiteSpace(other.Name) && V2Ids.ArtistRef(other.Id) is { } id &&
                !pageIds.Contains(id) && !names.Contains(FuzzyMatcher.NormalizeForMatching(other.Name)))
            .Select(other => new V2ArtistCard(V2Ids.Artist(other.Id), other.Name, true,
                V2ArtworkUrls.For(other.Id, JellyfinItemArtwork.PrimaryImageTag(other.Id, false)))
            { Provider = libraryArtists?.ServiceProvider(V2Ids.Artist(other.Id), V2IdKind.Artist) })
            .DistinctBy(card => card.Id).Take(SimilarLimit).ToArray();
        IReadOnlyList<V2AlbumSummary> Of(string type) => led.Where(album => album.Type == type).Take(ReleaseLimit).ToArray();
        return new(artist, pageIds, services, topSongs, Of("album"), Of("ep"), Of("single"), appearsOn, similar, answered && !comparing)
        {
            Bio = new[] { library?.Overview }.Concat(found.Select(item => item.Biography))
                .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text))?.Trim()
        };
    }

    private async Task<bool> IsComparingAsync(ProtocolExecutionContext execution, string name)
    {
        if (artistLinks == null || execution.Actor?.EffectiveUserId is not { } owner) return false;
        try { return await artistLinks.IsCheckingOrQueuedAsync(owner, name, execution.CancellationToken); }
        catch (Exception error) when (error is not OperationCanceledException || !execution.CancellationToken.IsCancellationRequested) { return false; }
    }

    // The library's most played songs, then the services' that it doesn't have, by any of the artist's names.
    private static List<string> TopSongIds(JsonDocument? librarySongs, Song[] serviceSongs, string[] names)
    {
        var ids = new List<string>();
        var titles = new List<string>();
        foreach (var item in V2AlbumEndpoints.Items(librarySongs))
            if (String(item, "Id") is { } id)
            {
                ids.Add(id);
                titles.Add(String(item, "Name") ?? "");
            }
        foreach (var name in names)
        {
            var added = MusicTopSongs.Extend(name, titles, serviceSongs, TrackLimit - ids.Count);
            ids.AddRange(added.Select(song => song.Id));
            titles.AddRange(added.Select(song => song.Title));
        }
        return ids;
    }

    // Notes that a service artist with the library artist's MusicBrainz id answers to its name, which is how the page finds it again when
    // it is opened by the library artist's id. Noting it links nothing.
    private async Task NoteServiceArtistAsync(ProtocolExecutionContext execution, string libraryName, Artist service, string? provider, string? externalId)
    {
        if (artistLinks == null || execution.IsReadOnly || execution.Actor?.EffectiveUserId is not { } listener) return;
        try
        {
            await artistLinks.RecordCandidatesAsync(listener, [libraryName], [new Artist
            {
                Name = service.Name,
                ExternalProvider = provider,
                ExternalId = externalId,
                Genres = service.Genres,
                AlbumCount = service.AlbumCount
            }], execution.CancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException || !execution.CancellationToken.IsCancellationRequested) { }
    }

    private async Task<LibrarySide?> LibrarySideAsync(HttpContext http, ProtocolExecutionContext execution, string id)
    {
        using var document = await albums.LibraryAsync(http, execution, new() { ["ids"] = id, ["fields"] = "Overview,ProviderIds,Genres" });
        var item = V2AlbumEndpoints.Items(document).FirstOrDefault(entry => String(entry, "Type") == "MusicArtist");
        if (item.ValueKind != JsonValueKind.Object || String(item, "Name") is not { Length: > 0 } name) return null;
        return new(id, name, V2ArtworkUrls.For(id, item.TryGetProperty("ImageTags", out var tags) ? String(tags, "Primary") : null),
            Genres(item), String(item, "Overview"), MusicBrainz(item));
    }

    // The media server's albums in the shape releases are compared in, with the summary each one is shown as.
    private static List<Album> LibraryAlbumModels(JsonDocument? document, string? artist, Dictionary<string, V2AlbumSummary> summaries)
    {
        var models = new List<Album>();
        var shown = V2AlbumEndpoints.LibraryAlbums(document).Where(album => album.LibraryId != null).DistinctBy(album => album.LibraryId)
            .ToDictionary(album => album.LibraryId!, StringComparer.Ordinal);
        foreach (var item in V2AlbumEndpoints.Items(document))
        {
            if (String(item, "Id") is not { } id || !shown.TryGetValue(id, out var summary) || summaries.ContainsKey(id)) continue;
            summaries[id] = summary;
            models.Add(new()
            {
                Id = id,
                Title = summary.Title,
                Artist = artist ?? summary.Artists.FirstOrDefault()?.Name ?? String(item, "AlbumArtist") ?? "",
                Year = summary.Year,
                SongCount = Int(item, "ChildCount") is > 0 and var count ? count : (int?)null,
                IsLocal = true
            });
        }
        return models;
    }

    // One row per release, the library's copy first, newest first; each says what kind of release it is.
    private List<V2AlbumSummary> Releases(IEnumerable<Album> found, Dictionary<string, V2AlbumSummary> summaries)
    {
        var all = found.ToArray();
        // A library album takes its kind from a service's copy of it, which says so; the library does not.
        var kinds = all.Where(album => !album.IsLocal && !string.IsNullOrWhiteSpace(album.ReleaseType))
            .ToLookup(MusicAlbumReleases.RepeatKey, StringComparer.Ordinal);
        return MusicAlbumReleases.WithoutServiceRepeats(MusicAlbumReleases.Collapse(all))
            .OrderBy(album => album.Year == null).ThenByDescending(album => album.Year)
            .Select(album =>
            {
                // A library album whose kind no service states stays an album, as the media server lists it: its song count
                // says only how much of it the library holds.
                var copies = album.ReleaseType == null ? kinds[MusicAlbumReleases.RepeatKey(album)].ToArray() : [];
                var type = Kind(album.ReleaseType ?? (copies.FirstOrDefault(copy => MusicAlbumReleases.FamilyKey(copy) == MusicAlbumReleases.FamilyKey(album)) ??
                    copies.FirstOrDefault(copy => MusicAlbumReleases.StandsFor(album, copy)))?.ReleaseType, album.IsLocal ? null : album.SongCount);
                return album.IsLocal && summaries.TryGetValue(album.Id, out var summary)
                    ? summary with { Type = type }
                    : V2AlbumEndpoints.Summary(album.Id, album) with { Type = type, Provider = libraryArtists?.ServiceProvider(V2Ids.Album(album.Id), V2IdKind.Album) };
            }).DistinctBy(album => album.Id).ToList();
    }

    // A service's own word first; otherwise, for a service release, up to three songs is a single and up to six an EP.
    private static string Kind(string? releaseType, int? songs) => releaseType?.Trim().ToLowerInvariant() switch
    {
        "single" => "single",
        "ep" => "ep",
        { Length: > 0 } => "album",
        _ => songs switch { >= 1 and <= 3 => "single", >= 4 and <= 6 => "ep", _ => "album" }
    };
}
