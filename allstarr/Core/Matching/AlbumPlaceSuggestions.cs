using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Providers.Contracts;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

/// <summary>A library song and the service's song at the same place on the same album.</summary>
public sealed record AlbumPlace(string LibraryItemId, string ProviderId, string ExternalId);

/// <summary>
/// Suggests the library's copy of a playlist song the matcher found nothing for, when both are at the same place on one
/// album: a title in another language or spelling. The song keeps playing from where it did until a person decides.
/// </summary>
public sealed class AlbumPlaceSuggestions(IDbContextFactory<AllstarrDbContext> factory, IBackendLibraryAccessResolver access,
    ITrackMatchRepository matches)
{
    private const string Reason = "album_position";
    private static readonly string Reasons = JsonSerializer.Serialize(new[] { Reason });
    // Under what the matcher suggests by itself: nothing but the place speaks for it.
    private const double Confidence = 0.5;

    internal async Task SuggestAsync(ProtocolExecutionContext context, IReadOnlyCollection<AlbumPlace> places, CancellationToken token)
    {
        if (places.Count == 0) return;
        var allowed = await access.ResolveAsync(context, token);
        var suggestions = new List<MatchDecisionInput>();
        await using (var db = await factory.CreateDbContextAsync(token))
            foreach (var place in places.DistinctBy(place => (place.ProviderId, place.ExternalId)))
                suggestions.AddRange(await ForSongAsync(db, context, allowed, place, token));
        // A playlist sync or a rematch that decided one of the songs meanwhile knows more than its place does.
        try { await matches.RecordDecisionsAsync(context, suggestions, token); }
        catch (Exception error) when (error is InvalidOperationException or DbUpdateException) { }
    }

    private static async Task<IReadOnlyList<MatchDecisionInput>> ForSongAsync(AllstarrDbContext db, ProtocolExecutionContext context,
        BackendLibraryAccess allowed, AlbumPlace place, CancellationToken token)
    {
        var (owner, provider, hash) = (context.RequireActor().EffectiveUserId!.Value, place.ProviderId, CanonicalCatalogKeys.Hash(place.ExternalId));
        var songs = await db.ExternalMetadataSnapshots.AsNoTracking().Where(item => item.OwnerUserId == owner && item.ProviderId == provider &&
            item.ResourceKind == "track" && item.ExternalIdHash == hash && item.BackendInstanceId == context.BackendInstanceId &&
            item.BackendPrincipalId == context.VerifiedBackendPrincipalId).ToArrayAsync(token);
        if (songs.Length == 0 || (await ManualTrackOverrides.LoadAsync(db, owner, [(provider, hash)], token)).Count > 0) return [];
        var known = await db.ProviderTrackIdentities.AsNoTracking().Where(item => item.ProviderId == provider && item.ExternalIdHash == hash &&
            item.ResourceKind == ProviderResourceKind.Track && item.Scope == ProviderIdentityScope.Catalog).FirstOrDefaultAsync(token);
        var library = LibraryTrackAccess.Query(db, context, allowed);
        if (known?.CanonicalRecordingId is not { } recording ||
            await library.FirstOrDefaultAsync(item => item.BackendItemId == place.LibraryItemId, token) is not { } track ||
            await library.AnyAsync(item => item.CanonicalRecordingId == recording, token) ||
            await HasMatchAsync(db, track, provider, owner, token)) return [];

        var suggested = new TrackMatchCandidateScore(track.Id, track.BackendItemId, Confidence, [Reason], [], Title: track.Title, Artist: track.Artist,
            Album: track.Album, DurationMilliseconds: track.DurationMilliseconds, CandidateIsrc: track.Isrc);
        var result = new List<MatchDecisionInput>();
        foreach (var song in songs.GroupBy(item => item.ProviderAccountId).Select(versions => versions.MaxBy(item => item.SnapshotVersion)!))
        {
            var last = await db.TrackMatches.AsNoTracking().Where(item => item.ExternalSnapshotId == song.Id)
                .OrderByDescending(item => item.DecisionVersion).FirstOrDefaultAsync(token);
            if (last is not { State: TrackMatchState.Unresolved }) continue;
            var others = JsonNode.Parse(last.CandidateResultsJson)!.AsArray()
                .Where(item => item?["LibraryTrackId"]?.GetValue<string>() != track.Id.ToString()).Select(item => item?.DeepClone());
            // The first candidate is the one a person's "not this one" is about.
            var candidates = new JsonArray([JsonSerializer.SerializeToNode(suggested), .. others]);
            result.Add(new(song.Id, null, recording, TrackMatchState.Suggested, Confidence, last.Threshold, last.DecisionVersion + 1,
                last.SourceSnapshotVersion, last.LibraryIndexRevision, last.MatcherVersion, last.PolicyVersion, candidates.ToJsonString(), Reasons, "[]"));
        }
        return result;
    }

    // Whether the library song is already another song of the service.
    private static async Task<bool> HasMatchAsync(AllstarrDbContext db, LibraryTrackRecord track, string provider, Guid owner, CancellationToken token) =>
        JsonNode.Parse(track.ProviderIdsJson) is JsonObject ids && ids.Any(id => id.Key.Equals(provider, StringComparison.OrdinalIgnoreCase)) ||
        track.CanonicalRecordingId is { } recording && await db.ProviderTrackIdentities.AnyAsync(item => item.CanonicalRecordingId == recording &&
            item.ProviderId == provider && item.ResourceKind == ProviderResourceKind.Track &&
            (item.Verification == ProviderIdentityVerification.Verified || item.Verification == ProviderIdentityVerification.Pinned), token) ||
        await db.ManualTrackOverrides.AnyAsync(item => item.LibraryTrackId == track.Id && item.SourceProviderId == provider && item.RevokedAt == null &&
            item.Decision == ManualOverrideDecision.Pin && (item.OwnerUserId == owner || item.OwnerUserId == null), token) ||
        await db.TrackMatches.AnyAsync(item => item.LibraryTrackId == track.Id && item.OwnerUserId == owner &&
            (item.State == TrackMatchState.Accepted || item.State == TrackMatchState.Pinned) &&
            db.ExternalMetadataSnapshots.Any(song => song.Id == item.ExternalSnapshotId && song.ProviderId == provider) &&
            !db.TrackMatches.Any(later => later.ExternalSnapshotId == item.ExternalSnapshotId && later.DecisionVersion > item.DecisionVersion), token);

    /// <summary>
    /// The new decision, or the suggestion made before when the matcher again found nothing and the library still has the
    /// suggested song: the matcher knows nothing of places on an album.
    /// </summary>
    internal static MatchDecisionInput Keep(TrackMatchRecord? before, MatchDecisionInput now, Func<Guid, bool> inLibrary) =>
        now.State == TrackMatchState.Unresolved && before is { State: TrackMatchState.Suggested, LibraryTrackId: null } && before.ReasonsJson == Reasons &&
        TrackMatchOverridePolicy.TopCandidateLibraryTrackId(before.CandidateResultsJson) is { } suggested && inLibrary(suggested)
            ? now with
            {
                State = before.State,
                CanonicalRecordingId = before.CanonicalRecordingId,
                Confidence = before.Confidence,
                CandidateResultsJson = before.CandidateResultsJson,
                ReasonsJson = before.ReasonsJson,
                WarningsJson = before.WarningsJson
            }
            : now;
}
