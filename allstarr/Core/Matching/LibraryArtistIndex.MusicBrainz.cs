using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Jobs;
using allstarr.Core.Storage;
using allstarr.Services.Common;
using allstarr.Services.MusicBrainz;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

// MusicBrainz lists an artist's pages on the streaming services, put there by people who checked them. The artist is the one
// the library's own files name by its MusicBrainz id, or the one MusicBrainz lists an already tied service artist for. A
// name is never looked up: many acts share one.
public sealed partial class LibraryArtistIndex
{
    /// <summary>How pages are read from MusicBrainz. Artists asked about under an earlier rule are asked about again.</summary>
    internal const int PageRule = 1;
    /// <summary>How long what MusicBrainz said stands before it is asked again.</summary>
    internal static readonly TimeSpan PagesFor = TimeSpan.FromDays(30);
    private const string MusicBrainzId = "musicbrainz", NoArtist = "-";
    private const int AskedTies = 4;
    // "Various Artists" is an artist in MusicBrainz and nobody in particular.
    private const string VariousArtists = "89ad4ac3-39f7-470e-963a-56509c546377";

    // One entry of the saved row says when MusicBrainz was asked, and about which artist.
    private static bool IsAsked(SavedLink link) => link is { ProviderId: MusicBrainzId, ComparedAt: not null };

    /// <summary>
    /// Saves which service artists MusicBrainz lists as the library artist's pages. A page it lists for another artist too
    /// joins nothing. With <paramref name="onlyDue"/> it asks only when no artist was found yet or the answer is old.
    /// False when MusicBrainz could not answer, so it is worth asking again soon.
    /// </summary>
    public async Task<bool> ProveByMusicBrainzAsync(Guid owner, string name, CancellationToken token, bool onlyDue = false)
    {
        if (musicBrainz == null || !ValidName(name)) return true;
        var access = await libraryAccess.ResolveUserAsync(owner, token);
        if (access.Context == null || !access.Access.Succeeded) return true;
        await using var db = await factory.CreateDbContextAsync(token);
        var tracks = await TracksAsync(db, access, name, token);
        var saved = (await ComputedAsync(db, owner, access, name, token, null, savedOnly: false, saveInTurn: true, known: tracks))!;
        var now = clock.UtcNow;
        var asked = saved.FirstOrDefault(link => IsAsked(link) && link.Rule == PageRule && now - link.ComparedAt < PagesFor);
        if (onlyDue && asked != null && asked.ArtistId != NoArtist) return true;
        var fixes = (await FixesAsync(db, owner, access.Context, [name], token)).GetValueOrDefault(name) ?? [];
        var (act, several) = LibraryMusicBrainz(tracks, name);
        if (several) return true;
        string? via = null;
        SavedLink[] pages = [];
        try
        {
            if (act == null)
            {
                // Without a tied artist, or with MusicBrainz turned off, there is nothing to ask and so nothing to save.
                if (await ByTiesAsync(Proof(saved, fixes), token) is not { } named) return true;
                (act, via) = named;
            }
            if (act != null)
            {
                if (await PagesAsync(act, token) is not { } listed) return true;
                var sources = await CandidatesAsync(db, access.Context, name, token);
                pages = [.. listed.Select(key => Source(key, sources)).OfType<LibraryArtistLink>()
                    .Select(link => new SavedLink(link.ProviderId, link.ArtistId) { MusicBrainz = act, Via = via, ComparedAt = now })];
            }
        }
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
        {
            logger?.LogDebug("Reading an artist's pages from MusicBrainz failed ({ErrorType})", error.GetType().Name);
            return error is MusicBrainzLookupException { Retryable: false };
        }
        // The same answer again changes nothing that is worth another saved version.
        if (asked != null && asked.ArtistId == (act ?? NoArtist) && Same(saved.Where(link => link.MusicBrainz != null), pages)) return true;
        await Gate.WaitAsync(token);
        try
        {
            var key = Key(access.Context, name);
            var latest = await LatestAsync(db, owner, IndexKind, key, token);
            if (latest?.ProviderRevision.StartsWith(SongRuleRevision, StringComparison.Ordinal) != true) return true;
            await SaveAsync(db, access.Context, IndexKind, key, ParseLinks(latest.PayloadJson).Where(link => link.MusicBrainz == null && !IsAsked(link))
                .Append(new SavedLink(MusicBrainzId, act ?? NoArtist) { ComparedAt = now, Rule = PageRule, Via = via }).Concat(pages).ToArray(),
                latest.ProviderRevision, latest, token);
        }
        finally { Gate.Release(); }
        return true;

        static bool Same(IEnumerable<SavedLink> before, IEnumerable<SavedLink> after) =>
            before.Select(link => (link.ProviderId, link.ArtistId, link.MusicBrainz, link.Via)).ToHashSet()
                .SetEquals(after.Select(link => (link.ProviderId, link.ArtistId, link.MusicBrainz, link.Via)));
    }

    // The MusicBrainz artist that the library's own files name: every song by the artist alone and every album it leads that
    // carries an id has to carry the same one. Several mean that the library has two acts under this name.
    private static (string? Id, bool Several) LibraryMusicBrainz(LibraryTrackRecord[] tracks, string name)
    {
        var key = FuzzyMatcher.NormalizeForMatching(name);
        var ids = tracks.Where(track => FuzzyMatcher.NormalizeForMatching(track.Artist) == key).Select(track => track.MusicBrainzArtistId)
            .Concat(tracks.Where(track => FuzzyMatcher.NormalizeForMatching(track.AlbumArtist ?? "") == key).Select(AlbumArtistId))
            .Select(MusicBrainzService.NormalizeMbid).OfType<string>().Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return ids is [not VariousArtists and var id] ? (id, false) : (null, ids.Length > 0);

        static string? AlbumArtistId(LibraryTrackRecord track)
        {
            try { return JsonSerializer.Deserialize<Dictionary<string, string>>(track.ProviderIdsJson)?.GetValueOrDefault("musicbrainzalbumartist"); }
            catch (JsonException) { return null; }
        }
    }

    // The artist MusicBrainz lists the already tied service artists for, when they all lead to the same one, and the tied
    // artist that says so: the pages stand only as long as that tie does. Null when nobody was asked.
    private async Task<(string? Id, string? Via)?> ByTiesAsync(LibraryArtistProof proof, CancellationToken token)
    {
        var ties = Apply(proof.Songs, proof.Fixes).Where(link => CanProve(link.ProviderId))
            .Select(link => (Key: ServiceCatalog.Key(link.ProviderId, link.ArtistId), Addresses: ServiceArtistPages.Addresses(link.ProviderId, link.ArtistId)))
            .Where(tie => proof.Firsthand.Contains(tie.Key) && tie.Addresses.Count > 0).DistinctBy(tie => tie.Key, StringComparer.Ordinal)
            .Take(AskedTies).ToArray();
        if (ties.Length == 0 || await musicBrainz!.LookupAddressArtistsAsync([.. ties.SelectMany(tie => tie.Addresses)], token) is not { } listed)
            return null;
        var artists = ties.Select(tie => (tie.Key, Artists: tie.Addresses.SelectMany(address => listed.GetValueOrDefault(address) ?? [])
            .Distinct(StringComparer.Ordinal).ToArray())).Where(tie => tie.Artists.Length == 1).ToArray();
        return artists.Length > 0 && artists.All(tie => tie.Artists[0] == artists[0].Artists[0]) && artists[0].Artists[0] != VariousArtists
            ? (artists[0].Artists[0], artists[0].Key) : (null, null);
    }

    // The service artists listed as this artist's pages, without a page that is listed for somebody else as well. Null when
    // MusicBrainz is turned off.
    private async Task<IReadOnlyList<string>?> PagesAsync(string act, CancellationToken token)
    {
        if (await musicBrainz!.LookupArtistAddressesAsync(act, token) is not { } artist) return null;
        var pages = artist.Addresses.Select(address => (Address: address, Key: ServiceArtistPages.Key(address)))
            .Where(page => page.Key != null).Take(MusicBrainzService.AddressesPerLookup).ToArray();
        if (pages.Length == 0) return [];
        if (await musicBrainz.LookupAddressArtistsAsync([.. pages.Select(page => page.Address)], token) is not { } listed) return null;
        return pages.GroupBy(page => page.Key!, StringComparer.Ordinal)
            .Where(page => page.SelectMany(item => listed.GetValueOrDefault(item.Address) ?? []).All(other => other == artist.ArtistId))
            .Select(page => page.Key).ToArray();
    }

    // The page as a source spells it: one a search already found, or else one of the service's sources here.
    private LibraryArtistLink? Source(string key, IReadOnlyList<LibraryArtistEvidence> candidates)
    {
        if (candidates.FirstOrDefault(item => ServiceCatalog.Key(item.ProviderId, item.ArtistId) == key) is { } seen)
            return new(NormalizeProvider(seen.ProviderId), seen.ArtistId);
        var service = key[..key.IndexOf(':')];
        var source = registry?.FindByCapability(ProviderCapabilityKind.Metadata).Where(item => ServiceCatalog.Of(item.Id) == service)
            .OrderBy(item => item.Origin == ProviderOrigin.Extension).ThenBy(item => item.Id, StringComparer.Ordinal).FirstOrDefault();
        return source == null ? null : new(source.Id, ServiceCatalog.IdAt(source.Id, source.Id, key));
    }

    /// <summary>
    /// What MusicBrainz said, kept while it is about the artist the library's files name now. Pages that stand by a tied
    /// artist stay as they are: reading them checks that tie.
    /// </summary>
    private static IEnumerable<SavedLink> StandingPages(IReadOnlyList<SavedLink> saved, LibraryTrackRecord[] tracks, string name)
    {
        var said = saved.Where(link => link.MusicBrainz != null || IsAsked(link)).ToArray();
        if (said.Length == 0) return [];
        var (act, several) = LibraryMusicBrainz(tracks, name);
        return several ? [] : said.Where(link => act != null ? (link.MusicBrainz ?? link.ArtistId) == act : link.Via != null || link.ArtistId == NoArtist);
    }

    /// <summary>
    /// Whether a job that compares this artist has yet to start or, for <paramref name="now"/>, is under way or was asked for
    /// within the last minute: behind a long queue nobody should wait for it. One that waits to ask MusicBrainz again has
    /// done the rest and doesn't count.
    /// </summary>
    internal async Task<bool> HasJobAsync(Guid owner, string keyPrefix, bool now, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var soon = clock.UtcNow.AddSeconds(15);
        var since = now ? clock.UtcNow.AddMinutes(-1) : DateTimeOffset.MinValue;
        var scope = DurableJobQueue.CreateUserScopeKey(owner);
        return await db.Jobs.AsNoTracking().AnyAsync(job => job.ScopeKey == scope && job.Type == LibraryArtistLinks.JobType &&
            job.IdempotencyKey.StartsWith(keyPrefix) && (now && job.State == DurableJobState.Running ||
                (job.State == DurableJobState.Pending || job.State == DurableJobState.RetryScheduled) && job.AvailableAt <= soon && job.AvailableAt >= since), token);
    }
}
