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

// A same-named service artist is the library's when one of its albums is a library album of the artist, song by song.
// Only the background job asks the services for this; every read uses what it saved.
public sealed partial class LibraryArtistIndex
{
    // How many of the album's songs both sides must have, each with its length known on both. Up to three songs is a
    // single, and two acts of one name can both have a "Home" with a "Home" and a "Home (Instrumental)" on it; four songs
    // that agree in title, version and length under one album title are not a coincidence.
    private const int ProofSongs = 4;
    // What one artist may cost the services in one job: at most this many same-named artists per service, one read of an
    // artist's albums, this many of those albums' songs, and this many reads in all.
    private const int ProofArtistsPerService = 3, ProofAlbumsPerArtist = 2, ProofReads = 30, ProofAlbumsListed = 200;
    private const int ProofPrints = 30;
    // An artist whose albums proved nothing is compared again after this, or sooner when the library's songs change.
    private static readonly TimeSpan ComparedFor = TimeSpan.FromDays(7);
    private static readonly TimeSpan ProofTime = TimeSpan.FromMinutes(5);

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
    /// </summary>
    private static LibraryArtistProof Proof(IReadOnlyList<SavedLink> saved, IReadOnlyList<LibraryArtistFix> fixes)
    {
        var songs = saved.Where(link => link.ComparedAt == null && Usable(link.ArtistId)).ToArray();
        var refused = fixes.Where(fix => !fix.Same).Select(fix => ServiceCatalog.Key(fix.ProviderId, fix.ArtistId)).ToHashSet(StringComparer.Ordinal);
        var chosen = fixes.Where(fix => fix.Same).ToLookup(fix => ServiceCatalog.Of(fix.ProviderId),
            fix => ServiceCatalog.Key(fix.ProviderId, fix.ArtistId), StringComparer.Ordinal);
        var albums = saved.Where(link => link is { Album: not null, ComparedAt: not null, Disputed: false } && !refused.Contains(link.Key) &&
                (!chosen.Contains(link.Service) || chosen[link.Service].Contains(link.Key)))
            .GroupBy(link => link.Service, StringComparer.Ordinal)
            .Where(service => service.Select(link => link.Key).Distinct(StringComparer.Ordinal).Count() == 1).Select(service => service.First()).ToArray();
        return new(songs.Concat(albums).Select(link => new LibraryArtistLink(link.ProviderId, link.ArtistId)).ToArray(), fixes)
        {
            Albums = albums.Select(link => new LibraryArtistAlbum(link.ProviderId, link.ArtistId, link.Album!)).ToArray()
        };
    }

    // The library albums the artist leads that have enough songs to prove anything, each song once.
    private static OwnAlbum[] OwnAlbums(LibraryTrackRecord[] tracks, string name)
    {
        var artistKey = FuzzyMatcher.NormalizeForMatching(name);
        return tracks.Where(track => !string.IsNullOrWhiteSpace(track.Album) && track.DurationMilliseconds is > 0 &&
                MusicCatalogMerge.LeadArtistMatches(string.IsNullOrWhiteSpace(track.AlbumArtist) ? track.Artist : track.AlbumArtist, artistKey))
            .GroupBy(track => FuzzyMatcher.AlbumTitleKey(track.Album), StringComparer.Ordinal)
            .Select(album => new OwnAlbum(album.First().Album!, album.DistinctBy(track => FuzzyMatcher.NormalizeForMatching(track.Title), StringComparer.Ordinal)
                .Select(track => new AlbumSongs.LibrarySong(track.Title, track.Artist, track.DurationMilliseconds)).ToArray()))
            .Where(album => album.Songs.Count >= ProofSongs).ToArray();
    }

    private static string Print(OwnAlbum album, AlbumSongs.LibrarySong song) => CanonicalCatalogKeys.Hash(string.Join('\n',
        FuzzyMatcher.AlbumTitleKey(album.Title), FuzzyMatcher.NormalizeForMatching(song.Title), song.Milliseconds))[..16];

    /// <summary>The saved album proofs whose songs the library still has, weighed against what the ISRCs say now.</summary>
    private static IEnumerable<SavedLink> Standing(IReadOnlyList<SavedLink> saved, LibraryTrackRecord[] tracks, string name,
        IReadOnlyList<SavedLink> songLinks, IReadOnlyList<LibraryArtistEvidence> evidence)
    {
        var proven = saved.Where(link => link is { ComparedAt: not null, Album: not null }).ToArray();
        if (proven.Length == 0) return [];
        var prints = OwnAlbums(tracks, name).SelectMany(album => album.Songs.Select(song => Print(album, song))).ToHashSet(StringComparer.Ordinal);
        return proven.Where(link => link.Songs?.Count(prints.Contains) >= ProofSongs).Select(link => Weighed(link, songLinks, evidence));
    }

    private static SavedLink Weighed(SavedLink link, IEnumerable<SavedLink> songLinks, IEnumerable<LibraryArtistEvidence> evidence) => link with
    {
        Disputed = songLinks.Any(other => other.Service == link.Service && other.Key != link.Key) ||
            evidence.Any(item => item.SharedSongs > 0 && ServiceCatalog.Of(item.ProviderId) == link.Service &&
                ServiceCatalog.Key(item.ProviderId, item.ArtistId) != link.Key)
    };

    /// <summary>
    /// Compares the albums of the same-named artists on the services no ISRC has tied yet with the library's, and saves
    /// which of them an album proves. It asks the listener's own services, so it belongs in a background job.
    /// </summary>
    public async Task ProveByAlbumsAsync(Guid owner, string name, CancellationToken token)
    {
        if (!ValidName(name)) return;
        var access = await libraryAccess.ResolveUserAsync(owner, token);
        if (access.Context == null || !access.Access.Succeeded) return;
        await using var db = await factory.CreateDbContextAsync(token);
        var tracks = await TracksAsync(db, access, name, token);
        var own = OwnAlbums(tracks, name);
        if (own.Length == 0) return;
        await DiscoverAsync(owner, name, token);
        var evidence = new List<LibraryArtistEvidence>();
        var saved = (await ComputedAsync(db, owner, access, name, token, evidence, savedOnly: false, saveInTurn: true, known: tracks))!;
        var songLinks = saved.Where(link => link.ComparedAt == null).ToArray();
        var tied = songLinks.Select(link => link.Service).ToHashSet(StringComparer.Ordinal);
        var household = HouseholdKey(access.Context, name);
        var candidates = ReadCandidates(await db.ExternalMetadataSnapshots.AsNoTracking()
            .Where(row => row.ProviderId == "allstarr" && row.ResourceKind == CandidateKind && row.ExternalIdHash == household)
            .OrderByDescending(row => row.SnapshotVersion).Select(row => row.PayloadJson).FirstOrDefaultAsync(token));
        var now = clock.UtcNow;
        var deadline = now + ProofTime;
        var context = new ProtocolExecutionContext(access.Context.Protocol, access.Context.BackendInstanceId,
            access.Context.VerifiedBackendPrincipalId, access.Context.Principal, "library-artist-link", deadline, token);
        using var traffic = new HistoryRequestBudget();
        var reads = 0;
        var compared = new List<SavedLink>();
        foreach (var service in candidates.Where(candidate => CanProve(candidate.ProviderId) && !tied.Contains(ServiceCatalog.Of(candidate.ProviderId)))
                     .GroupBy(candidate => ServiceCatalog.Of(candidate.ProviderId), StringComparer.Ordinal))
            foreach (var artist in service.GroupBy(candidate => ServiceCatalog.Key(candidate.ProviderId, candidate.ArtistId), StringComparer.Ordinal)
                         .OrderByDescending(artist => artist.Max(source => source.AlbumCount ?? 0)).ThenBy(artist => artist.Key, StringComparer.Ordinal)
                         .Take(ProofArtistsPerService))
            {
                if (saved.Any(link => link.Key == artist.Key && Fresh(link, now))) continue;
                // Another source of the same service stands in for one that doesn't answer.
                foreach (var source in artist)
                {
                    if (reads >= ProofReads || clock.UtcNow >= deadline) break;
                    if (await CompareAlbumsAsync(source) is not { } answer) continue;
                    compared.Add(Weighed(answer, songLinks, evidence));
                    break;
                }
            }
        if (compared.Count == 0) return;
        await Gate.WaitAsync(token);
        try
        {
            var key = Key(access.Context, name);
            var latest = await LatestAsync(db, owner, IndexKind, key, token);
            if (latest?.ProviderRevision.StartsWith(SongRuleRevision, StringComparison.Ordinal) != true) return;
            var answered = compared.Select(link => link.Key).ToHashSet(StringComparer.Ordinal);
            await SaveAsync(db, access.Context, IndexKind, key,
                ParseLinks(latest.PayloadJson).Where(link => link.ComparedAt == null || !answered.Contains(link.Key)).Concat(compared).ToArray(),
                latest.ProviderRevision, latest, token);
        }
        finally { Gate.Release(); }

        // What the artist's albums prove, or null when its service didn't say enough to tell.
        async Task<SavedLink?> CompareAlbumsAsync(LibraryArtistEvidence artist)
        {
            var artistKey = FuzzyMatcher.NormalizeForMatching(name);
            reads++;
            if (await QuietlyAsync(async () => await providers.GetArtistAlbumsAsync(context, artist.ProviderId, artist.ArtistId, ProofAlbumsListed)) is not { Count: > 0 } albums)
                return null;
            var alike = albums.Where(album => !string.IsNullOrWhiteSpace(album.ExternalId) && IsBy(album) && album.SongCount is not (> 0 and < ProofSongs))
                .Select(album => (Album: album, Own: own.Where(mine => MusicCatalogMerge.IsSameAlbum(album.Title, mine.Title)).MaxBy(mine => mine.Songs.Count)))
                .Where(pair => pair.Own != null).DistinctBy(pair => pair.Album.ExternalId, StringComparer.Ordinal)
                // The edition closest to the library's first, then the album with the most songs to go by.
                .OrderBy(pair => Math.Abs((pair.Album.SongCount ?? pair.Own!.Songs.Count) - pair.Own!.Songs.Count))
                .ThenByDescending(pair => pair.Own!.Songs.Count).Take(ProofAlbumsPerArtist).ToArray();
            var unread = false;
            foreach (var (album, mine) in alike)
            {
                if (reads >= ProofReads) return null;
                reads++;
                if (await QuietlyAsync(async () => await providers.GetAlbumAsync(context, album.ExternalProvider ?? artist.ProviderId, album.ExternalId!)) is not { Songs.Count: > 0 } full)
                {
                    unread = true;
                    continue;
                }
                // Without its length a song agrees by its artists' names, which is the very thing in question here.
                var shared = AlbumSongs.Shared(mine!.Songs, mine.Title, full.Songs.Where(song => song.Duration is > 0), full.Title);
                if (IsBy(full) && shared.Count >= ProofSongs && AlbumSongs.Prove(shared.Count, mine.Songs.Count, full))
                    return new(NormalizeProvider(artist.ProviderId), artist.ArtistId)
                    {
                        Album = mine.Title,
                        Songs = [.. shared.Take(ProofPrints).Select(pair => Print(mine, pair.Own))],
                        ComparedAt = now
                    };
            }
            return unread ? null : new(NormalizeProvider(artist.ProviderId), artist.ArtistId) { ComparedAt = now };

            // A service can list an album its artist only appears on, or one of a namesake.
            bool IsBy(Album album)
            {
                if (!string.IsNullOrWhiteSpace(album.Artist) && !MusicCatalogMerge.LeadArtistMatches(album.Artist, artistKey)) return false;
                var credited = album.Artists.Select(credit => credit.Id).Append(album.ArtistId ?? "").Select(LocalLibraryService.ParseExternalResource)
                    .Where(id => id is { isExternal: true, type: "artist", externalId: not null } && Usable(id.externalId)).ToArray();
                return credited.Length == 0 || credited.Any(id => ServiceCatalog.Same(id.provider!, id.externalId!, artist.ProviderId, artist.ArtistId));
            }
        }

        async Task<T?> QuietlyAsync<T>(Func<Task<T?>> read) where T : class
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

    private static bool Fresh(SavedLink link, DateTimeOffset now) => link.ComparedAt is { } at && (link.Album != null || now - at < ComparedFor);

    /// <summary>
    /// Which of the names have a same-named artist among these on a service nothing ties yet and whose albums were not
    /// compared lately, so a background job is worth queueing. It reads only what is saved.
    /// </summary>
    internal async Task<IReadOnlyList<string>> UncomparedAsync(Guid owner, IReadOnlyCollection<string> names, IReadOnlyCollection<Artist> artists,
        CancellationToken token)
    {
        var found = artists.Where(artist => !string.IsNullOrWhiteSpace(artist.ExternalProvider) && !string.IsNullOrWhiteSpace(artist.ExternalId) &&
                Usable(artist.ExternalId) && CanProve(artist.ExternalProvider))
            .ToLookup(artist => FuzzyMatcher.NormalizeForMatching(artist.Name), StringComparer.Ordinal);
        var valid = names.Where(name => ValidName(name) && found.Contains(FuzzyMatcher.NormalizeForMatching(name))).Distinct(StringComparer.Ordinal).ToArray();
        if (valid.Length == 0) return [];
        var access = await libraryAccess.ResolveUserAsync(owner, token);
        if (access.Context == null || !access.Access.Succeeded) return [];
        await using var db = await factory.CreateDbContextAsync(token);
        var saved = await ReadSavedAsync(db, owner, access.Context, valid, token);
        var fixes = await FixesAsync(db, owner, access.Context, valid, token);
        var now = clock.UtcNow;
        return valid.Where(name =>
        {
            var links = saved.GetValueOrDefault(name) ?? [];
            var tied = Proof(links, fixes.GetValueOrDefault(name) ?? []).Songs.Select(link => ServiceCatalog.Of(link.ProviderId)).ToHashSet(StringComparer.Ordinal);
            return found[FuzzyMatcher.NormalizeForMatching(name)].Any(artist => !tied.Contains(ServiceCatalog.Of(artist.ExternalProvider!)) &&
                !links.Any(link => link.Key == ServiceCatalog.Key(artist.ExternalProvider!, artist.ExternalId!) && Fresh(link, now)));
        }).ToArray();
    }
}
