using System.Collections.Concurrent;
using System.Text.Json;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

/// <summary>
/// What the songs say about one service artist. A shared song is one whose library copy and service song report the
/// same ISRC; <paramref name="SharedSongs"/> counts those credited to this artist alone.
/// </summary>
public sealed record LibraryArtistEvidence(string ProviderId, string ArtistId, string Name, int SharedSongs,
    IReadOnlyList<string> SongTitles, bool SameName)
{
    public string Reason => SharedSongs == 0 ? SameName ? "same name, no shared songs" : "song credits disagree" :
        $"{(SameName ? "same name" : "name differs")}, {SharedSongs} shared song{(SharedSongs == 1 ? "" : "s")}" +
        (!SameName && SharedSongs < 2 ? " (needs 2)" : " (no majority of shared songs)");
}

public sealed record LibraryArtistReviewParts(IReadOnlyList<LibraryArtistLink> Songs, IReadOnlyList<LibraryArtistFix> Fixes,
    IReadOnlyList<LibraryArtistEvidence> Candidates, IReadOnlyList<LibraryArtistEvidence> Evidence, DateTimeOffset? CheckedAt);

public sealed partial class LibraryArtistIndex
{
    private const string CandidateKind = "library-artist-candidate";
    private static readonly TimeSpan LookedUpFor = TimeSpan.FromHours(6);
    private readonly ConcurrentDictionary<string, DateTimeOffset> lookups = new(StringComparer.Ordinal);

    public async Task<IReadOnlyDictionary<string, int>> SongCountsAsync(Guid owner, IReadOnlyCollection<string> names, CancellationToken token)
    {
        var access = await libraryAccess.ResolveUserAsync(owner, token);
        if (access.Context == null || !access.Access.Succeeded) return new Dictionary<string, int>();
        await using var db = await factory.CreateDbContextAsync(token);
        var tracks = await LibraryTrackAccess.Query(db, access).Select(track => new { track.BackendItemId, track.Artist, track.AlbumArtist }).ToArrayAsync(token);
        var counts = tracks.SelectMany(track => new[] { track.Artist, track.AlbumArtist ?? "" }
                .Concat(FuzzyMatcher.SplitCredits(track.Artist)).Concat(FuzzyMatcher.SplitCredits(track.AlbumArtist ?? ""))
                .Select(FuzzyMatcher.NormalizeForMatching).Where(name => name.Length > 0).Distinct().Select(name => (Name: name, track.BackendItemId)))
            .GroupBy(item => item.Name).ToDictionary(group => group.Key, group => group.Select(item => item.BackendItemId).Distinct().Count());
        return names.Distinct(StringComparer.Ordinal).ToDictionary(name => name, name => counts.GetValueOrDefault(FuzzyMatcher.NormalizeForMatching(name)));
    }

    public async Task RecordCandidatesAsync(Guid owner, IReadOnlyCollection<string> libraryNames,
        IReadOnlyCollection<Artist> serviceArtists, CancellationToken token = default)
    {
        var artists = serviceArtists.Where(artist => !string.IsNullOrWhiteSpace(artist.ExternalProvider) &&
            !string.IsNullOrWhiteSpace(artist.ExternalId) && artist.ExternalId.Length <= 300 && Usable(artist.ExternalId) &&
            emptyArtists?.IsEmpty(artist) != true).ToArray();
        var names = libraryNames.Where(ValidName).Distinct(StringComparer.Ordinal).Where(name => artists.Any(artist =>
            FuzzyMatcher.NormalizeForMatching(artist.Name) == FuzzyMatcher.NormalizeForMatching(name))).ToArray();
        if (names.Length == 0) return;
        var access = await libraryAccess.ResolveUserAsync(owner, token);
        if (access.Context == null || !access.Access.Succeeded) return;
        await using var db = await factory.CreateDbContextAsync(token);
        var fixes = await FixesAsync(db, owner, access.Context, names, token);
        foreach (var name in names)
        {
            await Gate.WaitAsync(token);
            try
            {
                var key = HouseholdKey(access.Context, name);
                var previous = await db.ExternalMetadataSnapshots.AsNoTracking().Where(row => row.ProviderId == "allstarr" &&
                    row.ResourceKind == CandidateKind && row.ExternalIdHash == key)
                    .OrderByDescending(row => row.SnapshotVersion).FirstOrDefaultAsync(token);
                var saved = ReadCandidates(previous?.PayloadJson).ToList();
                var unseen = artists.Where(artist => FuzzyMatcher.NormalizeForMatching(artist.Name) == FuzzyMatcher.NormalizeForMatching(name) &&
                    !saved.Any(item => item.ProviderId == NormalizeProvider(artist.ExternalProvider!) && item.ArtistId == artist.ExternalId && item.Name == artist.Name)).ToArray();
                if (unseen.Length == 0) continue;
                var songs = await ComputedAsync(db, owner, access, name, token);
                var changed = false;
                foreach (var artist in unseen)
                {
                    var provider = NormalizeProvider(artist.ExternalProvider!);
                    var id = artist.ExternalId!;
                    // An artist already tied or answered for, on any of its service's sources, is no candidate.
                    var artistKey = ServiceCatalog.Key(provider, id);
                    if (songs.Any(link => ServiceCatalog.Key(link.ProviderId, link.ArtistId) == artistKey) ||
                        (fixes.GetValueOrDefault(name) ?? []).Any(fix => ServiceCatalog.Key(fix.ProviderId, fix.ArtistId) == artistKey)) continue;
                    var candidate = new LibraryArtistEvidence(provider, id, artist.Name, 0, [], true);
                    var old = saved.FindIndex(item => item.ProviderId == provider && item.ArtistId == id);
                    if (old >= 0 && saved[old].Name == candidate.Name) continue;
                    if (old >= 0) saved[old] = candidate;
                    else saved.Add(candidate);
                    changed = true;
                }
                if (!changed) continue;
                await SaveAsync(db, access.Context, CandidateKind, key, saved, "1", previous, token);
            }
            finally { Gate.Release(); }
        }
    }

    /// <summary>
    /// Asks the listener's services who answers to a library artist's name and records them as candidates for a person
    /// to decide; a name never links them. Each name is looked up at most once every few hours.
    /// </summary>
    public async Task DiscoverAsync(Guid owner, string name, CancellationToken token = default)
    {
        if (!ValidName(name)) return;
        var now = clock.UtcNow;
        var memo = $"{owner:N}|name|{FuzzyMatcher.NormalizeForMatching(name)}";
        foreach (var stale in lookups.Where(item => item.Value <= now).Select(item => item.Key).ToArray()) lookups.TryRemove(stale, out _);
        if (lookups.TryGetValue(memo, out var until) && until > now) return;
        lookups[memo] = now + LookedUpFor;
        try
        {
            var access = await libraryAccess.ResolveUserAsync(owner, token);
            if (access.Context == null || !access.Access.Succeeded) return;
            var context = new ProtocolExecutionContext(access.Context.Protocol, access.Context.BackendInstanceId,
                access.Context.VerifiedBackendPrincipalId, access.Context.Principal, "library-artist-link", now.AddMinutes(1), token)
            { IsReadOnly = true, UseStoredBackendCredentials = true };
            var key = FuzzyMatcher.NormalizeForMatching(name);
            var found = (await providers.SearchAsync(context, name, 0, 0, 20)).Artists.Where(artist =>
                !string.IsNullOrWhiteSpace(artist.ExternalProvider) && !string.IsNullOrWhiteSpace(artist.ExternalId) &&
                FuzzyMatcher.NormalizeForMatching(artist.Name) == key).ToArray();
            await RecordCandidatesAsync(owner, [name], found, token);
        }
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
        {
            // A lookup that failed is tried again on the next visit.
            lookups.TryRemove(memo, out _);
            logger?.LogWarning("Looking a library artist up on the services failed ({ErrorType})", error.GetType().Name);
        }
    }

    public async Task<IReadOnlyDictionary<string, LibraryArtistReviewParts>> ReadReviewAsync(Guid owner,
        IReadOnlyCollection<string> libraryNames, CancellationToken token = default, bool detail = false)
    {
        var names = libraryNames.Where(ValidName).Distinct(StringComparer.Ordinal).ToArray();
        var result = new Dictionary<string, LibraryArtistReviewParts>(StringComparer.Ordinal);
        var access = await libraryAccess.ResolveUserAsync(owner, token);
        if (access.Context == null || !access.Access.Succeeded) return result;
        if (names.Length == 0) return result;
        if (detail) await Gate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var saved = detail ? null : await ReadSavedAsync(db, owner, access.Context, names, token);
            var keysByName = names.ToDictionary(name => name, name => HouseholdKey(access.Context, name), StringComparer.Ordinal);
            var keys = keysByName.Values.Distinct().ToArray();
            var rows = await db.ExternalMetadataSnapshots.AsNoTracking().Where(row => row.ProviderId == "allstarr" &&
                row.ResourceKind == CandidateKind &&
                keys.Contains(row.ExternalIdHash)).ToArrayAsync(token);
            var candidatesByKey = rows.GroupBy(row => row.ExternalIdHash, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => ReadCandidates(group.MaxBy(row => row.SnapshotVersion)?.PayloadJson), StringComparer.Ordinal);
            var fixes = await FixesAsync(db, owner, access.Context, names, token);
            foreach (var name in names)
            {
                var candidates = candidatesByKey.GetValueOrDefault(keysByName[name]) ?? [];
                var evidence = new List<LibraryArtistEvidence>();
                var songs = detail ? await ComputedAsync(db, owner, access, name, token, evidence) : saved!.GetValueOrDefault(name) ?? [];
                var decisions = fixes.GetValueOrDefault(name) ?? [];
                var settled = songs.Select(link => ServiceCatalog.Key(link.ProviderId, link.ArtistId))
                    .Concat(decisions.Select(fix => ServiceCatalog.Key(fix.ProviderId, fix.ArtistId))).ToHashSet(StringComparer.Ordinal);
                result[name] = new(songs, decisions, candidates.Where(candidate =>
                    !settled.Contains(ServiceCatalog.Key(candidate.ProviderId, candidate.ArtistId)) && emptyArtists?.IsEmpty(new Artist
                    {
                        ExternalProvider = candidate.ProviderId,
                        ExternalId = candidate.ArtistId
                    }) != true).ToArray(), evidence, clock.UtcNow);
            }
        }
        finally { if (detail) Gate.Release(); }
        return result;
    }

    private static IReadOnlyList<LibraryArtistEvidence> ReadCandidates(string? payload)
    {
        try { return JsonSerializer.Deserialize<LibraryArtistEvidence[]>(payload ?? "[]") ?? []; }
        catch (JsonException) { return []; }
    }
}
