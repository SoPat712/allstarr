using System.Collections.Concurrent;
using System.Text.Json;
using allstarr.Core.Caching;
using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.Providers.AppleMusicKit;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using allstarr.Services.Local;
using static allstarr.Core.ClientApiV2.V2TrackReader;

namespace allstarr.Core.ClientApiV2;

/// <summary>
/// Says which library album a service album is. Albums join on their songs only (<see cref="AlbumSongs.AreOne"/>), compared
/// by recording and by title, version and length. Album titles and song counts alone prove nothing (an artist can have two
/// albums of one name), so a library album that only shares the artist and title is offered as one it could be. The other
/// way round, a library album names the service album that holds its songs (<see cref="TwinAsync"/>), by the same rule.
/// A person's answer (<see cref="LibraryAlbumLinks"/>) goes before what the songs say, both ways.
/// </summary>
public sealed partial class V2LibraryAlbums(ListeningLibraries? libraries = null, MusicCatalogMerge? catalog = null,
    V2LibraryArtists? libraryArtists = null, IApplicationCache? cache = null, LibraryAlbumLinks? links = null)
{
    private const int Candidates = 20;
    private const int Offered = 5;
    // Service albums read and compared for one library album: a few services, each with an edition or two.
    private const int Compared = 8;
    // Songs named on each side of a question: enough to see what differs.
    private const int Differences = 3;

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
        try
        {
            // Only the libraries the listener chose to listen from, as search reads them.
            var narrowed = libraries == null ? null : await libraries.NarrowedAsync(execution, execution.CancellationToken);
            IReadOnlyList<string?> chosen = narrowed is { Count: > 0 } ? [.. narrowed] : [null];
            foreach (var library in chosen)
            {
                var query = new Dictionary<string, string>
                {
                    ["includeItemTypes"] = "MusicAlbum",
                    ["recursive"] = "true",
                    ["searchTerm"] = title,
                    ["fields"] = "ChildCount",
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
            var answers = await AnswersAsync(execution, [.. owned.Select(item => item.Album.Id)]);
            bool? Said(Candidate item) => Answer(answers.GetValueOrDefault(item.Album.Id), album.Id)?.Same;
            owned = [.. owned.Where(item => Said(item) != false).Select(item => new Candidate(item.Album, item.Tag) { Fixed = Said(item) == true })
                .OrderByDescending(item => item.Fixed)];
            if (owned.Count == 0) return (null, null);

            // The album as the service gives it, with its songs. The listener's own songs among them, by recording or
            // ISRC, name their library album outright.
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
            // A row's id as the track list gives it, for a song the service names by its own id.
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
                // A list the service cut short can still leave a proof made before standing.
                var shared = Math.Max(item.Matched, item.Pairs.Values.Distinct(StringComparer.Ordinal).Count());
                var unlisted = ServiceAlbumReads.Unlisted(full);
                item.Proven = item.Fixed || AlbumSongs.AreOne(shared, item.Owned, own.Count, listed) ||
                    cut && own.Count > 0 && AlbumSongs.AreOne(shared + unlisted, item.Owned + unlisted, own.Count, listed) &&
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
            // Several library albums fit, or only the name does: a person can tell them apart, so they are offered, the closest first.
            var here = full.SongCount is > 0 ? full.SongCount : full.Songs.Count > 0 ? full.Songs.Count : null;
            return (null, owned.OrderByDescending(item => item.Proven).ThenByDescending(item => Math.Max(item.Owned, item.Matched)).Take(Offered)
                .Select(item => Shape(item) with { Reason = Reason(item, here, proven.Length > 1, full.Songs.Count > 0) }).ToArray());
        }
        // The library not answering leaves the album without a pointer; it never fails the album read.
        catch (Exception error) when (error is JsonException || ServiceAlbumReads.IsTrouble(error, execution)) { return (null, null); }
    }

    /// <summary>
    /// For a library album: the service album proven to be it, with the songs the library lacks, or the service albums
    /// it could be. The same proof as for a service album, from the library's side. Services are asked in the
    /// listener's order and only for as long as the protocols wait for an album's missing songs; nothing in time, or
    /// a service failing, leaves the album as the library has it. A song list a service cut short never proves an album
    /// by the songs it leaves out, nor disproves one those songs could still make whole.
    /// <para>
    /// <c>Versions</c> holds one release per service proven to be the album, in the listener's search order. Every
    /// proof is remembered for the listener, so a service that misses the wait this time, or is cooling down, keeps its
    /// place (marked unavailable while it cools down), and <c>Service</c> is the first available of them whichever
    /// service answered first. Of a service with several proven editions (an explicit and a clean one, say) it is the one
    /// closest to the library's (<see cref="Closest"/>), whichever was read first, unless a person answered for one.
    /// </para>
    /// <para>
    /// A release a person said is this album is proven whatever its songs say, and listed also when it couldn't be read.
    /// One they said is another album is left out of everything.
    /// </para>
    /// <para>
    /// <c>MissingSongs</c> are the first available version's that was read this time, which <c>MissingSongsFrom</c>
    /// names: <c>Service</c> itself unless its songs couldn't be read. They never come without <c>Service</c>.
    /// </para>
    /// </summary>
    /// <param name="viewed">
    /// The service album being read, when this is asked for a service album already proven to be the library album: it
    /// is its service's version.
    /// </param>
    /// <param name="wait">How long to wait for a new search, for a caller that isn't a page someone is looking at.</param>
    /// <remarks>
    /// An album's page waits on a search of the services only the first time; one that runs out of time goes on in the
    /// background, and later searches are made there too, for the next read.
    /// </remarks>
    internal async Task<TwinAnswer> TwinAsync(
        HttpContext http, ProtocolExecutionContext execution, V2AlbumEndpoints albums, V2TrackReader tracks, string albumId, V2AlbumSummary album,
        (string Id, Album Album)? viewed = null, TimeSpan? wait = null, AlbumSearchReport? report = null)
    {
        var lead = album.Artists.FirstOrDefault(artist => !string.IsNullOrWhiteSpace(artist.Name))?.Name;
        var artist = FuzzyMatcher.SplitCredits(lead ?? "").FirstOrDefault() ?? lead;
        if (catalog == null || string.IsNullOrWhiteSpace(album.Title) || string.IsNullOrWhiteSpace(artist))
        {
            report?.NothingToAsk();
            return new();
        }
        try
        {
            var memory = RememberedKey(execution, albumId);
            var answers = (await AnswersAsync(execution, [albumId])).GetValueOrDefault(albumId) ?? [];
            bool Refused(string id) => Answer(answers, id)?.Same == false;
            var stored = await RememberedAsync(memory);
            // An answer isn't a proof: one taken back leaves nothing behind, and the songs decide again.
            var remembered = stored.Where(twin => Answer(answers, twin.AlbumId)?.Same ?? twin.By != Fix)
                .Select(twin => Answer(answers, twin.AlbumId) != null ? twin with { By = Fix } : twin).ToList();
            async Task RememberAsync(List<RememberedTwin> twins)
            {
                if (memory != null && cache is { IsEnabled: true } memo && !twins.SequenceEqual(stored)) await memo.SetAsync(memory, twins, RememberedFor);
            }
            // An answered release that was never read goes by the library album's title until it is.
            var recalled = remembered.Count;
            remembered.AddRange(answers.Where(fix => fix.Same).Select(ReleaseId).Where(id => !remembered.Any(twin => SameRelease(twin.AlbumId, id)))
                .Select(id => new RememberedTwin(id, album.Title, null, null, Fix, ArtistName(lead))).ToArray());
            var sources = await catalog.AlbumTwinSourcesAsync(execution);
            int Rank(string id) => sources.Select((source, index) => (source, index))
                .Where(item => item.source.ProviderId == AppleMusicClient.NormalizeProviderId(ProviderOf(id)))
                .Select(item => item.index).DefaultIfEmpty(int.MaxValue).First();
            int ServiceRank(string service) => sources.Select((source, index) => (source, index))
                .Where(item => ServiceCatalog.Of(item.source.ProviderId) == service).Select(item => item.index).DefaultIfEmpty(int.MaxValue).First();
            bool Available(string service) => sources.Any(source => source.Available && ServiceCatalog.Of(source.ProviderId) == service);

            // A page waits for a search only when nothing is known of the album's other releases yet.
            var searchKey = memory == null ? null : memory + ":searched";
            var searched = searchKey != null && cache is { IsEnabled: true } looked ? await looked.GetAsync<SearchedAlbums>(searchKey) : null;
            var waits = wait != null || searched == null && !remembered.Take(recalled).Any(twin => viewed is not { } known || ServiceOf(twin.AlbumId) == ServiceOf(known.Id));
            if (!waits && searchKey != null && !(DateTimeOffset.UtcNow - searched?.At < SearchedFor))
                SearchInBackground(execution, searchKey, album.Title, artist, searched);
            // Remembered albums are read beside the search, so one the search misses is still compared and streamed from. A
            // service album's page only lists them, so it never waits on their services: it takes them as stored, else as
            // remembered. One the last search found and nothing has compared yet is read, as that search just did.
            var asked = System.Diagnostics.Stopwatch.GetTimestamp();
            var searching = waits ? catalog.AlbumTwinCandidatesAsync(execution, album.Title, artist, Compared, wait, report) : Task.FromResult<IReadOnlyList<Album>>([]);
            Task<IReadOnlyList<Album>> Recall(IEnumerable<string> ids, bool storedOnly) => catalog.ReadAlbumsAsync(execution,
                ids.Where(id => ServiceRank(ServiceOf(id)) != int.MaxValue && !(viewed is { } shown && SameRelease(shown.Id, id)))
                    .Select(id => LocalLibraryService.ParseExternalResource(id)).Where(parsed => parsed.isExternal)
                    .Select(parsed => (parsed.provider!, parsed.externalId!)).ToArray(), storedOnly);
            var recalling = Recall(remembered.Select(twin => twin.AlbumId), storedOnly: viewed != null);
            var comparing = Recall((searched?.AlbumIds ?? []).Where(id => !Refused(id) && !remembered.Any(twin => SameRelease(twin.AlbumId, id))), storedOnly: false);
            var answered = await searching;
            if (waits && searchKey != null && cache is { IsEnabled: true } searches)
            {
                var ranOut = answered.Count == 0 && System.Diagnostics.Stopwatch.GetElapsedTime(asked) >= (wait ?? MusicCatalogMerge.AdditionsWait) * 0.9;
                // A search that found nothing is made again behind the next read.
                await searches.SetAsync(searchKey, new SearchedAlbums(answered.Count > 0 ? DateTimeOffset.UtcNow : default,
                    [.. answered.Select(item => item.Id)]), RememberedFor);
                // One that only ran out of time goes on now, so the next read has its answer.
                if (ranOut) SearchInBackground(execution, searchKey, album.Title, artist, null);
            }
            var found = answered.Concat(await recalling).Concat(await comparing).Concat(viewed is { Album.Songs.Count: > 0 } open ? [open.Album] : [])
                .Where(item => V2Ids.IsValidSource(item.Id, V2IdKind.Album) && LocalLibraryService.ParseExternalResource(item.Id).isExternal && !Refused(item.Id)).ToArray();
            if (found.Length == 0 && remembered.Count == 0 && viewed == null)
            {
                await RememberAsync(remembered);
                return new();
            }
            // The library's songs are read only when a service has an album of this name, or had one.
            var own = await LibrarySongsAsync(http, execution, albums, albumId);
            if (own.Count == 0)
            {
                report?.NotRead();
                return new();
            }

            // One service album known through two of its sources is one release. The source listed first names it, whichever
            // gave its songs now, so its id doesn't change with who answered.
            var releases = found.GroupBy(item => CatalogKey(item.Id), StringComparer.Ordinal).Select(group => (
                Id: group.Select(item => item.Id).Concat(remembered.Select(twin => twin.AlbumId).Where(id => CatalogKey(id) == group.Key)).MinBy(Rank)!,
                Album: group.OrderBy(ServiceAlbumReads.IsPartial).ThenBy(item => Rank(item.Id)).First())).ToArray();
            // The service albums' songs as the album read gives them: one of the listener's own reads as that song.
            var read = await tracks.ReadAsync(http, execution,
                releases.SelectMany(item => V2AlbumEndpoints.SongIds(execution, item.Album)).Distinct(StringComparer.Ordinal).ToArray(), false);
            var rows = new Dictionary<string, V2Track>(StringComparer.Ordinal);
            foreach (var track in read.Tracks)
                foreach (var id in track.Aliases.Prepend(track.Id)) rows.TryAdd(id, track);
            var candidates = releases.Select(release =>
            {
                var item = release.Album;
                var left = item.Songs.Select((song, index) => (Song: song, Position: index + 1)).ToList();
                var unfound = new List<AlbumSongs.LibrarySong>();
                var untied = new List<Song>();
                int matched = 0, recorded = 0;
                foreach (var song in own)
                {
                    // The listener's own song by recording first, then by title, version and length.
                    var at = song.Id is not { } ownId ? -1
                        : left.FindIndex(other => rows.GetValueOrDefault(other.Song.Id)?.LibraryItemId is { } owned && Key(owned) == Key(ownId));
                    if (at >= 0) recorded++;
                    else at = left.FindIndex(other => AlbumSongs.SameSong(song, album.Title, other.Song, item.Title));
                    if (at < 0)
                    {
                        unfound.Add(song);
                        continue;
                    }
                    if (rows.GetValueOrDefault(left[at].Song.Id)?.LibraryItemId == null) untied.Add(left[at].Song);
                    left.RemoveAt(at);
                    matched++;
                }
                // A song spelt another way there proves nothing, but the album doesn't lack it either.
                foreach (var song in unfound)
                    if (left.FindIndex(other => AlbumSongs.SpeltAlike(song, album.Title, other.Song, item.Title)) is >= 0 and var alike) left.RemoveAt(alike);
                return new Twin(release.Id, item, own.Count, matched, recorded, left, Answer(answers, release.Id)?.Same == true, unfound, untied,
                    Math.Max(item.SongCount ?? 0, V2AlbumEndpoints.Listed(execution, item)));
            }).ToArray();

            V2AlbumTwinRef Shape(string id, Album item) => ShapeRelease(execution, id, item);
            // The same album on several services is still one album, listed once per service, and of two on one service the
            // one closest to the library's. A release of the same name without the library's songs (a single, another
            // album) is never one of them. What was proven before stands unless its
            // album, compared again, no longer holds the library's songs, so the same releases count whichever of them
            // answered this time or was the first ever read.
            var holding = candidates.Where(item => item.Proven).Select(item => new Holding(new(item.Id, item.Album.Title, item.Album.Year,
                    V2AlbumEndpoints.Listed(execution, item.Album), item.By, ArtistName(item.Album), item.Album.IsExplicit), item))
                .Concat(remembered.Where(twin => !candidates.Any(item => (item.Proven || item.Disproven) && SameRelease(item.Id, twin.AlbumId)))
                    .Select(twin => new Holding(twin, null)))
                .OrderBy(item => ServiceOf(item.Known.AlbumId), StringComparer.Ordinal).ThenBy(item => item.Known.AlbumId, StringComparer.Ordinal).ToArray();
            await RememberAsync([.. holding.Select(item => item.Known)]);
            // The releases' songs are one another's copies and the library songs', and so far only a song somebody played says
            // so. A check of the whole library leaves them: nobody has opened those albums.
            if (report == null)
            {
                var copies = AlbumSongs.Copies(holding.Where(item => item.Read != null).OrderBy(item => Rank(item.Known.AlbumId)).Select(item => item.Read!.Album))
                    .Where(copies => copies.Select(song => rows.GetValueOrDefault(song.Id)?.CanonicalRecordingId).Distinct().ToArray() is not [not null]).ToArray();
                var joined = copies.SelectMany(group => group).Select(song => song.Id).ToHashSet(StringComparer.Ordinal);
                catalog.RememberAlbumCopies(execution, [.. copies, .. holding.SelectMany(item => item.Read?.Untied ?? [])
                    .Where(song => joined.Add(song.Id)).Select(song => new[] { song })]);
            }
            var proven = holding.GroupBy(item => ServiceOf(item.Known.AlbumId), StringComparer.Ordinal).ToDictionary(group => group.Key,
                group => Closest(group, album.Title, own.Count, execution.Policy?.Preferences.ExplicitFilter == "CleanOnly"), StringComparer.Ordinal);
            // A release always counts the songs its page lists now, also when its service cut the list short this time.
            V2AlbumTwinRef Release(Holding item) => item.Read is { } now ? Shape(now.Id, now.Album) with { By = now.By }
                : candidates.FirstOrDefault(other => SameRelease(other.Id, item.Known.AlbumId)) is { } cut
                    ? Remembered(item.Known with { SongCount = V2AlbumEndpoints.Listed(execution, cut.Album) }) : Remembered(item.Known);

            // A service the listener no longer plays from automatically drops out, but its proof is kept for its return.
            var services = proven.Keys.Where(service => ServiceRank(service) != int.MaxValue).OrderBy(ServiceRank).ToList();
            var viewedService = viewed is { } page ? ServiceOf(page.Id) : null;
            if (viewedService != null && !services.Contains(viewedService))
                services.Insert(services.Count(service => ServiceRank(service) <= ServiceRank(viewedService)), viewedService);
            V2AlbumTwinRef Version(string service)
            {
                // The album read is its service's version, whichever of the service's sources or editions it is.
                if (viewed is { } opened && service == viewedService && !(proven.TryGetValue(service, out var same) && same.Known.AlbumId == opened.Id))
                    return Shape(opened.Id, opened.Album) with { By = candidates.FirstOrDefault(item => item.Proven && SameRelease(item.Id, opened.Id))?.By };
                return Release(proven[service]);
            }
            var versions = services.Select(service => Version(service) with
            {
                // A service not used automatically still opened this album.
                Available = Available(service) || service == viewedService && ServiceRank(service) == int.MaxValue
            }).ToArray();

            if (viewed != null) return new() { Versions = versions };
            // What a person could still answer for: a service that already has its version isn't asked about.
            // Neither is a single named after the album.
            V2AlbumTwinRef[] unsettled = [.. candidates.Where(item => !item.Proven && !services.Contains(ServiceOf(item.Id)) &&
                    !AlbumSongs.IsSingleOf(item.Listed, own.Count))
                .OrderByDescending(item => item.Matched).Take(Offered).Select(item => Shape(item.Id, item.Album) with
                {
                    Reason = TwinReason(item, own.Count),
                    OnlyHere = item.Unfound.Count == 0 ? null : [.. item.Unfound.Take(Differences).Select(song => new V2AlbumDifference(song.Title, song.Milliseconds))],
                    OnlyThere = item.Left.Count == 0 ? null
                        : [.. item.Left.Take(Differences).Select(left => new V2AlbumDifference(left.Song.Title, left.Song.Duration is > 0 and var seconds ? seconds * 1000L : null))]
                })];
            if (services.FirstOrDefault(Available) is not { } first)
                return new()
                {
                    Versions = versions,
                    CouldBe = versions.Length > 0 ? null : unsettled,
                    Open = unsettled
                };
            // Remembered but not read in time, it is still the album; its missing songs then come from the next service that
            // was read, which is named with them.
            var source = services.Where(Available).Select(service => proven[service]).FirstOrDefault(item => item.Read != null);
            return new()
            {
                Service = Release(proven[first]),
                Open = unsettled,
                MissingSongs = source?.Read!.Left.Select(item => rows.GetValueOrDefault(item.Song.Id) is { } track ? track with
                {
                    Disc = item.Song.DiscNumber is > 0 ? item.Song.DiscNumber : track.Disc ?? 1,
                    Track = item.Song.Track is > 0 ? item.Song.Track : item.Position,
                    DurationMs = track.DurationMs ?? V2TrackReader.LengthMs(item.Song)
                } : null).OfType<V2Track>().ToArray(),
                MissingSongsFrom = source == null ? null : Release(source).Provider,
                Versions = versions
            };
        }
        // The library not answering leaves the album as it is; it never fails the album read.
        catch (Exception error) when (error is JsonException || ServiceAlbumReads.IsTrouble(error, execution))
        {
            report?.NotRead();
            return new();
        }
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
    /// What a person compares and answers for a library album: the releases shown as it, those someone said are another
    /// album, and those that could be it. An answer that decides nothing by itself (its service is turned off, or has
    /// another edition stands for it) is still listed, so it can be taken back.
    /// </summary>
    internal async Task<V2AlbumLinksResponse> LinksAsync(HttpContext http, ProtocolExecutionContext execution, V2AlbumEndpoints albums,
        V2TrackReader tracks, string albumId, V2AlbumSummary album, TimeSpan? wait = null, AlbumSearchReport? report = null)
    {
        var twin = await TwinAsync(http, execution, albums, tracks, albumId, album, wait: wait, report: report);
        var answers = (await AnswersAsync(execution, [albumId])).GetValueOrDefault(albumId) ?? [];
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

    /// <summary>What a library album's service albums are, or for a service album its other versions.</summary>
    internal sealed record TwinAnswer
    {
        public V2AlbumTwinRef? Service { get; init; }
        public IReadOnlyList<V2AlbumTwinRef>? CouldBe { get; init; }
        /// <summary>Every release still unsettled, also beside a version of another service.</summary>
        public IReadOnlyList<V2AlbumTwinRef>? Open { get; init; }
        public IReadOnlyList<V2Track>? MissingSongs { get; init; }
        public V2Provider? MissingSongsFrom { get; init; }
        public IReadOnlyList<V2AlbumTwinRef>? Versions { get; init; }
    }

    // A release proven to be the album, now or before, with its songs when they were read this time.
    private sealed record Holding(RememberedTwin Known, Twin? Read);

    // The service albums the last search for a library album gave, for its page and those of its service albums.
    internal sealed record SearchedAlbums(DateTimeOffset At, string[] AlbumIds);

    // How long a page goes by the last search before the services are asked again behind it.
    private static readonly TimeSpan SearchedFor = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan BackgroundSearch = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, byte> searchedBehind = new(StringComparer.Ordinal);

    // Finds the album's releases for the next read: only their ids are kept, and that read compares them as always.
    private void SearchInBackground(ProtocolExecutionContext execution, string key, string title, string artist, SearchedAlbums? last)
    {
        if (cache is not { IsEnabled: true } store || catalog == null || !searchedBehind.TryAdd(key, 0)) return;
        using (ExecutionContext.SuppressFlow())
            _ = Task.Run(async () =>
            {
                try
                {
                    using var stop = new CancellationTokenSource(BackgroundSearch);
                    var background = V2AutoplayReader.Bounded(execution, DateTimeOffset.UtcNow.Add(BackgroundSearch), stop.Token) with { SearchEveryService = true };
                    var found = await catalog.AlbumTwinCandidatesAsync(background, title, artist, Compared, BackgroundSearch);
                    await store.SetAsync(key, new SearchedAlbums(DateTimeOffset.UtcNow, found.Count > 0 ? [.. found.Select(item => item.Id)] : last?.AlbumIds ?? []), RememberedFor);
                }
                // The next read tries again.
                catch (Exception) { }
                finally { searchedBehind.TryRemove(key, out _); }
            });
    }

    private async Task<List<RememberedTwin>> RememberedAsync(string? key) =>
        key != null && cache is { IsEnabled: true } store ? await store.GetAsync<List<RememberedTwin>>(key) ?? [] : [];

    /// <summary>
    /// The answer with each service told apart by name: where an extension calls itself what another source in the same
    /// answer is called, it is named as the extension there. Its name stays its own everywhere else.
    /// </summary>
    internal V2AlbumResponse NameServicesApart(V2AlbumResponse response)
    {
        var named = (response.Versions ?? []).Concat(response.CouldBe ?? []).Append(response.ServiceAlbum).Select(item => item?.Provider)
            .Append(response.MissingSongsFrom).OfType<V2Provider>().DistinctBy(item => item.Id, StringComparer.Ordinal).ToArray();
        var renamed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in named.GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1))
        {
            var extensions = group.Where(item => libraryArtists?.IsExtension(item.Id) == true).ToArray();
            foreach (var item in extensions) renamed[item.Id] = extensions.Length == 1 ? $"{item.Name} (extension)" : $"{item.Name} (extension {item.Id})";
        }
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

    // Of a service's editions of one album, the one a person would pick: the one they answered for, then the one titled
    // like the library's (not its deluxe edition), the uncensored one unless they only want clean songs, and the one with
    // the closest number of songs. What is remembered of an edition decides, so the pick doesn't change with who answered.
    private static Holding Closest(IEnumerable<Holding> editions, string title, int songs, bool cleanOnly) => editions
        .OrderByDescending(item => item.Known.By == Fix)
        .ThenBy(item => MusicAlbumReleases.EditionDistance(item.Known.Title, item.Known.Explicit, title, cleanOnly))
        .ThenBy(item => Math.Abs((item.Known.SongCount ?? int.MaxValue) - songs))
        .ThenBy(item => item.Known.AlbumId, StringComparer.Ordinal).First();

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

    private static string ProviderOf(string albumId) => LocalLibraryService.ParseExternalResource(albumId).provider ?? "";

    private static string ServiceOf(string albumId) => ServiceCatalog.Of(ProviderOf(albumId));

    private static string CatalogKey(string albumId) => LocalLibraryService.ParseExternalResource(albumId) is { isExternal: true, provider: { } provider, externalId: { } id }
        ? ServiceCatalog.Key(provider, id) : albumId;

    private static bool SameRelease(string left, string right) => string.Equals(CatalogKey(left), CatalogKey(right), StringComparison.Ordinal);

    // Own counts the library album's songs, Matched those found on the service album, and Unread the service album's
    // songs that couldn't be compared: those the service left out of its list, and those this listener's choice hides.
    private sealed record Twin(string Id, Album Album, int Own, int Matched, int Recorded, IReadOnlyList<(Song Song, int Position)> Left, bool Fixed,
        IReadOnlyList<AlbumSongs.LibrarySong> Unfound, IReadOnlyList<Song> Untied, int Listed)
    {
        private int Unread => ServiceAlbumReads.Unlisted(Album) + Album.HiddenSongs;
        /// <summary>It is the library album by the songs found on it, so those a cut-short list leaves out make no difference.</summary>
        public bool Proven => Fixed || AlbumSongs.AreOne(Matched, Recorded, Own, Listed);
        public bool Disproven => !Fixed && !AlbumSongs.AreOne(Matched + Unread, Recorded + Unread, Own, Listed);
        public string By => Fixed ? Fix : Recorded > 0 ? "songs" : "titles";
    }

    private static string TwinReason(Twin item, int here)
    {
        if (ServiceAlbumReads.IsPartial(item.Album)) return $"Same title and artist. Only {item.Album.Songs.Count} of its {Songs(item.Album.SongCount!.Value)} could be read.";
        if (item.Matched > 0) return $"Same title and artist. Has {item.Matched} of the {Songs(here)} here.";
        return item.Album.Songs.Count != here
            ? $"Same title and artist. {Songs(here)} here, {item.Album.Songs.Count} there."
            : "Same title and artist. None of its songs match by title and length.";
    }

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
                String(item, "Id")))
            .ToArray();
    }

    private static string Key(string id) => LibraryAlbumLinks.IdKey(id);

    private const string Fix = "fix";

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<LibraryAlbumFix>>> AnswersAsync(ProtocolExecutionContext execution, string[] albumIds) =>
        links == null ? new Dictionary<string, IReadOnlyList<LibraryAlbumFix>>() : await links.ReadAsync(execution, albumIds, execution.CancellationToken);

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
