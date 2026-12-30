using allstarr.Core.ListeningHistory;
using System.Collections.Concurrent;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Music;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Providers.Apple;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using allstarr.Providers.MusicBrainz;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

public sealed record LibraryArtistLink(string ProviderId, string ArtistId);

/// <summary>Why service artists count as a library artist: shared songs, MusicBrainz or a person's answer. Songs are shared by
/// the same ISRC on both sides, or by an album with the same songs on it that both have, or that a service artist tied like this has.
/// <paramref name="Songs"/> are all links that need no person's answer.</summary>
public sealed record LibraryArtistProof(IReadOnlyList<LibraryArtistLink> Songs, IReadOnlyList<LibraryArtistFix> Fixes)
{
    /// <summary>Those of <see cref="Songs"/> that stand by an album's songs, with that album. The others stand by ISRCs.</summary>
    public IReadOnlyList<LibraryArtistAlbum> Albums { get; init; } = [];

    /// <summary>Those of <see cref="Songs"/> that stand only because MusicBrainz lists them as the artist's pages.</summary>
    public IReadOnlyList<LibraryArtistLink> MusicBrainz { get; init; } = [];

    /// <summary>The service artists that something else than another service artist ties, so they can speak for others.</summary>
    internal IReadOnlySet<string> Firsthand { get; init; } = new HashSet<string>();

    /// <summary>When MusicBrainz was last asked for the artist's pages; null when it has not answered yet.</summary>
    public DateTimeOffset? MusicBrainzAskedAt { get; init; }

    /// <summary>Why this service artist is linked, as apps are told: <c>fix</c>, <c>musicbrainz</c> or <c>songs</c>; null when it is not.</summary>
    internal string? By(string providerId, string artistId)
    {
        bool Is(string provider, string artist) => ServiceCatalog.Same(provider, artist, providerId, artistId);
        return Fixes.FirstOrDefault(fix => Is(fix.ProviderId, fix.ArtistId)) is { } answer ? answer.Same ? "fix" : null :
            MusicBrainz.Any(link => Is(link.ProviderId, link.ArtistId)) ? "musicbrainz" :
            Songs.Any(link => Is(link.ProviderId, link.ArtistId)) ? "songs" : null;
    }
}

/// <summary>The album whose songs show that a service artist is the library artist, titled as the library has it.</summary>
public sealed record LibraryArtistAlbum(string ProviderId, string ArtistId, string Title)
{
    /// <summary>For an album the library doesn't have: the service whose artist, tied to the library artist by itself, has it.</summary>
    public string? Via { get; init; }
}

/// <summary>A person's own answer for one service artist: the same artist as the library one, or not. Household fixes come from administrators.</summary>
public sealed record LibraryArtistFix(string ProviderId, string ArtistId, bool Same, bool Household);

public sealed partial class LibraryArtistIndex(IDbContextFactory<AllstarrDbContext> factory,
    IBackendLibraryAccessResolver libraryAccess, IPlatformClock clock, TrackMatchPlayableSearch search,
    IProtocolProviderGateway providers, ITrackIdentityService identities, IProviderRegistry? registry = null,
    EmptyServiceArtists? emptyArtists = null, ILogger<LibraryArtistIndex>? logger = null, IMusicBrainzCatalogClient? musicBrainz = null)
{
    // Older versions also saved ties for a shared album title (kind "library-artist-album-link"). They stay in the database
    // unread: many acts share a title, so it proves nothing.
    private const string IndexKind = "library-artist-index", BackfillKind = "library-artist-backfill", FixKind = "library-artist-fix";
    // Saved song links carry the rule they were worked out under. One saved under an earlier rule is not trusted, even
    // by reads that skip rechecking the songs, until it has been worked out again.
    internal const int SongRule = 6;
    private static readonly string SongRuleRevision = $"rule-{SongRule}:";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    // Song evidence of the last full pass per listener and name, with the fingerprint it was worked out for. Bounded,
    // since only the artists people are looking at need it.
    private const int KeptEvidence = 1024;
    private readonly ConcurrentDictionary<string, (string Fingerprint, LibraryArtistEvidence[] Evidence)> evidenceMemo = new(StringComparer.Ordinal);
    private sealed record Backfill(Guid JobId, Guid[] Tried, int Attempted);

    public async Task<IReadOnlyList<LibraryArtistLink>> ReadAsync(Guid owner, string name, CancellationToken token = default)
    {
        var (songs, fixes) = await ReadPartsAsync(owner, name, token);
        return Apply(songs, fixes);
    }

    /// <summary>The links shared songs prove, and the fixes people made on top of them, kept apart so apps can say which is which.</summary>
    public async Task<(IReadOnlyList<LibraryArtistLink> Songs, IReadOnlyList<LibraryArtistFix> Fixes)> ReadPartsAsync(Guid owner, string name,
        CancellationToken token = default)
    {
        var proof = await ReadProofAsync(owner, name, token);
        return (proof.Songs, proof.Fixes);
    }

    /// <summary>Song links and people's answers, each on its own, so apps can say why a link stands.</summary>
    public async Task<LibraryArtistProof> ReadProofAsync(Guid owner, string name, CancellationToken token = default)
    {
        if (!ValidName(name)) return new([], []);
        var access = await libraryAccess.ResolveUserAsync(owner, token);
        if (access.Context == null || !access.Access.Succeeded) return new([], []);
        await using var db = await factory.CreateDbContextAsync(token);
        // Links whose songs have not changed are read as saved, side by side. Links that need working out again are
        // worked out side by side too; only saving the next version takes its turn, so one slow artist holds no one up.
        var computed = (await ComputedAsync(db, owner, access, name, token, null, savedOnly: false, saveInTurn: true))!;
        return Proof(computed, (await FixesAsync(db, owner, access.Context, [name], token)).GetValueOrDefault(name) ?? []);
    }

    /// <summary>
    /// People's answers for several names in one read, keyed by the name as given; names nobody answered for are absent.
    /// Unlike <see cref="ReadProofAsync"/> it works out no song links, so a list of songs can check its artists cheaply.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<LibraryArtistFix>>> ReadFixesAsync(Guid owner,
        IReadOnlyCollection<string> names, CancellationToken token = default)
    {
        var valid = names.Where(ValidName).Distinct(StringComparer.Ordinal).ToArray();
        if (valid.Length == 0) return new Dictionary<string, IReadOnlyList<LibraryArtistFix>>(StringComparer.Ordinal);
        var access = await libraryAccess.ResolveUserAsync(owner, token);
        if (access.Context == null || !access.Access.Succeeded) return new Dictionary<string, IReadOnlyList<LibraryArtistFix>>(StringComparer.Ordinal);
        await using var db = await factory.CreateDbContextAsync(token);
        return await FixesAsync(db, owner, access.Context, valid, token);
    }

    /// <summary>
    /// Saves one person's answer for a service artist; null clears it. An administrator's answer applies to the whole
    /// household, anyone else's only to them, and a person's own answer wins over the household's.
    /// </summary>
    public async Task<bool> SetFixAsync(Guid owner, string name, string providerId, string artistId, bool? same, CancellationToken token = default)
        => await SetFixAsync(owner, name, providerId, artistId, same, null, token);

    public async Task<bool> SetFixAsync(Guid owner, string name, string providerId, string artistId, bool? same, bool? household,
        CancellationToken token = default)
    {
        if (!ValidName(name) || string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(artistId) || artistId.Length > 300) return false;
        var access = await libraryAccess.ResolveUserAsync(owner, token);
        if (access.Context == null || !access.Access.Succeeded) return false;
        var administrator = access.Context.Principal?.IsAdministrator == true;
        if (household == true && !administrator) return false;
        var shared = household ?? administrator;
        var provider = NormalizeProvider(providerId);
        var key = shared ? HouseholdKey(access.Context, name) : Key(access.Context, name);
        await Gate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var previous = shared ? await AllstarrSnapshots.LatestHouseholdAsync(db, FixKind, key, token) : await LatestAsync(db, owner, FixKind, key, token);
            var fixes = ParseFixes(previous?.PayloadJson, shared)
                .Where(fix => !(fix.ProviderId == provider && fix.ArtistId == artistId)).ToList();
            if (same is { } value) fixes.Add(new(provider, artistId, value, shared));
            // Versions count per person, so a household row continues this administrator's own numbering.
            var numbered = shared ? await LatestAsync(db, owner, FixKind, key, token) : previous;
            await SaveAsync(db, access.Context, FixKind, key, fixes.ToArray(), "fix", numbered, token);
            return true;
        }
        finally { Gate.Release(); }
    }

    // A "credit:" id is a placeholder for a song credit with no real artist behind it; it can't be opened or matched.
    private static bool Usable(string artistId) => !artistId.StartsWith("credit:", StringComparison.Ordinal);

    private static bool ValidName(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 300 && !name.Any(char.IsControl);

    // Fixes win over matched songs: "not the same" removes a link and "same" adds one.
    internal static IReadOnlyList<LibraryArtistLink> Apply(IReadOnlyList<LibraryArtistLink> songs, IReadOnlyList<LibraryArtistFix> fixes)
    {
        if (fixes.Count == 0) return songs;
        // An answer about an artist covers that artist on each of its service's sources.
        var refused = fixes.Where(fix => !fix.Same).Select(fix => ServiceCatalog.Key(fix.ProviderId, fix.ArtistId)).ToHashSet(StringComparer.Ordinal);
        return songs.Where(link => !refused.Contains(ServiceCatalog.Key(link.ProviderId, link.ArtistId)))
            .Concat(fixes.Where(fix => fix.Same).Select(fix => new LibraryArtistLink(fix.ProviderId, fix.ArtistId)))
            .Distinct().ToArray();
    }

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<LibraryArtistFix>>> FixesAsync(AllstarrDbContext db, Guid owner,
        ProtocolExecutionContext context, IReadOnlyCollection<string> names, CancellationToken token)
    {
        var personal = names.ToDictionary(name => name, name => Key(context, name), StringComparer.Ordinal);
        var shared = names.ToDictionary(name => name, name => HouseholdKey(context, name), StringComparer.Ordinal);
        var saved = await AllstarrSnapshots.LatestPayloadsAsync(db, owner, FixKind, personal.Values, shared.Values, token);
        var result = new Dictionary<string, IReadOnlyList<LibraryArtistFix>>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var mine = ParseFixes(saved.GetValueOrDefault(personal[name]), false);
            var house = ParseFixes(saved.GetValueOrDefault(shared[name]), true)
                .Where(fix => !mine.Any(own => own.ProviderId == fix.ProviderId && own.ArtistId == fix.ArtistId));
            var fixes = mine.Concat(house).ToArray();
            if (fixes.Length > 0) result[name] = fixes;
        }
        return result;
    }

    private static IReadOnlyList<LibraryArtistFix> ParseFixes(string? payload, bool household)
    {
        if (payload == null) return [];
        try { return (JsonSerializer.Deserialize<LibraryArtistFix[]>(payload) ?? []).Select(fix => fix with { Household = household }).ToArray(); }
        catch (JsonException) { return []; }
    }

    private static string HouseholdKey(ProtocolExecutionContext context, string name) => CanonicalCatalogKeys.Hash(JsonSerializer.Serialize(new
    {
        context.Protocol,
        context.BackendInstanceId,
        Household = true,
        Name = FuzzyMatcher.NormalizeForMatching(name)
    }));

    private async Task<IReadOnlyList<SavedLink>> ComputedAsync(AllstarrDbContext db, Guid owner, BackendLibraryAccessContext access,
        string name, CancellationToken token, List<LibraryArtistEvidence>? evidence = null) =>
        (await ComputedAsync(db, owner, access, name, token, evidence, savedOnly: false))!;

    /// <summary>
    /// With <paramref name="savedOnly"/>, the saved links while the songs behind them are unchanged, and null once they are
    /// not. <paramref name="known"/> are the artist's library songs when the caller has read them already.
    /// </summary>
    private async Task<IReadOnlyList<SavedLink>?> ComputedAsync(AllstarrDbContext db, Guid owner, BackendLibraryAccessContext access,
        string name, CancellationToken token, List<LibraryArtistEvidence>? evidence, bool savedOnly, bool saveInTurn = false,
        LibraryTrackRecord[]? known = null)
    {
        var tracks = known ?? await TracksAsync(db, access, name, token);
        var links = await ServiceLinksAsync(db, owner, tracks, token);
        // Callers resolve access first and stop when it has no context.
        var context = access.Context!;
        var snapshots = StoredSongs(db, owner, context, links);
        var current = await NewestAsync(snapshots, token);
        var fingerprint = Fingerprint(tracks, links, current);
        var key = Key(context, name);
        var remembered = $"{owner:N}|{key}";
        var previous = await LatestAsync(db, owner, IndexKind, key, token);
        if (previous?.ProviderRevision == fingerprint)
        {
            if (evidence == null) return ParseLinks(previous.PayloadJson);
            // The songs are as they were when their evidence was last worked out, so it still stands.
            if (evidenceMemo.TryGetValue(remembered, out var kept) && kept.Fingerprint == fingerprint)
            {
                evidence.AddRange(kept.Evidence);
                return ParseLinks(previous.PayloadJson);
            }
        }
        if (savedOnly) return null;
        var metadata = await snapshots.Where(item => current.Contains(item.Id)).ToArrayAsync(token);
        var (result, found) = CountVotes(Votes(tracks, links, metadata, name), tracks);
        evidence?.AddRange(found);
        // Albums that proved an artist keep doing so while the library still has their songs; the services are not asked
        // again here, and neither is MusicBrainz. The rest of what was compared is compared anew, now that the songs have changed.
        SavedLink[] WithAlbums(ExternalMetadataSnapshotRecord? saved) => saved?.ProviderRevision.StartsWith(SongRuleRevision, StringComparison.Ordinal) == true
            ? [.. result, .. Standing(ParseLinks(saved.PayloadJson), tracks, name, result, found), .. StandingPages(ParseLinks(saved.PayloadJson), tracks, name)]
            : [.. result];
        if (evidenceMemo.Count >= KeptEvidence && !evidenceMemo.ContainsKey(remembered))
            evidenceMemo.TryRemove(evidenceMemo.Keys.First(), out _);
        evidenceMemo[remembered] = (fingerprint, found.ToArray());
        if (previous?.ProviderRevision != fingerprint)
        {
            SavedLink[] worked;
            if (!saveInTurn) await SaveAsync(db, context, IndexKind, key, worked = WithAlbums(previous), fingerprint, previous, token);
            else
            {
                using (RequestTiming.Current?.Stage("lock")) await Gate.WaitAsync(token);
                try
                {
                    // Another read may have saved the same answer while this one worked it out.
                    var latest = await LatestAsync(db, owner, IndexKind, key, token);
                    if (latest?.ProviderRevision == fingerprint)
                        return ParseLinks(latest.PayloadJson);
                    await SaveAsync(db, context, IndexKind, key, worked = WithAlbums(latest), fingerprint, latest, token);
                }
                finally { Gate.Release(); }
            }
            return worked;
        }
        return ParseLinks(previous.PayloadJson);
    }

    // The service songs that the artist's library songs are linked to and that this person may use.
    private static async Task<ProviderTrackIdentityRecord[]> ServiceLinksAsync(AllstarrDbContext db, Guid owner,
        LibraryTrackRecord[] tracks, CancellationToken token)
    {
        var recordings = tracks.Select(item => item.CanonicalRecordingId).OfType<Guid>().Distinct().ToArray();
        return (await db.ProviderTrackIdentities.AsNoTracking().Where(item =>
            recordings.Contains(item.CanonicalRecordingId) && item.ResourceKind == ProviderResourceKind.Track &&
            (item.Scope == ProviderIdentityScope.Catalog || db.ProviderAccounts.Any(account =>
                account.Id == item.ProviderAccountId && account.Enabled && (account.OwnerUserId == null || account.OwnerUserId == owner))))
            .ToArrayAsync(token)).Where(CatalogIdentityPolicy.IsPlaybackEligible).OrderBy(item => item.Id).ToArray();
    }

    private static IQueryable<ExternalMetadataSnapshotRecord> StoredSongs(AllstarrDbContext db, Guid owner,
        ProtocolExecutionContext context, ProviderTrackIdentityRecord[] links)
    {
        var providerIds = links.Select(item => item.ProviderId).Distinct().ToArray();
        var hashes = links.Select(item => item.ExternalIdHash).Distinct().ToArray();
        var publicLinks = links.Where(item => item.Scope == ProviderIdentityScope.Catalog).Select(item => item.Id).ToArray();
        var protocol = context.Protocol.ToString().ToLowerInvariant();
        return db.ExternalMetadataSnapshots.AsNoTracking().Where(item =>
            (item.OwnerUserId == owner && item.Protocol == protocol && item.BackendInstanceId == context.BackendInstanceId &&
                item.BackendPrincipalId == context.VerifiedBackendPrincipalId || item.ProviderAccountId == null &&
                item.ProviderTrackIdentityId != null && publicLinks.Contains(item.ProviderTrackIdentityId.Value)) &&
            providerIds.Contains(item.ProviderId) && hashes.Contains(item.ExternalIdHash) &&
            (item.ResourceKind == "track" || item.ResourceKind == "playback-metadata") &&
            (item.ProviderAccountId == null || db.ProviderAccounts.Any(account => account.Id == item.ProviderAccountId &&
                account.Enabled && (account.OwnerUserId == null || account.OwnerUserId == owner))));
    }

    // The newest stored copy of each service song, by id, without reading what the copies hold.
    private static async Task<Guid[]> NewestAsync(IQueryable<ExternalMetadataSnapshotRecord> snapshots, CancellationToken token)
    {
        var stamps = await snapshots.Select(item => new
        {
            item.Id,
            item.ProviderId,
            item.ExternalIdHash,
            item.ProviderAccountId,
            item.ResourceKind,
            item.RetrievedAt,
            item.SnapshotVersion
        }).ToArrayAsync(token);
        return stamps.GroupBy(item => (item.ProviderId, item.ExternalIdHash, item.ProviderAccountId, item.ResourceKind))
            .Select(group => group.OrderByDescending(item => item.RetrievedAt).ThenByDescending(item => item.SnapshotVersion).First().Id)
            .Order().ToArray();
    }

    // Saved links stand while this is unchanged, so a new or renamed field here makes every artist be worked out again.
    private static string Fingerprint(LibraryTrackRecord[] tracks, ProviderTrackIdentityRecord[] links, Guid[] snapshots) =>
        SongRuleRevision + CanonicalCatalogKeys.Hash(JsonSerializer.Serialize(new
        {
            Rule = SongRule,
            Tracks = tracks.Select(item => new { item.Id, item.CanonicalRecordingId, item.Artist, item.AlbumArtist, Isrc = item.Isrc ?? item.FileIsrc, item.Revision }),
            Links = links.Select(item => new
            {
                item.Id,
                item.CanonicalRecordingId,
                item.ProviderAccountId,
                item.Revision,
                item.ProviderId,
                item.ExternalIdHash,
                item.Scope,
                item.Verification,
                item.VerificationMethod
            }),
            Snapshots = snapshots
        }));

    private readonly record struct Vote(string Provider, Guid Recording, string[] Artists, bool Named, string Name);

    // Which of a service's artists each shared song names. A service song shares a library song only when it reports the
    // library's own ISRC: title, artist and length alone can agree for the songs of two namesakes.
    private List<Vote> Votes(LibraryTrackRecord[] tracks, ProviderTrackIdentityRecord[] links,
        ExternalMetadataSnapshotRecord[] metadata, string name)
    {
        var soloRecordings = tracks.Where(item => FuzzyMatcher.NormalizeForMatching(item.Artist) == FuzzyMatcher.NormalizeForMatching(name))
            .Select(item => item.CanonicalRecordingId).OfType<Guid>().ToHashSet();
        var libraryIsrcs = tracks.Where(item => item.CanonicalRecordingId != null && TrackIdentityService.LibraryIsrc(item) != null)
            .ToLookup(item => item.CanonicalRecordingId!.Value, item => TrackIdentityService.LibraryIsrc(item)!);
        var votes = new List<Vote>();
        foreach (var link in links)
        {
            foreach (var snapshot in metadata.Where(item => item.ProviderId == link.ProviderId && item.ExternalIdHash == link.ExternalIdHash &&
                (item.ProviderTrackIdentityId == null || item.ProviderTrackIdentityId == link.Id) &&
                (link.Scope == ProviderIdentityScope.Catalog || item.ProviderAccountId == link.ProviderAccountId))
                .OrderByDescending(item => item.RetrievedAt).ThenByDescending(item => item.SnapshotVersion))
            {
                Song? song;
                try { song = TrackIdentityService.ReadDisplaySong(snapshot.PayloadJson, link.ProviderId, "stored"); }
                catch (JsonException) { continue; }
                var artists = ArtistIds(song, link.ProviderId, name, soloRecordings.Contains(link.CanonicalRecordingId));
                if (artists.Ids.Length == 0) continue;
                // The newest readable copy speaks for the service's song, whether or not it has a vote.
                if (TrackIdentityService.NormalizeLibraryIsrc(song!.Isrc) is { } isrc && libraryIsrcs[link.CanonicalRecordingId].Contains(isrc))
                    votes.Add(new(NormalizeProvider(link.ProviderId), link.CanonicalRecordingId, artists.Ids, artists.Named, artists.Name));
                break;
            }
        }
        return votes;
    }

    // The artist most of the shared songs name at each service, and the evidence for every artist they name.
    private static (List<SavedLink> Links, List<LibraryArtistEvidence> Evidence) CountVotes(List<Vote> votes, LibraryTrackRecord[] tracks)
    {
        var result = new List<SavedLink>();
        var found = new List<LibraryArtistEvidence>();
        foreach (var provider in votes.GroupBy(item => item.Provider))
        {
            // A song linked to several of the service's artists counts against the majority but votes for none.
            var songs = provider.GroupBy(item => item.Recording).Select(group => (
                Recording: group.Key,
                Ids: group.SelectMany(item => item.Artists).Distinct(StringComparer.Ordinal).ToArray(),
                Named: group.Any(item => item.Named))).ToArray();
            foreach (var artist in provider.SelectMany(vote => vote.Artists).Distinct(StringComparer.Ordinal))
            {
                var shared = songs.Where(song => song.Ids.Length == 1 && song.Ids[0] == artist).ToArray();
                var recordingsShared = shared.Select(song => song.Recording).ToHashSet();
                found.Add(new(provider.Key, artist, provider.First(vote => vote.Artists.Contains(artist)).Name, shared.Length,
                    tracks.Where(track => track.CanonicalRecordingId is { } recording && recordingsShared.Contains(recording))
                        .DistinctBy(track => track.CanonicalRecordingId).Take(5).Select(track => track.Title).ToArray(), shared.Any(vote => vote.Named)));
            }
            var best = songs.Where(song => song.Ids.Length == 1).GroupBy(song => song.Ids[0])
                .OrderByDescending(group => group.Count()).FirstOrDefault();
            if (best == null) continue;
            // One song is enough when the service credits the library's own name; a differently credited artist needs two.
            var needed = best.Any(song => song.Named) ? 1 : 2;
            if (best.Count() >= needed && best.Count() * 2 > songs.Length) result.Add(new(provider.Key, best.Key));
        }
        return (result, found);
    }

    // The last saved links for each name, without rechecking the songs behind them, for hot paths such as search.
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<LibraryArtistLink>>> ReadSavedAsync(Guid owner,
        IReadOnlyCollection<string> names, CancellationToken token = default)
    {
        var result = new Dictionary<string, IReadOnlyList<LibraryArtistLink>>(StringComparer.Ordinal);
        var valid = names.Where(name => !string.IsNullOrWhiteSpace(name) && name.Length <= 300 && !name.Any(char.IsControl))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (valid.Length == 0) return result;
        var access = await libraryAccess.ResolveUserAsync(owner, token);
        if (access.Context == null || !access.Access.Succeeded) return result;
        await using var db = await factory.CreateDbContextAsync(token);
        var saved = await ReadSavedAsync(db, owner, access.Context, valid, token);
        var fixes = await FixesAsync(db, owner, access.Context, valid, token);
        foreach (var name in valid.Where(name => saved.ContainsKey(name) || fixes.ContainsKey(name)))
        {
            var proof = Proof(saved.GetValueOrDefault(name) ?? [], fixes.GetValueOrDefault(name) ?? []);
            result[name] = Apply(proof.Songs, proof.Fixes);
        }
        return result;
    }

    private static async Task<Dictionary<string, IReadOnlyList<SavedLink>>> ReadSavedAsync(AllstarrDbContext db, Guid owner,
        ProtocolExecutionContext context, IReadOnlyCollection<string> names, CancellationToken token)
    {
        var result = new Dictionary<string, IReadOnlyList<SavedLink>>(StringComparer.Ordinal);
        var keys = names.ToDictionary(name => name, name => Key(context, name), StringComparer.Ordinal);
        var hashes = keys.Values.Distinct(StringComparer.Ordinal).ToArray();
        var saved = (await db.ExternalMetadataSnapshots.AsNoTracking().Where(item => item.OwnerUserId == owner &&
                item.ProviderId == "allstarr" && item.ResourceKind == IndexKind && hashes.Contains(item.ExternalIdHash))
            .Select(item => new { item.ExternalIdHash, item.SnapshotVersion, item.ProviderRevision, item.PayloadJson }).ToArrayAsync(token))
            .GroupBy(item => item.ExternalIdHash, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.MaxBy(item => item.SnapshotVersion)!, StringComparer.Ordinal);
        foreach (var (name, key) in keys)
        {
            // Links saved under an earlier rule read as never checked until a full read works them out again.
            if (!saved.TryGetValue(key, out var latest) || !latest.ProviderRevision.StartsWith(SongRuleRevision, StringComparison.Ordinal)) continue;
            try { result[name] = ParseLinks(latest.PayloadJson); }
            catch (JsonException) { }
        }
        return result;
    }

    /// <summary>How many of the artist's library songs have an ISRC, the only ones a service's song can be matched by.</summary>
    public async Task<int> SongsWithIsrcAsync(Guid owner, string name, CancellationToken token)
    {
        var access = await libraryAccess.ResolveUserAsync(owner, token);
        if (access.Context == null || !access.Access.Succeeded) return 0;
        await using var db = await factory.CreateDbContextAsync(token);
        return (await TracksAsync(db, access, name, token)).Count(item => TrackIdentityService.LibraryIsrc(item) != null);
    }

    // The daily release job visits followed artists first. Continuations share the five-song allowance.
    public async Task<int> BackfillAsync(Guid owner, string name, Guid jobId, CancellationToken token)
    {
        if ((await ReadAsync(owner, name, token)).Count > 0) return 0;
        var access = await libraryAccess.ResolveUserAsync(owner, token);
        if (access.Context == null || !access.Access.Succeeded) return 0;
        await using var db = await factory.CreateDbContextAsync(token);
        var context = new ProtocolExecutionContext(access.Context.Protocol, access.Context.BackendInstanceId,
            access.Context.VerifiedBackendPrincipalId, access.Context.Principal, "library-artist-link", clock.UtcNow.AddMinutes(10), token);
        var key = Key(context, name);
        var previous = await LatestAsync(db, owner, BackfillKind, key, token);
        var state = previous == null ? new Backfill(jobId, [], 0) : JsonSerializer.Deserialize<Backfill>(previous.PayloadJson)!;
        // Only a song with an ISRC tag can show that a service's song is the library's, so only those are matched.
        var tracks = (await TracksAsync(db, access, name, token)).Where(item => TrackIdentityService.LibraryIsrc(item) != null).ToArray();
        var tried = state.Tried.ToHashSet();
        var attempted = state.JobId == jobId ? state.Attempted : 0;
        if (state.JobId != jobId && tracks.All(item => tried.Contains(item.Id))) tried.Clear();
        var selected = tracks.Where(item => !tried.Contains(item.Id)).DistinctBy(item => item.CanonicalRecordingId ?? item.Id)
            .Take(Math.Max(0, 5 - attempted)).ToArray();
        using var traffic = new HistoryRequestBudget();
        var failures = new Dictionary<string, int>();
        var count = 0;
        foreach (var track in selected)
        {
            tried.Add(track.Id);
            await SaveAsync(db, context, BackfillKind, key, new Backfill(jobId, tried.ToArray(), ++attempted), "1", previous, token);
            previous = await LatestAsync(db, owner, BackfillKind, key, token);
            count++;
            var isExplicit = track.CanonicalRecordingId is { } canonical ? await db.CanonicalRecordings.AsNoTracking()
                .Where(item => item.Id == canonical).Select(item => item.IsExplicit).SingleOrDefaultAsync(token) : null;
            var source = new ExternalTrackMatchSnapshot(track.Id.ToString(), "allstarr", track.BackendItemId,
                track.Title, track.Artist, track.Album, track.AlbumArtist, track.DurationMilliseconds,
                TrackIdentityService.LibraryIsrc(track), track.MusicBrainzRecordingId, isExplicit, track.CanonicalRecordingId);
            var scope = new TrackMatchScope(owner, context.BackendInstanceId, null, 1, 1, access.Access.LibraryIds.ToHashSet());
            var outcome = await search.MatchImportedHistoryAsync(context, source, scope, token, failures);
            if (!outcome.IsSuccess) break;
            var match = outcome.RequireValue();
            if (match.Decision.State != TrackMatchReviewState.Accepted || match.Decision.RequiresReview || match.SelectedExternal is not { } song) continue;
            await providers.RememberTrackAsync(context, $"ext-{song.ExternalProvider}-song-{song.ExternalId}");
            await identities.LinkLibraryRecordingsAsync(context.RequireActor(), context.CorrelationId,
                libraryTrackId: track.Id, cancellationToken: token);
            if ((await ReadAsync(owner, name, token)).Count > 0) break;
        }
        return count;
    }

    private static async Task<LibraryTrackRecord[]> TracksAsync(AllstarrDbContext db, BackendLibraryAccessContext access, string name, CancellationToken token)
    {
        var trimmed = name.Trim();
        var lower = trimmed.ToLowerInvariant();
        return (await LibraryTrackAccess.Query(db, access).Where(item => item.Artist.Contains(trimmed) || item.Artist.ToLower().Contains(lower) ||
                item.AlbumArtist != null && (item.AlbumArtist.Contains(trimmed) || item.AlbumArtist.ToLower().Contains(lower)))
            .OrderBy(item => item.Id).ToArrayAsync(token))
            .Where(item => new[] { item.Artist, item.AlbumArtist ?? "" }.Concat(FuzzyMatcher.SplitCredits(item.Artist))
                .Concat(FuzzyMatcher.SplitCredits(item.AlbumArtist ?? ""))
                .Any(credit => FuzzyMatcher.NormalizeForMatching(credit) == FuzzyMatcher.NormalizeForMatching(name))).ToArray();
    }

    private (string[] Ids, bool Named, string Name) ArtistIds(Song? song, string provider, string name, bool allowSingleArtist)
    {
        if (song == null) return ([], false, name);
        var named = song.Artists.Select((artist, index) => (Name: artist, Id: song.ArtistIds.ElementAtOrDefault(index)))
            .Where(item => FuzzyMatcher.NormalizeForMatching(item.Name) == FuzzyMatcher.NormalizeForMatching(name))
            .Select(item => item.Id).Concat(song.AlbumArtists.Where(artist =>
                FuzzyMatcher.NormalizeForMatching(artist.Name) == FuzzyMatcher.NormalizeForMatching(name)).Select(artist => artist.Id))
            .OfType<string>().Where(id => !string.IsNullOrWhiteSpace(id)).ToArray();
        var ids = named.Length > 0 ? named : song.ArtistIds.Append(song.ArtistId ?? "").Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToArray();
        if (named.Length == 0 && (!allowSingleArtist || ids.Length != 1 || song.Artists.Count != 1)) return ([], false, name);
        // A lone credit can carry its id outside the artist list; the name it shows still counts.
        var sameName = named.Length > 0 || song.Artists.Count == 1 &&
            FuzzyMatcher.NormalizeForMatching(song.Artists[0]) == FuzzyMatcher.NormalizeForMatching(name);
        return (ids.Select(ArtistId).OfType<string>().Distinct(StringComparer.Ordinal).ToArray(), sameName, sameName ? name : song.Artist);

        string? ArtistId(string id)
        {
            if (!id.StartsWith("ext-", StringComparison.Ordinal)) return Usable(id) ? id : null;
            const string marker = "-artist-";
            var at = id.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (at <= 4 || NormalizeProvider(id[4..at]) != NormalizeProvider(provider)) return null;
            var value = id[(at + marker.Length)..];
            return !string.IsNullOrWhiteSpace(value) && Usable(value) ? value : null;
        }
    }

    private string NormalizeProvider(string provider) => registry?.ResolveProviderId(AppleMusicClient.NormalizeProviderId(provider)) ??
        AppleMusicClient.NormalizeProviderId(provider);

    private static string Key(ProtocolExecutionContext context, string name) => CanonicalCatalogKeys.Hash(JsonSerializer.Serialize(new
    {
        context.Protocol,
        context.BackendInstanceId,
        context.VerifiedBackendPrincipalId,
        Name = FuzzyMatcher.NormalizeForMatching(name)
    }));

    private static Task<ExternalMetadataSnapshotRecord?> LatestAsync(AllstarrDbContext db, Guid owner, string kind, string key, CancellationToken token) =>
        AllstarrSnapshots.LatestAsync(db, owner, kind, key, token);

    private Task SaveAsync<T>(AllstarrDbContext db, ProtocolExecutionContext context, string kind, string key, T payload,
        string revision, ExternalMetadataSnapshotRecord? previous, CancellationToken token) =>
        AllstarrSnapshots.SaveAsync(db, context, kind, key, payload, revision, previous, clock.UtcNow, token);
}
