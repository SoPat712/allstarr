using System.Text.Json;
using allstarr.Core.Caching;
using allstarr.Providers.Contracts;
using allstarr.Core.ClientApi;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Providers.MusicBrainz;
using allstarr.Services.Common;
using allstarr.Services.Local;
using static allstarr.Core.ClientApiV2.V2TrackReader;

namespace allstarr.Core.ClientApiV2;

/// <summary>
/// Says which library album a service album is, and the other way round. Albums join on their songs only
/// (<see cref="AlbumSongs.AreOne"/>): an artist can have two albums of one name, so one that only shares the artist and title
/// is offered as a question. A person's answer (<see cref="LibraryAlbumLinks"/>) goes before what the songs say.
/// </summary>
public sealed partial class V2LibraryAlbums(ListeningLibraries? libraries = null, MusicCatalogMerge? catalog = null,
    V2LibraryArtists? libraryArtists = null, IApplicationCache? cache = null, LibraryAlbumLinks? links = null,
    IMusicBrainzCatalogClient? musicBrainz = null)
{
    private const int Candidates = 20;
    private const int Offered = 5;

    internal V2Provider? ServiceProvider(string albumId) => libraryArtists?.ServiceProvider(albumId, V2IdKind.Album);

    private sealed record Candidate(Album Album, string? Tag)
    {
        /// <summary>Songs of the service album that are the listener's own songs on this album, by recording.</summary>
        public int Owned { get; set; }

        /// <summary>This album's songs found on the service album by title and length, and how many it has.</summary>
        public int Matched { get; set; }

        public int? Songs { get; set; }

        /// <summary>Whether its songs were read, so they could be compared.</summary>
        public bool Compared { get; set; }

        public bool Proven { get; set; }

        /// <summary>A person said it is the same album.</summary>
        public bool Fixed { get; init; }

        /// <summary>Each shared song: the row's id in the service album's track list, and the listener's own song.</summary>
        public Dictionary<string, string> Pairs { get; } = new(StringComparer.Ordinal);
    }

    internal async Task<(V2AlbumTwinRef? Library, IReadOnlyList<V2AlbumTwinRef>? CouldBe)> IdentifyAsync(HttpContext http,
        ProtocolExecutionContext execution, V2AlbumEndpoints albums, Album album, Func<Task<(Album Album, IReadOnlyList<V2Track> Tracks)>> songs)
    {
        // A service's "Hi, It's Me - EP" is the library's "Hi, It's Me".
        var title = FuzzyMatcher.AlbumNameForMatching(album.Title);
        var artistKey = FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.SplitCredits(album.Artist).FirstOrDefault() ??
            album.Artists.FirstOrDefault()?.Name ?? "");
        if (string.IsNullOrWhiteSpace(title) || artistKey.Length == 0) return (null, null);
        var owned = new List<Candidate>();
        var releases = new Dictionary<string, string?>(StringComparer.Ordinal);
        try
        {
            var narrowed = libraries == null ? null : await libraries.NarrowedAsync(execution, execution.CancellationToken);
            IReadOnlyList<string?> chosen = narrowed is { Count: > 0 } ? [.. narrowed] : [null];
            foreach (var library in chosen)
            {
                var query = new Dictionary<string, string>
                {
                    ["includeItemTypes"] = "MusicAlbum",
                    ["recursive"] = "true",
                    ["searchTerm"] = title,
                    ["fields"] = "ChildCount,ProviderIds",
                    ["limit"] = Candidates.ToString(System.Globalization.CultureInfo.InvariantCulture)
                };
                if (library != null) query["parentId"] = library;
                using var document = await albums.LibraryAsync(http, execution, query);
                foreach (var item in V2AlbumEndpoints.Items(document))
                {
                    if (String(item, "Type") != "MusicAlbum" || String(item, "Id") is not { } id || !V2Ids.IsValidSource(id, V2IdKind.Album) ||
                        owned.Any(known => known.Album.Id == id) ||
                        String(item, "Name") is not { Length: > 0 } name || !MusicCatalogMerge.IsSameAlbum(album.Title, name)) continue;
                    var artist = String(item, "AlbumArtist") ?? Refs(item, "AlbumArtists").FirstOrDefault()?.Name ?? "";
                    if (!MusicCatalogMerge.LeadArtistMatches(artist, artistKey)) continue;
                    releases[id] = AlbumMusicBrainzIds.Of(item)?.Release;
                    owned.Add(new(new Album
                    {
                        Id = id,
                        Title = name,
                        Artist = artist,
                        IsLocal = true,
                        Year = Int(item, "ProductionYear"),
                        SongCount = Int(item, "ChildCount") is > 0 and var count ? count : null
                    }, item.TryGetProperty("ImageTags", out var tags) && tags.ValueKind == JsonValueKind.Object ? String(tags, "Primary") : null));
                }
            }
            // One a person said is another album is out of the question; one they said is this album is read first.
            var answers = await AnswersAsync(execution, [.. owned.Select(item => item.Album.Id)], releases.GetValueOrDefault);
            bool? Said(Candidate item) => Answer(answers.GetValueOrDefault(item.Album.Id), album.Id)?.Same;
            owned = [.. owned.Where(item => Said(item) != false).Select(item => new Candidate(item.Album, item.Tag) { Fixed = Said(item) == true })
                .OrderByDescending(item => item.Fixed)];
            if (owned.Count == 0) return (null, null);

            // The listener's own songs among the service album's, by recording or ISRC, name their library album outright.
            var (full, tracks) = await songs();
            var cut = ServiceAlbumReads.IsPartial(full);
            var listed = Math.Max(full.SongCount ?? 0, V2AlbumEndpoints.Listed(execution, full));
            foreach (var group in tracks.Where(track => track.LibraryItemId != null && track.Album?.LibraryId != null)
                         .GroupBy(track => Key(track.Album!.LibraryId!), StringComparer.Ordinal))
                if (owned.FirstOrDefault(item => Key(item.Album.Id) == group.Key) is { } mine)
                {
                    mine.Owned = group.Count();
                    foreach (var track in group) mine.Pairs[track.Id] = track.LibraryItemId!;
                }
            // A song's id as the track list gives it.
            string Row(Song song) => tracks.FirstOrDefault(track => track.Id == song.Id || track.Aliases.Contains(song.Id, StringComparer.Ordinal))?.Id ??
                V2Ids.TrackSource(song.Id);
            // Otherwise the songs themselves are compared.
            foreach (var item in owned.Take(Offered))
            {
                var own = await LibrarySongsAsync(http, execution, albums, item.Album.Id);
                item.Songs = own.Count > 0 ? own.Count : item.Album.SongCount;
                item.Compared = own.Count > 0;
                foreach (var (song, found) in AlbumSongs.Shared(own, item.Album.Title, full.Songs, full.Title))
                {
                    if (song.Id != null) item.Pairs.TryAdd(Row(found), song.Id);
                    item.Matched++;
                }
                var shared = Math.Max(item.Matched, item.Pairs.Values.Distinct(StringComparer.Ordinal).Count());
                var unlisted = ServiceAlbumReads.Unlisted(full);
                item.Proven = item.Fixed || AlbumSongs.AreOne(shared, item.Owned, own.Count, listed);
                if (item.Proven || own.Count == 0) continue;
                // A list the service cut short can still leave a proof made before standing.
                item.Proven = (await BarcodedAsync(BarcodeKey(execution, item.Album.Id, releases[item.Album.Id]))).Contains(CatalogKey(album.Id)) ||
                    cut && AlbumSongs.AreOne(shared + unlisted, item.Owned + unlisted, own.Count, listed) &&
                    (await RememberedAsync(RememberedKey(execution, item.Album.Id))).Any(twin => twin.By != Fix && SameRelease(twin.AlbumId, album.Id));
            }
            // The songs an album shares are said whether or not they settle it, so their rows can be shown as the listener's.
            V2AlbumTwinRef Shape(Candidate item) => new(V2Ids.Album(item.Album.Id), item.Album.Title, V2ArtworkUrls.For(item.Album.Id, item.Tag))
            {
                Artist = ArtistName(item.Album.Artist),
                Year = item.Album.Year,
                SongCount = item.Songs ?? item.Album.SongCount,
                OwnedSongs = item.Pairs.Count > 0 ? item.Pairs.Count : null,
                OwnedTracks = item.Pairs.Count > 0 ? item.Pairs.Select(pair => new V2OwnedTrack(pair.Key, pair.Value)).ToArray() : null
            };
            var proven = owned.Where(item => item.Proven && (item.Fixed || !owned[0].Fixed)).ToArray();
            if (proven.Length == 1)
                return (Shape(proven[0]) with { By = proven[0].Fixed ? Fix : proven[0].Owned > 0 ? "songs" : "titles" }, null);
            // Several library albums fit, or only the name does: a person can tell them apart, so they are offered.
            var here = full.SongCount is > 0 ? full.SongCount : full.Songs.Count > 0 ? full.Songs.Count : null;
            return (null, owned.OrderByDescending(item => item.Proven).ThenByDescending(item => Math.Max(item.Owned, item.Matched)).Take(Offered)
                .Select(item => Shape(item) with { Reason = Reason(item, here, proven.Length > 1, full.Songs.Count > 0) }).ToArray());
        }
        // The library not answering leaves the album without a pointer; it never fails the album read.
        catch (Exception error) when (error is JsonException || ServiceAlbumReads.IsTrouble(error, execution)) { return (null, null); }
    }

    private V2AlbumTwinRef ShapeRelease(ProtocolExecutionContext execution, string id, Album item)
    {
        var summary = V2AlbumEndpoints.Summary(id, item);
        return new(summary.Id, summary.Title, summary.Artwork)
        {
            Provider = libraryArtists?.ServiceProvider(summary.Id, V2IdKind.Album),
            Artist = ArtistName(item),
            Year = summary.Year,
            SongCount = V2AlbumEndpoints.Listed(execution, item)
        };
    }

    /// <summary>
    /// What a person compares and answers for a library album. An answer that decides nothing by itself (its service is
    /// turned off, or another edition stands for it) is still listed, so it can be taken back.
    /// </summary>
    internal async Task<V2AlbumLinksResponse> LinksAsync(HttpContext http, ProtocolExecutionContext execution, V2AlbumEndpoints albums,
        V2TrackReader tracks, string albumId, V2AlbumSummary album, TimeSpan? wait = null, AlbumSearchReport? report = null)
    {
        var twin = await TwinAsync(http, execution, albums, tracks, albumId, album, wait: wait, report: report);
        var answers = (await AnswersAsync(execution, [albumId], _ => album.MusicBrainz?.Release)).GetValueOrDefault(albumId) ?? [];
        LibraryAlbumFix? Said(V2AlbumTwinRef item) => V2Ids.ServiceSource(item.Id, V2IdKind.Album) is { } id ? Answer(answers, id) : null;
        static string Scope(LibraryAlbumFix fix) => fix.Household ? "household" : "you";
        var shown = (twin.Versions ?? []).Select(item => item with { Available = null, Scope = Said(item) is { } fix ? Scope(fix) : null }).ToArray();
        var others = answers.Where(fix => !shown.Any(item => Said(item) == fix)).Select(fix => (Fix: fix, Id: ReleaseId(fix))).ToArray();
        var read = catalog == null || others.Length == 0 ? []
            : await catalog.ReadAlbumsAsync(execution, [.. others.Select(item => (item.Fix.ProviderId, item.Fix.AlbumId))]);
        // One its service can't give now goes by the library album's title.
        V2AlbumTwinRef Answered((LibraryAlbumFix Fix, string Id) item) =>
            (read.FirstOrDefault(found => SameRelease(found.Id, item.Id)) is { } found ? ShapeRelease(execution, item.Id, found)
                : Remembered(new(item.Id, album.Title, null, null, Fix))) with
            { By = Fix, Scope = Scope(item.Fix) };
        V2AlbumTwinRef[] same = [.. shown, .. others.Where(item => item.Fix.Same).Select(Answered)];
        V2AlbumTwinRef[] notSame = [.. others.Where(item => !item.Fix.Same).Select(Answered)];
        var named = NameServicesApart(new(album) { Versions = [.. same, .. notSame], CouldBe = [.. (twin.Open ?? []).Where(item => Said(item) == null)] });
        return new([.. named.Versions!.Take(same.Length)], [.. named.Versions!.Skip(same.Length)], named.CouldBe!);
    }

    private async Task<List<RememberedTwin>> RememberedAsync(string? key) =>
        key != null && cache is { IsEnabled: true } store ? await store.GetAsync<List<RememberedTwin>>(key) ?? [] : [];

    private async Task RememberAsync(string? key, List<RememberedTwin> stored, List<RememberedTwin> twins)
    {
        if (key != null && cache is { IsEnabled: true } store && !twins.SequenceEqual(stored)) await store.SetAsync(key, twins, RememberedFor);
    }

    /// <summary>Where an extension calls itself what another source in the same answer is called, names it as the extension.</summary>
    internal V2AlbumResponse NameServicesApart(V2AlbumResponse response)
    {
        var renamed = SourceNames.Apart((response.Versions ?? []).Concat(response.CouldBe ?? []).Append(response.ServiceAlbum).Select(item => item?.Provider)
            .Append(response.MissingSongsFrom).OfType<V2Provider>().Select(item => (item.Id, item.Name)), id => libraryArtists?.IsExtension(id) == true);
        if (renamed.Count == 0) return response;
        V2Provider? Name(V2Provider? provider) => provider != null && renamed.TryGetValue(provider.Id, out var name) ? provider with { Name = name } : provider;
        V2AlbumTwinRef Apart(V2AlbumTwinRef item) => item with
        {
            Provider = Name(item.Provider),
            Reason = item.Provider is { } provider && renamed.TryGetValue(provider.Id, out var name) ? item.Reason?.Replace($" {provider.Name} has ", $" {name} has ", StringComparison.Ordinal) : item.Reason
        };
        return response with
        {
            ServiceAlbum = response.ServiceAlbum is { } service ? Apart(service) : null,
            CouldBe = response.CouldBe?.Select(Apart).ToArray(),
            Versions = response.Versions?.Select(Apart).ToArray(),
            MissingSongsFrom = Name(response.MissingSongsFrom)
        };
    }

    // A proof lasts until the library album or the service album changes; a quarter of a year bounds a stale one.
    private static readonly TimeSpan RememberedFor = TimeSpan.FromDays(90);

    internal sealed record RememberedTwin(string AlbumId, string Title, int? Year, int? SongCount, string? By, string? Artist = null, bool? Explicit = null);

    private V2AlbumTwinRef Remembered(RememberedTwin twin) => new(V2Ids.Album(twin.AlbumId), twin.Title, V2ArtworkUrls.ForServiceAlbum(twin.AlbumId))
    {
        Provider = libraryArtists?.ServiceProvider(V2Ids.Album(twin.AlbumId), V2IdKind.Album),
        Artist = twin.Artist,
        Year = twin.Year,
        SongCount = twin.SongCount,
        By = twin.By
    };

    // A listener's explicit-music choice decides which songs a release has for them, so each choice is remembered apart.
    // Keys of this kind are also kept on disk, so a restart doesn't forget them.
    private static string? RememberedKey(ProtocolExecutionContext execution, string albumId) =>
        execution.Actor?.EffectiveUserId is { } user && user != Guid.Empty
            ? $"protocol:metadata:v2:album-twins:{user:N}:{execution.Policy?.Preferences.ExplicitFilter}:{Key(albumId)}" : null;

    // The service albums a barcode proved to be a library album. That is the same for every listener, and an album tagged as
    // another release starts over.
    private static string? BarcodeKey(ProtocolExecutionContext execution, string albumId, string? release) => release == null ? null
        : $"protocol:metadata:v2:album-twins:barcodes:{execution.BackendInstanceId}:{release}:{Key(albumId)}";

    private async Task<string[]> BarcodedAsync(string? key) =>
        key != null && cache is { IsEnabled: true } store ? await store.GetAsync<string[]>(key) ?? [] : [];

    private static string ProviderOf(string albumId) => LocalLibraryService.ParseExternalResource(albumId).provider ?? "";

    private static string ServiceOf(string albumId) => ServiceCatalog.Of(ProviderOf(albumId));

    private static string CatalogKey(string albumId) => LocalLibraryService.ParseExternalResource(albumId) is { isExternal: true, provider: { } provider, externalId: { } id }
        ? ServiceCatalog.Key(provider, id) : albumId;

    private static bool SameRelease(string left, string right) => string.Equals(CatalogKey(left), CatalogKey(right), StringComparison.Ordinal);

    private static async Task<IReadOnlyList<AlbumSongs.LibrarySong>> LibrarySongsAsync(HttpContext http, ProtocolExecutionContext execution,
        V2AlbumEndpoints albums, string albumId)
    {
        using var document = await albums.LibraryAsync(http, execution, new()
        {
            ["parentId"] = albumId,
            ["includeItemTypes"] = "Audio",
            ["recursive"] = "true",
            ["enableUserData"] = "false",
            ["limit"] = "300"
        });
        return V2AlbumEndpoints.Items(document).Where(item => String(item, "Type") == "Audio" && String(item, "Name") is { Length: > 0 })
            .Select(item => new AlbumSongs.LibrarySong(String(item, "Name")!,
                string.Join(", ", Refs(item, "ArtistItems").Select(artist => artist.Name)) is { Length: > 0 } artists ? artists : String(item, "AlbumArtist") ?? "",
                item.TryGetProperty("RunTimeTicks", out var ticks) && ticks.TryGetInt64(out var value) && value > 0 ? value / TimeSpan.TicksPerMillisecond : null,
                String(item, "Id"), Int(item, "ParentIndexNumber"), Int(item, "IndexNumber")))
            .ToArray();
    }

    private static string Key(string id) => LibraryAlbumLinks.IdKey(id);

    private const string Fix = "fix";

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<LibraryAlbumFix>>> AnswersAsync(ProtocolExecutionContext execution, string[] albumIds,
        Func<string, string?> releaseOf) =>
        links == null ? new Dictionary<string, IReadOnlyList<LibraryAlbumFix>>() : await links.ReadAsync(execution, albumIds, execution.CancellationToken, releaseOf);

    private static LibraryAlbumFix? Answer(IReadOnlyList<LibraryAlbumFix>? answers, string releaseId) =>
        answers is { Count: > 0 } && LocalLibraryService.ParseExternalResource(releaseId) is { isExternal: true, provider: { } provider, externalId: { } id }
            ? answers.FirstOrDefault(fix => fix.Covers(provider, id)) : null;

    private static string ReleaseId(LibraryAlbumFix fix) =>
        ProtocolProviderGateway.ProtocolItemId(new(fix.ProviderId, ProviderResourceKind.Album, fix.AlbumId));

    private static string? ArtistName(string? name) => string.IsNullOrWhiteSpace(name) ? null : name;

    private static string? ArtistName(Album album) => ArtistName(album.Artist) ?? ArtistName(album.Artists.FirstOrDefault()?.Name);

    // One line under a name on a phone.
    private static string Reason(Candidate item, int? here, bool several, bool listed)
    {
        if (item.Proven && several) return "Same album. Your library has it more than once.";
        if (item.Songs is > 0 && item.Matched > 0) return $"Same title and artist. Shares {item.Matched} of its {Songs(item.Songs.Value)}.";
        // Only where the songs could be compared is finding none of them worth saying.
        if (item.Compared && listed) return "Same title and artist. None of its songs match by title and length.";
        return item.Songs is > 0 && here is > 0 && item.Songs != here
            ? $"Same title and artist. {Songs(item.Songs.Value)} there, {here} here."
            : "Same title and artist.";
    }

    private static string Songs(int count) => count == 1 ? "1 song" : $"{count} songs";
}
