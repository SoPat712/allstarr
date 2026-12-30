using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using allstarr.Core.Intelligence;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using allstarr.Services.Local;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

// A same-named service artist is the library's when one of its albums is a library album of the artist, song by song. A
// library often has only a song or two of an artist, so an album of a service artist already tied to it does as well,
// once the two share several releases. Only the background job asks the services for this; every read uses what it saved.
public sealed partial class LibraryArtistIndex
{
    // How many of the album's songs both sides must have, each with its length known on both. Up to three songs is a
    // single, and two acts of one name can both have a "Home" with a "Home" and a "Home (Instrumental)" on it; four songs
    // that agree in title, version and length under one album title are not a coincidence.
    private const int ProofSongs = 4;
    // A library often has just the one single of an artist few people know. Such a release proves it as well when all the
    // library has of it is there under the same title and as long to within this many seconds, which leaves room for
    // rounding and not for another act's song.
    private const int ExactSeconds = 2;
    // What one artist may cost the services in one job: at most this many same-named artists per service, one read of an
    // artist's albums, this many of those albums' songs, and this many reads in all.
    private const int ProofArtistsPerService = 3, ProofAlbumsPerArtist = 2, ProofReads = 30, ProofAlbumsListed = 200;
    private const int ProofPrints = 30;
    // How many releases a service artist must share by title with a tied one before their songs are compared. A service can
    // file a namesake's album under the wrong artist, so one album they both list is not enough. At most this many tied
    // artists are asked.
    private const int SharedReleases = 3, TiedArtists = 2;
    /// <summary>What albums can prove. Artists compared under an earlier rule without a result are compared again.</summary>
    internal const int AlbumRule = 3;
    // An artist whose albums proved nothing is compared again after this, or sooner when the library's songs change.
    private static readonly TimeSpan ComparedFor = TimeSpan.FromDays(7);
    private static readonly TimeSpan ProofTime = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, byte> comparing = new(StringComparer.Ordinal);

    /// <summary>
    /// One entry of a saved row. Without <see cref="ComparedAt"/> it is a link that ISRCs prove. With it, the service artist's
    /// albums were compared then, and <see cref="Album"/> is the library album that proved it, if one did.
    /// </summary>
    private sealed record SavedLink(string ProviderId, string ArtistId)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Album { get; init; }
        // The album's songs that proved it, so the proof ends when they leave the library.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string[]? Songs { get; init; }
        // Shared ISRCs speak for another artist of the service, so the album alone joins nothing.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool Disputed { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? ComparedAt { get; init; }
        // The tied service artist whose album this is, when the library doesn't have it. The proof ends with that tie.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Via { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int Rule { get; init; }
        // Compared while no service artist was tied yet, so the first tie is reason enough to compare it again.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool Alone { get; init; }
        // The MusicBrainz artist whose page this is. With Via, MusicBrainz named the artist by that tied service artist.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? MusicBrainz { get; init; }

        [JsonIgnore]
        public string Service => ServiceCatalog.Of(ProviderId);
        [JsonIgnore]
        public string Key => ServiceCatalog.Key(ProviderId, ArtistId);
    }

    private sealed record OwnAlbum(string Title, IReadOnlyList<AlbumSongs.LibrarySong> Songs);

    private static SavedLink[] ParseLinks(string payload) => JsonSerializer.Deserialize<SavedLink[]>(payload) ?? [];

    /// <summary>
    /// The links a saved row proves, given people's answers. A service artist proven by an album counts only when it is
    /// the one artist of its service that is: two artists of one name who both have the album are for a person to tell
    /// apart. An answer decides that too, whichever way it went, and taking it back leaves the saved proof to decide again.
    /// A page MusicBrainz lists needs no album, as long as it is the only one there: of several on one service, one is often
    /// a namesake's, so each needs shared songs too, and all that have them count.
    /// </summary>
    private static LibraryArtistProof Proof(IReadOnlyList<SavedLink> saved, IReadOnlyList<LibraryArtistFix> fixes)
    {
        var songs = saved.Where(link => link.ComparedAt == null && Usable(link.ArtistId)).ToArray();
        var refused = fixes.Where(fix => !fix.Same).Select(fix => ServiceCatalog.Key(fix.ProviderId, fix.ArtistId)).ToHashSet(StringComparer.Ordinal);
        var chosen = fixes.Where(fix => fix.Same).ToLookup(fix => ServiceCatalog.Of(fix.ProviderId),
            fix => ServiceCatalog.Key(fix.ProviderId, fix.ArtistId), StringComparer.Ordinal);
        var pages = saved.Where(link => link.MusicBrainz != null).ToArray();
        var own = Keys(pages.Where(link => link.Via == null));
        var proven = saved.Where(link => link is { Album: not null, ComparedAt: not null, Disputed: false } && !refused.Contains(link.Key) &&
            (!chosen.Contains(link.Service) || chosen[link.Service].Contains(link.Key))).ToArray();
        // An album of another service's artist counts while that artist is tied by itself, and so do the pages MusicBrainz
        // named by it: one such proof never carries the next.
        var tied = songs.Concat(OnePerService(proven.Where(link => link.Via == null), own)).Concat(Alone(pages.Where(link => link.Via == null)))
            .Where(link => !refused.Contains(link.Key))
            .Select(link => (link.Key, link.ProviderId))
            .Concat(fixes.Where(fix => fix.Same).Select(fix => (Key: ServiceCatalog.Key(fix.ProviderId, fix.ArtistId), fix.ProviderId)))
            .DistinctBy(link => link.Key, StringComparer.Ordinal).ToDictionary(link => link.Key, link => link.ProviderId, StringComparer.Ordinal);
        pages = [.. pages.Where(link => link.Via == null || tied.ContainsKey(link.Via))];
        var albums = OnePerService(proven.Where(link => link.Via == null || tied.ContainsKey(link.Via)), Keys(pages));
        // Shared songs say more to a person than a list does, so what both show is told as shared songs.
        var shared = songs.Concat(albums).Select(link => link.Key).Concat(chosen.SelectMany(service => service)).ToHashSet(StringComparer.Ordinal);
        var listed = Alone(pages).Where(link => !shared.Contains(link.Key) && !refused.Contains(link.Key)).DistinctBy(link => link.Key, StringComparer.Ordinal)
            .Select(link => new LibraryArtistLink(link.ProviderId, link.ArtistId)).ToArray();
        return new(songs.Concat(albums).Select(link => new LibraryArtistLink(link.ProviderId, link.ArtistId)).Concat(listed).ToArray(), fixes)
        {
            Firsthand = tied.Keys.ToHashSet(StringComparer.Ordinal),
            MusicBrainz = listed,
            MusicBrainzAskedAt = saved.Where(IsAsked).Select(link => link.ComparedAt).Max(),
            Albums = albums.Select(link => new LibraryArtistAlbum(link.ProviderId, link.ArtistId, link.Album!)
            { Via = link.Via == null ? null : tied[link.Via] }).ToArray()
        };

        static HashSet<string> Keys(IEnumerable<SavedLink> links) => links.Select(link => link.Key).ToHashSet(StringComparer.Ordinal);

        static IEnumerable<SavedLink> Alone(IEnumerable<SavedLink> links) => links.GroupBy(link => link.Service, StringComparer.Ordinal)
            .Where(service => Keys(service).Count == 1).SelectMany(service => service);

        static SavedLink[] OnePerService(IEnumerable<SavedLink> links, HashSet<string> named) => links.GroupBy(link => link.Service, StringComparer.Ordinal)
            .SelectMany(service => Keys(service).Count == 1 ? service : service.Where(link => named.Contains(link.Key)))
            .DistinctBy(link => link.Key, StringComparer.Ordinal).ToArray();
    }

    // The library albums the artist leads, each song once. One with only a few songs needs a title of its own.
    private static OwnAlbum[] OwnAlbums(LibraryTrackRecord[] tracks, string name)
    {
        var artistKey = FuzzyMatcher.NormalizeForMatching(name);
        return tracks.Where(track => !string.IsNullOrWhiteSpace(track.Album) && track.DurationMilliseconds is > 0 &&
                MusicCatalogMerge.LeadArtistMatches(string.IsNullOrWhiteSpace(track.AlbumArtist) ? track.Artist : track.AlbumArtist, artistKey))
            .GroupBy(track => FuzzyMatcher.AlbumTitleKey(track.Album), StringComparer.Ordinal)
            .Select(album => new OwnAlbum(album.First().Album!, album.DistinctBy(track => FuzzyMatcher.NormalizeForMatching(track.Title), StringComparer.Ordinal)
                .Select(track => new AlbumSongs.LibrarySong(track.Title, track.Artist, track.DurationMilliseconds)).ToArray()))
            .Where(album => album.Songs.Count >= ProofSongs || Telling(album.Title, artistKey)).ToArray();
    }

    private static string Print(OwnAlbum album, AlbumSongs.LibrarySong song) => CanonicalCatalogKeys.Hash(string.Join('\n',
        FuzzyMatcher.AlbumTitleKey(album.Title), FuzzyMatcher.NormalizeForMatching(song.Title), song.Milliseconds))[..16];

    /// <summary>
    /// The saved album proofs whose songs the library still has, weighed against what the ISRCs say now. One that stands by
    /// a tied artist's album is kept as it is: reading it checks that tie.
    /// </summary>
    private static IEnumerable<SavedLink> Standing(IReadOnlyList<SavedLink> saved, LibraryTrackRecord[] tracks, string name,
        IReadOnlyList<SavedLink> songLinks, IReadOnlyList<LibraryArtistEvidence> evidence)
    {
        var proven = saved.Where(link => link is { ComparedAt: not null, Album: not null }).ToArray();
        if (proven.Length == 0) return [];
        var prints = OwnAlbums(tracks, name).SelectMany(album => album.Songs.Select(song => Print(album, song))).ToHashSet(StringComparer.Ordinal);
        return proven.Where(link => link.Via != null || link.Songs is { Length: > 0 } proof && proof.Count(prints.Contains) >= Math.Min(proof.Length, ProofSongs))
            .Select(link => Weighed(link, songLinks, evidence));
    }

    private static SavedLink Weighed(SavedLink link, IEnumerable<SavedLink> songLinks, IEnumerable<LibraryArtistEvidence> evidence) => link with
    {
        Disputed = songLinks.Any(other => other.Service == link.Service && other.Key != link.Key) ||
            evidence.Any(item => item.SharedSongs > 0 && ServiceCatalog.Of(item.ProviderId) == link.Service &&
                ServiceCatalog.Key(item.ProviderId, item.ArtistId) != link.Key)
    };

    /// <summary>
    /// Compares the albums of the same-named artists on the services no ISRC has tied yet with the library's, then with
    /// those of the service artists already tied, and saves which of them an album proves. It asks the listener's own
    /// services, so it belongs in a background job. False when another job is comparing some of them right now, so there
    /// can be more to compare once that one is done.
    /// </summary>
    public async Task<bool> ProveByAlbumsAsync(Guid owner, string name, CancellationToken token)
    {
        if (!ValidName(name)) return true;
        var access = await libraryAccess.ResolveUserAsync(owner, token);
        if (access.Context == null || !access.Access.Succeeded) return true;
        await using var db = await factory.CreateDbContextAsync(token);
        var tracks = await TracksAsync(db, access, name, token);
        var own = OwnAlbums(tracks, name);
        var fixes = (await FixesAsync(db, owner, access.Context, [name], token)).GetValueOrDefault(name) ?? [];
        var evidence = new List<LibraryArtistEvidence>();
        var saved = (await ComputedAsync(db, owner, access, name, token, evidence, savedOnly: false, saveInTurn: true, known: tracks))!;
        if (own.Length == 0 && Apply(Proof(saved, fixes).Songs, fixes).Count == 0) return true;
        await DiscoverAsync(owner, name, token);
        var songLinks = saved.Where(link => link.ComparedAt == null).ToArray();
        var known = Proof(saved, fixes);
        var tied = TiedServices(known);
        var anyTie = AnyTie(known);
        var candidates = await CandidatesAsync(db, access.Context, name, token);
        var now = clock.UtcNow;
        var deadline = now + ProofTime;
        var context = new ProtocolExecutionContext(access.Context.Protocol, access.Context.BackendInstanceId,
            access.Context.VerifiedBackendPrincipalId, access.Context.Principal, "library-artist-link", deadline, token);
        using var traffic = new HistoryRequestBudget();
        var artistKey = FuzzyMatcher.NormalizeForMatching(name);
        var service = new AlbumReader(providers, context, artistKey, logger, token);
        var asked = new List<IGrouping<string, LibraryArtistEvidence>>();
        var all = true;
        using var claims = new Claims(comparing);
        foreach (var sources in candidates.Where(candidate => CanProve(candidate.ProviderId) && !tied.Contains(ServiceCatalog.Of(candidate.ProviderId)))
                     .GroupBy(candidate => ServiceCatalog.Of(candidate.ProviderId), StringComparer.Ordinal))
            // The ones with the most albums first, else in the order the service named them; the next run takes the rest.
            asked.AddRange(sources.GroupBy(candidate => ServiceCatalog.Key(candidate.ProviderId, candidate.ArtistId), StringComparer.Ordinal)
                .Where(artist => !saved.Any(link => link.Key == artist.Key && Fresh(link, now, anyTie)))
                .OrderByDescending(artist => artist.Max(source => source.AlbumCount ?? 0)).Take(ProofArtistsPerService)
                // A second job for the same artist can overlap with the first; what one is comparing the other leaves alone.
                .Where(artist => claims.Take($"{owner:N}|{artistKey}|{artist.Key}") || (all = false)));
        // What an artist's albums showed: a proof, nothing, or null when its service didn't say enough to tell.
        var answers = new Dictionary<string, SavedLink?>(StringComparer.Ordinal);
        if (own.Length > 0)
            foreach (var artist in asked) await AskAsync(artist, CompareWithLibraryAsync);
        // The library's own albums come first, so an artist they tie on one service can speak for the others right away.
        var standing = Proof([.. songLinks, .. saved.Where(link => link.ComparedAt != null && !answers.ContainsKey(link.Key)), .. answers.Values.OfType<SavedLink>()], fixes);
        var tiedArtists = Apply(standing.Songs, fixes).Where(link => CanProve(link.ProviderId) && standing.Firsthand.Contains(ServiceCatalog.Key(link.ProviderId, link.ArtistId)))
            .OrderByDescending(link => evidence.Where(item => ServiceCatalog.Same(item.ProviderId, item.ArtistId, link.ProviderId, link.ArtistId))
                .Select(item => item.SharedSongs).DefaultIfEmpty().Max()).ToArray();
        var settled = tiedArtists.Select(link => ServiceCatalog.Of(link.ProviderId)).ToHashSet(StringComparer.Ordinal);
        if (tiedArtists.Length > 0)
            foreach (var artist in asked.Where(artist => answers.GetValueOrDefault(artist.Key)?.Album == null && !settled.Contains(ServiceCatalog.Of(artist.First().ProviderId))))
                await AskAsync(artist, CompareWithTiedAsync);
        var compared = answers.Values.OfType<SavedLink>().Select(link => tiedArtists.Length == 0 && link.Album == null ? link with { Alone = true } : link).ToArray();
        if (compared.Length == 0) return all;
        await Gate.WaitAsync(token);
        try
        {
            var key = Key(access.Context, name);
            var latest = await LatestAsync(db, owner, IndexKind, key, token);
            if (latest?.ProviderRevision.StartsWith(SongRuleRevision, StringComparison.Ordinal) != true) return all;
            var answered = compared.Select(link => link.Key).ToHashSet(StringComparer.Ordinal);
            await SaveAsync(db, access.Context, IndexKind, key,
                ParseLinks(latest.PayloadJson).Where(link => link.ComparedAt == null || link.MusicBrainz != null || !answered.Contains(link.Key))
                    .Concat(compared).ToArray(),
                latest.ProviderRevision, latest, token);
        }
        finally { Gate.Release(); }
        return all;

        async Task AskAsync(IGrouping<string, LibraryArtistEvidence> artist, Func<LibraryArtistEvidence, Task<SavedLink?>> compare)
        {
            // Another source of the same service stands in for one that doesn't answer.
            foreach (var source in artist)
            {
                if (service.Spent || clock.UtcNow >= deadline) break;
                if (await compare(source) is not { } answer) continue;
                answers[artist.Key] = Weighed(answer, songLinks, evidence);
                return;
            }
            answers[artist.Key] = null;
        }

        SavedLink Compared(LibraryArtistEvidence artist, DateTimeOffset at) =>
            new(NormalizeProvider(artist.ProviderId), artist.ArtistId) { ComparedAt = at, Rule = AlbumRule };

        async Task<SavedLink?> CompareWithLibraryAsync(LibraryArtistEvidence artist)
        {
            if (await service.AlbumsAsync(artist.ProviderId, artist.ArtistId) is not { } albums) return null;
            var alike = albums
                .Select(album => (Album: album, Own: own.Where(mine => MusicCatalogMerge.IsSameAlbum(album.Title, mine.Title)).MaxBy(mine => mine.Songs.Count)))
                .Where(pair => pair.Own != null && (pair.Album.SongCount is not > 0 || pair.Album.SongCount >= Math.Min(pair.Own.Songs.Count, ProofSongs)))
                // Albums before releases with a few songs, each kind with reads of its own. The edition closest to the
                // library's first, then the album with the most songs to go by.
                .GroupBy(pair => pair.Own!.Songs.Count < ProofSongs).OrderBy(kind => kind.Key)
                .SelectMany(kind => kind.OrderBy(pair => Math.Abs((pair.Album.SongCount ?? pair.Own!.Songs.Count) - pair.Own!.Songs.Count))
                    .ThenByDescending(pair => pair.Own!.Songs.Count).Take(ProofAlbumsPerArtist)).ToArray();
            var unread = false;
            foreach (var (album, mine) in alike)
            {
                if (await service.SongsAsync(album, artist.ProviderId, artist.ArtistId) is not { } full) unread = true;
                else if ((mine!.Songs.Count < ProofSongs ? Exact(mine, full) : Agreed(mine.Songs, mine.Title, full)) is { Count: > 0 } shared)
                    return Compared(artist, now) with { Album = mine.Title, Songs = [.. shared.Take(ProofPrints).Select(pair => Print(mine, pair.Own))] };
            }
            return unread ? null : Compared(artist, now);
        }

        async Task<SavedLink?> CompareWithTiedAsync(LibraryArtistEvidence artist)
        {
            if (await service.AlbumsAsync(artist.ProviderId, artist.ArtistId) is not { } albums) return null;
            var unread = false;
            foreach (var tie in tiedArtists.Take(TiedArtists))
            {
                if (await service.AlbumsAsync(tie.ProviderId, tie.ArtistId) is not { } theirs)
                {
                    unread = true;
                    continue;
                }
                var alike = SharedTitles(artistKey, theirs, albums);
                if (alike.Count < SharedReleases) continue;
                foreach (var (first, second) in alike.Where(pair => pair.First.SongCount is not (> 0 and < ProofSongs) && pair.Second.SongCount is not (> 0 and < ProofSongs))
                             // One already read for another service costs nothing, then the closest editions and the most songs.
                             .OrderByDescending(pair => service.HasSongs(pair.First, tie.ProviderId))
                             .ThenBy(pair => Math.Abs((pair.First.SongCount ?? 0) - (pair.Second.SongCount ?? pair.First.SongCount ?? 0)))
                             .ThenByDescending(pair => pair.First.SongCount ?? 0).Take(ProofAlbumsPerArtist).ToArray())
                {
                    if (await service.SongsAsync(first, tie.ProviderId, tie.ArtistId) is not { } known || await service.SongsAsync(second, artist.ProviderId, artist.ArtistId) is not { } full)
                        unread = true;
                    else if (Agreed([.. known.Songs.Where(song => song.Duration is > 0).Select(song => new AlbumSongs.LibrarySong(song.Title, song.Artist, song.Duration!.Value * 1000L))],
                                 known.Title, full).Count > 0)
                        return Compared(artist, now) with { Album = known.Title, Via = ServiceCatalog.Key(tie.ProviderId, tie.ArtistId) };
                }
            }
            return unread ? null : Compared(artist, now);
        }

        // The songs both have, when there are enough of them to prove the album. Without its length a song agrees by its
        // artists' names, which is the very thing in question here.
        static IReadOnlyList<(AlbumSongs.LibrarySong Own, Song Song)> Agreed(IReadOnlyList<AlbumSongs.LibrarySong> mine, string title, Album full)
        {
            var shared = AlbumSongs.Shared(mine, title, full.Songs.Where(song => song.Duration is > 0), full.Title);
            return shared.Count >= ProofSongs && AlbumSongs.Prove(shared.Count, mine.Count, full) ? shared : [];
        }

        // All the library has of a release, when it is too little for the rule above.
        static IReadOnlyList<(AlbumSongs.LibrarySong Own, Song Song)> Exact(OwnAlbum mine, Album full)
        {
            var shared = AlbumSongs.Shared(mine.Songs, mine.Title, full.Songs.Where(song => song.Duration is > 0), full.Title);
            return shared.Count == mine.Songs.Count &&
                shared.All(pair => Math.Abs(pair.Own.Milliseconds!.Value - pair.Song.Duration!.Value * 1000L) <= ExactSeconds * 1000L) ? shared : [];
        }

    }

    // What the services said during one comparison, within the reads it may cost them.
    private sealed class AlbumReader(IProtocolProviderGateway providers, ProtocolExecutionContext context, string artistKey,
        ILogger? logger, CancellationToken token)
    {
        private readonly Dictionary<string, Album[]?> _lists = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Album?> _songs = new(StringComparer.Ordinal);
        private int _reads;

        public bool Spent => _reads >= ProofReads;

        public bool HasSongs(Album album, string provider) => _songs.ContainsKey(AlbumKey(album, provider));

        // An artist's own albums on its service, each read once however many artists are compared with it. Kept by source,
        // since another one of the same service may answer where the first one didn't.
        public async Task<Album[]?> AlbumsAsync(string provider, string artistId)
        {
            var key = $"{provider}\n{artistId}";
            if (_lists.TryGetValue(key, out var read)) return read;
            if (Spent) return null;
            _reads++;
            return _lists[key] = await QuietlyAsync(async () => await providers.GetArtistAlbumsAsync(context, provider, artistId, ProofAlbumsListed)) is { Count: > 0 } albums
                ? albums.Where(album => !string.IsNullOrWhiteSpace(album.ExternalId) && IsBy(album, provider, artistId)).DistinctBy(album => album.ExternalId, StringComparer.Ordinal).ToArray()
                : null;
        }

        public async Task<Album?> SongsAsync(Album album, string provider, string artistId)
        {
            var key = AlbumKey(album, provider);
            if (_songs.TryGetValue(key, out var read)) return read;
            if (Spent) return null;
            _reads++;
            return _songs[key] = await QuietlyAsync(async () => await providers.GetAlbumAsync(context, album.ExternalProvider ?? provider, album.ExternalId!)) is { Songs.Count: > 0 } full
                ? IsBy(full, provider, artistId) ? full : new Album { Title = full.Title } : null;
        }

        private static string AlbumKey(Album album, string provider) => $"{album.ExternalProvider ?? provider}\n{album.ExternalId}";

        // A service can list an album its artist only appears on, or one of a namesake.
        private bool IsBy(Album album, string provider, string artistId)
        {
            if (!string.IsNullOrWhiteSpace(album.Artist) && !MusicCatalogMerge.LeadArtistMatches(album.Artist, artistKey)) return false;
            var credited = album.Artists.Select(credit => credit.Id).Append(album.ArtistId ?? "").Select(LocalLibraryService.ParseExternalResource)
                .Where(id => id is { isExternal: true, type: "artist", externalId: not null } && Usable(id.externalId)).ToArray();
            return credited.Length == 0 || credited.Any(id => ServiceCatalog.Same(id.provider!, id.externalId!, provider, artistId));
        }

        private async Task<T?> QuietlyAsync<T>(Func<Task<T?>> read) where T : class
        {
            try { return await read(); }
            catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
            {
                logger?.LogDebug("Reading a service artist's albums failed ({ErrorType})", error.GetType().Name);
                return null;
            }
        }
    }

    // Anyone can put up another act's album under its name where a service takes uploads, so there the songs prove who
    // made them, not whose account it is.
    private static bool CanProve(string provider) => !ServiceCatalog.TakesUploads(provider);

    private static bool Fresh(SavedLink link, DateTimeOffset now, bool anyTie) => link is { ComparedAt: { } at, MusicBrainz: null } &&
        (link.Album != null && link.Via == null || link.Rule == AlbumRule && now - at < ComparedFor && !(link.Alone && anyTie && link.Album == null));

    /// <summary>
    /// Which of the names have a same-named artist among these on a service nothing ties yet and whose albums were not
    /// compared lately, so a background job is worth queueing. It reads only what is saved. Each name comes with a mark of
    /// everything it has left to compare, which stays the same until something is compared or found.
    /// </summary>
    internal async Task<IReadOnlyDictionary<string, string>> UncomparedAsync(Guid owner, IReadOnlyCollection<string> names, IReadOnlyCollection<Artist> artists,
        CancellationToken token)
    {
        var found = artists.Where(artist => !string.IsNullOrWhiteSpace(artist.ExternalProvider) && !string.IsNullOrWhiteSpace(artist.ExternalId) &&
                Usable(artist.ExternalId) && CanProve(artist.ExternalProvider))
            .ToLookup(artist => FuzzyMatcher.NormalizeForMatching(artist.Name), StringComparer.Ordinal);
        var valid = names.Where(name => ValidName(name) && found.Contains(FuzzyMatcher.NormalizeForMatching(name))).Distinct(StringComparer.Ordinal).ToArray();
        if (valid.Length == 0) return new Dictionary<string, string>();
        var access = await libraryAccess.ResolveUserAsync(owner, token);
        if (access.Context == null || !access.Access.Succeeded) return new Dictionary<string, string>();
        await using var db = await factory.CreateDbContextAsync(token);
        var saved = await ReadSavedAsync(db, owner, access.Context, valid, token);
        var fixes = await FixesAsync(db, owner, access.Context, valid, token);
        var now = clock.UtcNow;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in valid)
        {
            var links = saved.GetValueOrDefault(name) ?? [];
            var answers = fixes.GetValueOrDefault(name) ?? [];
            var proof = Proof(links, answers);
            var tied = TiedServices(proof);
            var anyTie = AnyTie(proof);
            bool Open(string provider, string artistId) => CanProve(provider) && !tied.Contains(ServiceCatalog.Of(provider)) &&
                !answers.Any(fix => ServiceCatalog.Same(fix.ProviderId, fix.ArtistId, provider, artistId)) &&
                !links.Any(link => link.Key == ServiceCatalog.Key(provider, artistId) && Fresh(link, now, anyTie));
            if (!found[FuzzyMatcher.NormalizeForMatching(name)].Any(artist => Open(artist.ExternalProvider!, artist.ExternalId!))) continue;
            var left = (await CandidatesAsync(db, access.Context, name, token)).Where(item => Open(item.ProviderId, item.ArtistId))
                .Select(item => ServiceCatalog.Key(item.ProviderId, item.ArtistId)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
            result[name] = CanonicalCatalogKeys.Hash(string.Join('\n', left.Prepend(anyTie ? "tied" : "alone")))[..16];
        }
        return result;
    }

    // Services somebody or something already named the artist on; the rest of their same-named artists need no comparing.
    private static HashSet<string> TiedServices(LibraryArtistProof proof) => Apply(proof.Songs, proof.Fixes)
        .Select(link => ServiceCatalog.Of(link.ProviderId)).ToHashSet(StringComparer.Ordinal);

    private static bool AnyTie(LibraryArtistProof proof) => Apply(proof.Songs, proof.Fixes).Any(link => CanProve(link.ProviderId));

    private static async Task<IReadOnlyList<LibraryArtistEvidence>> CandidatesAsync(AllstarrDbContext db, ProtocolExecutionContext context,
        string name, CancellationToken token)
    {
        var household = HouseholdKey(context, name);
        return ReadCandidates(await db.ExternalMetadataSnapshots.AsNoTracking()
            .Where(row => row.ProviderId == "allstarr" && row.ResourceKind == CandidateKind && row.ExternalIdHash == household)
            .OrderByDescending(row => row.SnapshotVersion).Select(row => row.PayloadJson).FirstOrDefaultAsync(token));
    }

    // The service artists one job is comparing right now, given back when it ends.
    private sealed class Claims(ConcurrentDictionary<string, byte> taken) : IDisposable
    {
        private readonly List<string> mine = [];

        public bool Take(string key)
        {
            if (!taken.TryAdd(key, 0)) return false;
            mine.Add(key);
            return true;
        }

        public void Dispose()
        {
            foreach (var key in mine) taken.TryRemove(key, out _);
        }
    }
}
