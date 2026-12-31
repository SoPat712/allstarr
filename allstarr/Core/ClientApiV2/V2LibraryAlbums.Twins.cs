using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Providers.Apple;
using allstarr.Providers.MusicBrainz;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using allstarr.Services.Local;

namespace allstarr.Core.ClientApiV2;

// The other way round: which service albums a library album is.
public sealed partial class V2LibraryAlbums
{
    // Service albums read and compared for one library album: a few services, each with an edition or two.
    private const int Compared = 8;
    // Songs named on each side of a question: enough to see what differs.
    private const int Differences = 3;
    // How long a page goes by the last search before the services are asked again behind it.
    private static readonly TimeSpan SearchedFor = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan BackgroundSearch = TimeSpan.FromSeconds(30);
    // Enough for one request in MusicBrainz's pace; a check goes on without its answer.
    private static readonly TimeSpan BarcodeWait = TimeSpan.FromSeconds(10);
    // Albums whose search is running in the background now.
    private readonly ConcurrentDictionary<string, byte> searchedBehind = new(StringComparer.Ordinal);

    /// <summary>What a library album's service albums are, or for a service album its other versions.</summary>
    internal sealed record TwinAnswer
    {
        /// <summary>The first of <see cref="Versions"/> whose service can be used now.</summary>
        public V2AlbumTwinRef? Service { get; init; }
        public IReadOnlyList<V2AlbumTwinRef>? CouldBe { get; init; }
        /// <summary>Every release still unsettled, also beside a version of another service.</summary>
        public IReadOnlyList<V2AlbumTwinRef>? Open { get; init; }
        /// <summary>What the library lacks, as the version has it that <see cref="AlbumSongs.MostAgreed"/> picks of those read this time.</summary>
        public IReadOnlyList<V2Track>? MissingSongs { get; init; }
        public V2Provider? MissingSongsFrom { get; init; }
        /// <summary>One release per service proven to be the album, in the listener's search order.</summary>
        public IReadOnlyList<V2AlbumTwinRef>? Versions { get; init; }
    }

    // A library album while its releases on the services are looked for and compared.
    private sealed class TwinRead
    {
        public required ProtocolExecutionContext Execution { get; init; }
        public required V2AlbumSummary Album { get; init; }
        public required string Artist { get; init; }
        public required (string Id, Album Album)? Viewed { get; init; }
        public required string? Memory { get; init; }
        public required IReadOnlyList<LibraryAlbumFix> Answers { get; init; }
        public required SourceOrder Sources { get; init; }
        /// <summary>The releases a barcode proved to be the album, in a check of the library.</summary>
        public required string[] Barcoded { get; init; }
        /// <summary>Releases proven to be the album in earlier reads.</summary>
        public required List<RememberedTwin> Proven { get; init; }
        /// <summary>Releases a person said are the album and that were never read.</summary>
        public required RememberedTwin[] Answered { get; init; }

        public IReadOnlyList<AlbumSongs.LibrarySong> Own = [];
        public Twin[] Releases = [];
        /// <summary>The releases' songs as the album read gives them: one of the listener's own reads as that song.</summary>
        public readonly Dictionary<string, V2Track> Rows = new(StringComparer.Ordinal);

        public IEnumerable<RememberedTwin> Remembered => Proven.Concat(Answered);
        public bool Refused(string id) => Answer(Answers, id)?.Same == false;
    }

    // A service's release compared with the library album. Left are its songs the library lacks, Unfound the library's songs
    // it lacks, and Untied the shared songs nothing but this comparison says are one recording.
    private sealed record Twin(string Id, Album Album, int Own, int Matched, int Recorded, IReadOnlyList<(Song Song, int Position)> Left, bool Fixed,
        IReadOnlyList<AlbumSongs.LibrarySong> Unfound, IReadOnlyList<Song> Untied, int Listed)
    {
        // Songs that couldn't be compared: those the service left out of its list, and those this listener's choice hides.
        private int Unread => ServiceAlbumReads.Unlisted(Album) + Album.HiddenSongs;
        // A list cut short neither proves an album by the songs it leaves out nor disproves one they could make whole.
        public bool Proven => Fixed || Barcode || AlbumSongs.AreOne(Matched, Recorded, Own, Listed);
        public bool Disproven => !Fixed && !Barcode && !AlbumSongs.AreOne(Matched + Unread, Recorded + Unread, Own, Listed);
        /// <summary>Its barcode is that of the library album's MusicBrainz release.</summary>
        public bool Barcode { get; init; }
        /// <summary>Songs of both that aren't shared but are at the same place on them.</summary>
        public required IReadOnlyList<(AlbumSongs.LibrarySong Own, Song Song)> SamePlaces { get; init; }
        public string By => Fixed ? Fix : Recorded > 0 ? "songs" : "titles";
    }

    // A release proven to be the album, now or before, with its songs when they were read this time.
    private sealed record Holding(RememberedTwin Known, Twin? Read);

    // The service albums the last search for a library album gave, for its page and those of its service albums.
    internal sealed record SearchedAlbums(DateTimeOffset At, string[] AlbumIds);

    // The listener's sources in search order.
    private sealed class SourceOrder(IReadOnlyList<ProtocolAlbumSource> sources)
    {
        public int Rank(string albumId) => IndexOf(source => source.ProviderId == AppleMusicClient.NormalizeProviderId(ProviderOf(albumId)));

        public int ServiceRank(string service) => IndexOf(source => ServiceCatalog.Of(source.ProviderId) == service);

        /// <summary>Whether the listener's searches still use the service at all.</summary>
        public bool Uses(string service) => ServiceRank(service) != int.MaxValue;

        public bool Available(string service) => sources.Any(source => source.Available && ServiceCatalog.Of(source.ProviderId) == service);

        private int IndexOf(Func<ProtocolAlbumSource, bool> match)
        {
            for (var index = 0; index < sources.Count; index++)
                if (match(sources[index])) return index;
            return int.MaxValue;
        }
    }

    /// <summary>
    /// The service albums a library album is or could be, by the rule <see cref="IdentifyAsync"/> uses. With <paramref name="viewed"/>,
    /// a service album already proven to be the library album, only its versions. <paramref name="wait"/> is for callers
    /// that aren't a page somebody looks at.
    /// </summary>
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
            var barcodeKey = BarcodeKey(execution, albumId, album.MusicBrainz?.Release);
            var answers = (await AnswersAsync(execution, [albumId], _ => album.MusicBrainz?.Release)).GetValueOrDefault(albumId) ?? [];
            var stored = await RememberedAsync(memory);
            // An answer isn't a proof: one taken back leaves nothing behind, and the songs decide again.
            var proven = stored.Where(twin => Answer(answers, twin.AlbumId)?.Same ?? twin.By != Fix)
                .Select(twin => Answer(answers, twin.AlbumId) != null ? twin with { By = Fix } : twin).ToList();
            var read = new TwinRead
            {
                Execution = execution,
                Album = album,
                Artist = artist,
                Viewed = viewed,
                Memory = memory,
                Answers = answers,
                Barcoded = await BarcodedAsync(barcodeKey),
                Proven = proven,
                // One never read goes by the library album's title until it is.
                Answered = answers.Where(fix => fix.Same).Select(ReleaseId).Where(id => !proven.Any(twin => SameRelease(twin.AlbumId, id)))
                    .Select(id => new RememberedTwin(id, album.Title, null, null, Fix, ArtistName(lead))).ToArray(),
                Sources = new(await catalog.AlbumTwinSourcesAsync(execution))
            };
            var found = await FindReleasesAsync(read, wait, report);
            if (found.Length == 0 && !read.Remembered.Any() && viewed == null)
            {
                await RememberAsync(memory, stored, []);
                return new();
            }
            // The library's songs are read only when a service has an album of this name, or had one.
            read.Own = await LibrarySongsAsync(http, execution, albums, albumId);
            if (read.Own.Count == 0)
            {
                report?.NotRead();
                return new();
            }
            await CompareReleasesAsync(http, tracks, read, found);
            if (report is { ReadBarcodes: true } && album.MusicBrainz is { } ids) await ProveByBarcodeAsync(read, ids, barcodeKey!);
            var holding = ProvenReleases(read);
            if (report != null)
                report.SamePlaces = [.. holding.SelectMany(item => item.Read?.SamePlaces ?? []).Where(pair => pair.Own.Id != null && pair.Song.ExternalId != null)
                    .Select(pair => new AlbumPlace(pair.Own.Id!, pair.Song.ExternalProvider!, pair.Song.ExternalId!))];
            await RememberAsync(memory, stored, [.. holding.Select(item => item.Known)]);
            // A check of the whole library doesn't tie the releases' songs together: nobody has opened those albums.
            if (report == null) RememberCopies(read, holding);
            return Settle(read, holding);
        }
        // The library not answering leaves the album as it is; it never fails the album read.
        catch (Exception error) when (error is JsonException || ServiceAlbumReads.IsTrouble(error, execution))
        {
            report?.NotRead();
            return new();
        }
    }

    // The releases that may be the album, from a search and from what was found before. A page waits for the search only when
    // nothing is known of the album's other releases yet; later searches run behind it, for the next read.
    private async Task<Album[]> FindReleasesAsync(TwinRead read, TimeSpan? wait, AlbumSearchReport? report)
    {
        var (execution, title, artist, viewed) = (read.Execution, read.Album.Title, read.Artist, read.Viewed);
        var store = cache is { IsEnabled: true } ? cache : null;
        var searchKey = read.Memory == null ? null : read.Memory + ":searched";
        var searched = searchKey != null && store != null ? await store.GetAsync<SearchedAlbums>(searchKey) : null;
        var waits = wait != null || searched == null && !read.Proven.Any(twin => viewed is not { } known || ServiceOf(twin.AlbumId) == ServiceOf(known.Id));
        if (!waits && searchKey != null && !(DateTimeOffset.UtcNow - searched?.At < SearchedFor))
            SearchInBackground(execution, searchKey, title, artist, searched);
        var asked = Stopwatch.GetTimestamp();
        var searching = waits ? catalog!.AlbumTwinCandidatesAsync(execution, title, artist, Compared, wait, report) : Task.FromResult<IReadOnlyList<Album>>([]);
        // Known releases are read beside the search. A service album's page only lists them, so it takes them as stored.
        Task<IReadOnlyList<Album>> Recall(IEnumerable<string> ids, bool storedOnly) => catalog!.ReadAlbumsAsync(execution,
            ids.Where(id => read.Sources.Uses(ServiceOf(id)) && !(viewed is { } shown && SameRelease(shown.Id, id)))
                .Select(id => LocalLibraryService.ParseExternalResource(id)).Where(parsed => parsed.isExternal)
                .Select(parsed => (parsed.provider!, parsed.externalId!)).ToArray(), storedOnly);
        var recalling = Recall(read.Remembered.Select(twin => twin.AlbumId), storedOnly: viewed != null);
        var comparing = Recall((searched?.AlbumIds ?? []).Where(id => !read.Refused(id) && !read.Remembered.Any(twin => SameRelease(twin.AlbumId, id))), storedOnly: false);
        var answered = await searching;
        if (waits && searchKey != null && store != null)
        {
            var ranOut = answered.Count == 0 && Stopwatch.GetElapsedTime(asked) >= (wait ?? MusicCatalogMerge.AdditionsWait) * 0.9;
            // A search that found nothing is made again behind the next read, and one that only ran out of time goes on now.
            await store.SetAsync(searchKey, new SearchedAlbums(answered.Count > 0 ? DateTimeOffset.UtcNow : default,
                [.. answered.Select(item => item.Id)]), RememberedFor);
            if (ranOut) SearchInBackground(execution, searchKey, title, artist, null);
        }
        return answered.Concat(await recalling).Concat(await comparing).Concat(viewed is { Album.Songs.Count: > 0 } open ? [open.Album] : [])
            .Where(item => V2Ids.IsValidSource(item.Id, V2IdKind.Album) && LocalLibraryService.ParseExternalResource(item.Id).isExternal && !read.Refused(item.Id)).ToArray();
    }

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

    private static async Task CompareReleasesAsync(HttpContext http, V2TrackReader tracks, TwinRead read, Album[] found)
    {
        // One service album known through two of its sources is one release. The source listed first names it, whichever
        // gave its songs now, so its id doesn't change with who answered.
        var releases = found.GroupBy(item => CatalogKey(item.Id), StringComparer.Ordinal).Select(group => (
            Id: group.Select(item => item.Id).Concat(read.Remembered.Select(twin => twin.AlbumId).Where(id => CatalogKey(id) == group.Key)).MinBy(read.Sources.Rank)!,
            Album: group.OrderBy(ServiceAlbumReads.IsPartial).ThenBy(item => read.Sources.Rank(item.Id)).First())).ToArray();
        var songs = await V2AlbumEndpoints.ReadSongsAsync(tracks, http, read.Execution, releases.Select(item => item.Album));
        foreach (var track in songs.Tracks)
            foreach (var id in track.Aliases.Prepend(track.Id)) read.Rows.TryAdd(id, track);
        read.Releases = releases.Select(release => Compare(read, release.Id, release.Album)).ToArray();
    }

    private static Twin Compare(TwinRead read, string id, Album release)
    {
        var left = release.Songs.Select((song, index) => (Song: song, Position: index + 1)).ToList();
        var unfound = new List<AlbumSongs.LibrarySong>();
        var untied = new List<Song>();
        int matched = 0, recorded = 0;
        string? OwnCopy(Song song) => read.Rows.GetValueOrDefault(song.Id)?.LibraryItemId;
        foreach (var song in read.Own)
        {
            // The listener's own song by recording first, then by title, version and length.
            var at = song.Id is not { } ownId ? -1 : left.FindIndex(other => OwnCopy(other.Song) is { } owned && Key(owned) == Key(ownId));
            if (at >= 0) recorded++;
            else at = left.FindIndex(other => AlbumSongs.SameSong(song, read.Album.Title, other.Song, release.Title));
            if (at < 0)
            {
                unfound.Add(song);
                continue;
            }
            if (OwnCopy(left[at].Song) == null) untied.Add(left[at].Song);
            left.RemoveAt(at);
            matched++;
        }
        var samePlaces = AlbumSongs.AtSamePlace(read.Own, read.Album.Title, release, unfound, [.. left.Select(other => other.Song)]);
        // A song spelt another way there proves nothing, but the album doesn't lack it either.
        foreach (var song in unfound)
            if (left.FindIndex(other => AlbumSongs.SpeltAlike(song, read.Album.Title, other.Song, release.Title)) is >= 0 and var alike) left.RemoveAt(alike);
        var twin = new Twin(id, release, read.Own.Count, matched, recorded, left, Answer(read.Answers, id)?.Same == true, unfound, untied,
            Math.Max(release.SongCount ?? 0, V2AlbumEndpoints.Listed(read.Execution, release)))
        { SamePlaces = samePlaces };
        return read.Barcoded.Contains(CatalogKey(id)) ? SamePressing(twin) : twin;
    }

    // With one barcode, the songs at one place are the same song under two titles, so neither album lacks it.
    private static Twin SamePressing(Twin item) => item with
    {
        Barcode = true,
        Left = [.. item.Left.Where(other => !item.SamePlaces.Any(pair => pair.Song == other.Song))],
        Unfound = [.. item.Unfound.Where(own => !item.SamePlaces.Any(pair => pair.Own == own))]
    };

    // What the songs leave open, a barcode can settle: that of the release the library album is tagged as, or of another
    // release of its group when both albums have as many songs.
    private async Task ProveByBarcodeAsync(TwinRead read, AlbumMusicBrainzIds ids, string key)
    {
        bool Open(Twin item) => !item.Proven && !AlbumSongs.IsSingleOf(item.Listed, item.Own) && MusicAlbumReleases.NormalizeUpc(item.Album.Upc) != null &&
            !read.Releases.Any(other => other.Proven && ServiceOf(other.Id) == ServiceOf(item.Id));
        if (read.Releases.Any(Open))
        {
            var known = await ReadBarcodesAsync(read.Execution, ids);
            read.Releases = [.. read.Releases.Select(item => Open(item) && known.Any(release => release.Upc == MusicAlbumReleases.NormalizeUpc(item.Album.Upc) &&
                (release.Own || item.Listed == item.Own)) ? SamePressing(item) : item)];
        }
        var proven = read.Releases.Where(item => item.Barcode).Select(item => CatalogKey(item.Id)).Union(read.Barcoded, StringComparer.Ordinal).ToArray();
        if (proven.Length > 0 && cache is { IsEnabled: true } store) await store.SetAsync(key, proven, RememberedFor);
    }

    // The barcodes of a release and of the others of its group, in one request.
    private async Task<IReadOnlyList<(string? Upc, bool Own)>> ReadBarcodesAsync(ProtocolExecutionContext execution, AlbumMusicBrainzIds ids)
    {
        if (musicBrainz == null) return [];
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(execution.CancellationToken);
        stop.CancelAfter(BarcodeWait);
        try
        {
            var found = await musicBrainz.SearchReleasesAsync(ids.Group == null ? $"reid:{ids.Release}" : $"rgid:{ids.Group}", cancellationToken: stop.Token);
            return [.. (found?.Releases ?? []).Select(release => (MusicAlbumReleases.NormalizeUpc(release.Barcode),
                string.Equals(release.Id, ids.Release, StringComparison.OrdinalIgnoreCase)))];
        }
        // The album stays a question until MusicBrainz answers.
        catch (Exception error) when (error is MusicBrainzLookupException || error is OperationCanceledException && !execution.CancellationToken.IsCancellationRequested) { return []; }
    }

    // What is proven now, and what was proven before unless its album, compared again, no longer holds the library's songs:
    // so the same releases count whichever of them answered this time.
    private static Holding[] ProvenReleases(TwinRead read) => read.Releases.Where(item => item.Proven)
        .Select(item => new Holding(new(item.Id, item.Album.Title, item.Album.Year,
            V2AlbumEndpoints.Listed(read.Execution, item.Album), item.By, ArtistName(item.Album), item.Album.IsExplicit), item))
        .Concat(read.Remembered.Where(twin => !read.Releases.Any(item => (item.Proven || item.Disproven) && SameRelease(item.Id, twin.AlbumId)))
            .Select(twin => new Holding(twin, null)))
        .OrderBy(item => ServiceOf(item.Known.AlbumId), StringComparer.Ordinal).ThenBy(item => item.Known.AlbumId, StringComparer.Ordinal).ToArray();

    // The releases' songs are one another's copies and the library songs', which otherwise only a song somebody played says.
    private void RememberCopies(TwinRead read, Holding[] holding)
    {
        var copies = AlbumSongs.Copies(holding.Where(item => item.Read != null).OrderBy(item => read.Sources.Rank(item.Known.AlbumId)).Select(item => item.Read!.Album))
            .Where(copies => copies.Select(song => read.Rows.GetValueOrDefault(song.Id)?.CanonicalRecordingId).Distinct().ToArray() is not [not null]).ToArray();
        var joined = copies.SelectMany(group => group).Select(song => song.Id).ToHashSet(StringComparer.Ordinal);
        catalog!.RememberAlbumCopies(read.Execution, [.. copies, .. holding.SelectMany(item => item.Read?.Untied ?? [])
            .Where(song => joined.Add(song.Id)).Select(song => new[] { song })]);
    }

    private TwinAnswer Settle(TwinRead read, Holding[] holding)
    {
        var (execution, sources, own) = (read.Execution, read.Sources, read.Own.Count);
        var cleanOnly = execution.Policy?.Preferences.ExplicitFilter == "CleanOnly";
        var proven = holding.GroupBy(item => ServiceOf(item.Known.AlbumId), StringComparer.Ordinal).ToDictionary(group => group.Key,
            group => Closest(group, read.Album.Title, own, cleanOnly), StringComparer.Ordinal);
        // A service the listener no longer plays from automatically drops out, but its proof is kept for its return.
        var services = proven.Keys.Where(sources.Uses).OrderBy(sources.ServiceRank).ToList();
        var viewedService = read.Viewed is { } page ? ServiceOf(page.Id) : null;
        if (viewedService != null && !services.Contains(viewedService))
            services.Insert(services.Count(service => sources.ServiceRank(service) <= sources.ServiceRank(viewedService)), viewedService);

        // A release always counts the songs its page lists now, also when its service cut the list short this time.
        V2AlbumTwinRef Release(Holding item) => item.Read is { } now ? ShapeRelease(execution, now.Id, now.Album) with { By = now.By }
            : read.Releases.FirstOrDefault(other => SameRelease(other.Id, item.Known.AlbumId)) is { } cut
                ? Remembered(item.Known with { SongCount = V2AlbumEndpoints.Listed(execution, cut.Album) }) : Remembered(item.Known);
        // The album read is its service's version, whichever of the service's sources or editions it is.
        V2AlbumTwinRef Version(string service) =>
            read.Viewed is { } opened && service == viewedService && !(proven.TryGetValue(service, out var same) && same.Known.AlbumId == opened.Id)
                ? ShapeRelease(execution, opened.Id, opened.Album) with { By = read.Releases.FirstOrDefault(item => item.Proven && SameRelease(item.Id, opened.Id))?.By }
                : Release(proven[service]);
        var versions = services.Select(service => Version(service) with
        {
            // A service not used automatically still opened this album.
            Available = sources.Available(service) || service == viewedService && !sources.Uses(service)
        }).ToArray();
        if (read.Viewed != null) return new() { Versions = versions };

        // What a person could still answer for: neither a service that already has its version, nor a single named after the album.
        var unsettled = read.Releases.Where(item => !item.Proven && !services.Contains(ServiceOf(item.Id)) && !AlbumSongs.IsSingleOf(item.Listed, own))
            .OrderByDescending(item => item.Matched).Take(Offered).Select(item => Question(execution, item)).ToArray();
        if (services.FirstOrDefault(sources.Available) is not { } first)
            return new() { Versions = versions, CouldBe = versions.Length > 0 ? null : unsettled, Open = unsettled };
        // One remembered but not read in time is still the album; it just has no say in its songs this time.
        var source = AlbumSongs.MostAgreed([.. services.Where(sources.Available).Select(service => proven[service]).Where(item => item.Read != null)],
            item => item.Read!.Album, item => item.Read!.Unfound.Count, read.Album.Title, cleanOnly);
        return new()
        {
            Service = Release(proven[first]),
            Open = unsettled,
            MissingSongs = source?.Read!.Left.Select(item => read.Rows.GetValueOrDefault(item.Song.Id) is { } track ? track with
            {
                Disc = item.Song.DiscNumber is > 0 ? item.Song.DiscNumber : track.Disc ?? 1,
                Track = item.Song.Track is > 0 ? item.Song.Track : item.Position,
                DurationMs = track.DurationMs ?? V2TrackReader.LengthMs(item.Song)
            } : null).OfType<V2Track>().ToArray(),
            MissingSongsFrom = source == null ? null : Release(source).Provider,
            Versions = versions
        };
    }

    // A release a person is asked about, with what differs.
    private V2AlbumTwinRef Question(ProtocolExecutionContext execution, Twin item) => ShapeRelease(execution, item.Id, item.Album) with
    {
        Reason = TwinReason(item),
        OnlyHere = item.Unfound.Count == 0 ? null : [.. item.Unfound.Take(Differences).Select(song => new V2AlbumDifference(song.Title, song.Milliseconds))],
        OnlyThere = item.Left.Count == 0 ? null
            : [.. item.Left.Take(Differences).Select(left => new V2AlbumDifference(left.Song.Title, left.Song.Duration is > 0 and var seconds ? seconds * 1000L : null))]
    };

    private static string TwinReason(Twin item)
    {
        if (ServiceAlbumReads.IsPartial(item.Album)) return $"Same title and artist. Only {item.Album.Songs.Count} of its {Songs(item.Album.SongCount!.Value)} could be read.";
        if (item.Matched > 0) return $"Same title and artist. Has {item.Matched} of the {Songs(item.Own)} here.";
        return item.Album.Songs.Count != item.Own
            ? $"Same title and artist. {Songs(item.Own)} here, {item.Album.Songs.Count} there."
            : "Same title and artist. None of its songs match by title and length.";
    }

    // Of a service's editions of one album, the one a person would pick. What is remembered of each decides, so the pick doesn't
    // change with who answered.
    private static Holding Closest(IEnumerable<Holding> editions, string title, int songs, bool cleanOnly) => editions
        .OrderByDescending(item => item.Known.By == Fix)
        .ThenBy(item => MusicAlbumReleases.EditionDistance(item.Known.Title, item.Known.Explicit, title, cleanOnly))
        .ThenBy(item => Math.Abs((item.Known.SongCount ?? int.MaxValue) - songs))
        .ThenBy(item => item.Known.AlbumId, StringComparer.Ordinal).First();
}
