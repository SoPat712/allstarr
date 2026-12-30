using allstarr.Core.Protocols;
using allstarr.Providers.Contracts;
using allstarr.Core.Storage;
using allstarr.Services.Local;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

// Facts are given by search only: the song's title, artist and length tie it to a library song with the same ones when no
// identifier does.
public sealed record LibraryRecordingLookup(
    string PublicId, Guid? RecordingId, string? Isrc, string? ProviderId, string? ExternalId, LibraryRecordingFacts? Facts = null);

public sealed partial class LibraryIndexService
{
    private sealed record RecordingMatchCacheEntry(string? BackendItemId);

    public async Task<string?> ResolveKnownTrackAsync(ProtocolExecutionContext context, string publicId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (context.Actor == null) return null;
            var recording = await _identities.ResolveRecordingAsync(context.Actor, publicId, cancellationToken);
            if (recording == null) return null;
            var parsed = LocalLibraryService.ParseExternalResource(publicId);
            if (parsed.provider == "allstarr") parsed = LocalLibraryService.ParseExternalResource(recording.PublicId);
            var matches = await FindKnownRecordingTracksAsync(context,
                [new(publicId, recording.Id, recording.Isrc, parsed.provider, parsed.externalId)], cancellationToken);
            return matches.GetValueOrDefault(publicId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || context.CancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            _logger?.LogWarning("Native recording lookup unavailable ({ErrorType}); retaining the external route", error.GetType().Name);
            return null;
        }
    }

    public async Task<IReadOnlyDictionary<string, string>> ResolveKnownTracksAsync(ProtocolExecutionContext context,
        IReadOnlyList<LibraryRecordingLookup> songs, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (context.Actor == null || songs.Count == 0) return result;
            var requested = songs.DistinctBy(song => song.PublicId, StringComparer.Ordinal).ToArray();
            var recordings = await _identities.ResolveRecordingsAsync(context.Actor,
                requested.Select(song => song.PublicId).ToArray(), cancellationToken);
            // A song's recording names its copy, as one song's read finds it.
            var known = requested.Where(song => recordings.GetValueOrDefault(song.PublicId) != null).Select(song =>
            {
                var recording = recordings[song.PublicId]!;
                var parsed = LocalLibraryService.ParseExternalResource(song.PublicId);
                if (parsed.provider == "allstarr") parsed = LocalLibraryService.ParseExternalResource(recording.PublicId);
                return new LibraryRecordingLookup(song.PublicId, recording.Id, recording.Isrc, parsed.provider, parsed.externalId);
            }).ToArray();
            if (known.Length > 0)
                foreach (var pair in await FindKnownRecordingTracksAsync(context, known, cancellationToken)) result[pair.Key] = pair.Value;
            // A song its recording leaves without a copy is still the listener's when its ISRC names a library song,
            // as the native track reads take it.
            var unowned = requested.Where(song => !result.ContainsKey(song.PublicId) && CleanIsrc(song.Isrc) != null &&
                song.ProviderId is { Length: > 0 } provider && provider != "allstarr" && !string.IsNullOrWhiteSpace(song.ExternalId))
                .Select(song => song with { RecordingId = null, Facts = null }).ToArray();
            if (unowned.Length > 0)
                foreach (var pair in await FindKnownRecordingTracksAsync(context, unowned, cancellationToken)) result.TryAdd(pair.Key, pair.Value);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || context.CancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            _logger?.LogWarning("Native recording lookup unavailable ({ErrorType}); retaining the external routes", error.GetType().Name);
            return result;
        }
    }

    public async Task<IReadOnlyDictionary<string, string>> FindKnownRecordingTracksAsync(
        ProtocolExecutionContext context, IReadOnlyList<LibraryRecordingLookup> recordings,
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            context.CancellationToken.ThrowIfCancellationRequested();
            if (context.Principal == null || recordings.Count == 0) return result;
            EnsureStorageReady();
            recordings = recordings.Select(item => item.ProviderId == null ? item : item with
            { ProviderId = _registry?.ResolveProviderId(item.ProviderId) ?? item.ProviderId }).ToArray();
            var policy = context.Policy?.UserId == context.Principal.UserId ? context.Policy :
                _effectivePolicies == null ? null :
                    await _effectivePolicies.ResolveForUserAsync(context.Principal.UserId, cancellationToken);
            var access = await _libraryAccess.ResolveAsync(context, cancellationToken);
            if (!access.Succeeded || access.LibraryIds.Length == 0) return result;
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            var requested = recordings;
            var keys = new Dictionary<LibraryRecordingLookup, string>();
            var cachedMatches = new Dictionary<LibraryRecordingLookup, string?>();
            var cacheScope = db.FeedReadKey(context with { Policy = policy }, "library-recording-matches", access);
            if (_recordingCache?.IsEnabled == true && recordings.Select(item => item.PublicId).Distinct().Count() == recordings.Count)
            {
                var missing = new List<LibraryRecordingLookup>();
                foreach (var recording in recordings)
                {
                    var key = cacheScope + ":" + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(recording)));
                    keys[recording] = key;
                    var cached = await _recordingCache.GetAsync<RecordingMatchCacheEntry>(key);
                    if (cached == null) missing.Add(recording);
                    else cachedMatches[recording] = cached.BackendItemId;
                }
                recordings = missing;
                if (recordings.Count == 0) return CurrentMatches();
            }
            await RequireUserAsync(db, context.Principal, cancellationToken);
            var sources = recordings.Where(item => item.ProviderId != null && item.ExternalId != null)
                .Select(item => (ProviderId: item.ProviderId!, ExternalIdHash: CanonicalCatalogKeys.Hash(item.ExternalId!))).ToArray();
            var ids = recordings.Where(item => item.RecordingId.HasValue).Select(item => item.RecordingId!.Value).ToArray();
            var isrcs = recordings.Select(item => CleanIsrc(item.Isrc)).OfType<string>().ToArray();
            var (storedSnapshots, snapshotsByRecording) = await StoredServiceSongsAsync(db, context, context.Principal.UserId, sources, ids, cancellationToken);
            var snapshots = storedSnapshots.GroupBy(item => (item.ProviderId, item.ExternalIdHash))
                .ToDictionary(group => group.Key, group => group.First());
            var overrideSources = sources.Concat(storedSnapshots.Select(item => (item.ProviderId, item.ExternalIdHash))).Distinct().ToArray();
            var overrides = (await ManualTrackOverrides.LoadAsync(db, context.Principal.UserId, overrideSources, cancellationToken))
                .GroupBy(item => (item.SourceProviderId, item.SourceExternalIdHash))
                .ToDictionary(group => group.Key, group => ManualTrackOverrides.Select(group, context.Principal.UserId).Effective!);
            var pinnedIds = overrides.Values.Where(item => item.Decision == ManualOverrideDecision.Pin && item.LibraryTrackId.HasValue)
                .Select(item => item.LibraryTrackId!.Value).ToArray();
            OwnershipCandidates? prepared = null;
            LibraryTrackRecord[] tracks;
            if (snapshots.Count > 0)
            {
                prepared = await OwnershipCandidatesAsync(context, access, cancellationToken);
                tracks = prepared.Tracks;
            }
            else
                tracks = OrderOwnershipTracks(await LibraryTrackAccess.Query(db, context, access).Where(item => pinnedIds.Contains(item.Id) ||
                    item.CanonicalRecordingId.HasValue && ids.Contains(item.CanonicalRecordingId.Value) ||
                    item.Isrc != null && isrcs.Contains(item.Isrc) || item.FileIsrc != null && isrcs.Contains(item.FileIsrc)).ToArrayAsync(cancellationToken));
            var copyIds = tracks.Where(item => item.CanonicalRecordingId.HasValue && ids.Contains(item.CanonicalRecordingId.Value))
                .Select(item => item.Id.ToString("N")).ToArray();
            var promoted = copyIds.Length == 0 ? [] : await db.AuditEvents.Where(item => item.Action == "promotion.library-linked" &&
                item.SubjectType == "library-track" && copyIds.Contains(item.SubjectId)).Select(item => item.SubjectId).ToArrayAsync(cancellationToken);
            var engine = new TrackMatchDecisionEngine(new TrackMatchPolicy
            {
                LocalPriorityWindow = policy?.LocalPreferenceWindow ?? .07,
                ExplicitContent = policy?.Preferences.ExplicitFilter == "CleanOnly"
                    ? ProviderExplicitContentPolicy.CleanOnly : ProviderExplicitContentPolicy.Allow
            });
            var candidates = prepared?.Candidates ?? engine.PrepareCandidates(tracks.Select(LocalCopyPreference.ToCandidate));
            var words = recordings.Any(item => item.Facts != null)
                ? (await OwnershipCandidatesAsync(context, access, cancellationToken)).Words : null;
            ProviderUseMode Mode(string providerId) => policy?.GetProviderMode(providerId) ??
                (_registry?.TryGet(providerId, out var descriptor) == true
                    ? descriptor!.DefaultUseMode : ProviderUseMode.Automatic);
            foreach (var recording in recordings)
            {
                var snapshot = recording.ProviderId != null && recording.ExternalId != null
                    ? snapshots.GetValueOrDefault((recording.ProviderId, CanonicalCatalogKeys.Hash(recording.ExternalId))) : null;
                snapshot ??= recording.RecordingId is { } knownId ? snapshotsByRecording.GetValueOrDefault(knownId) : null;
                var manual = recording.ProviderId != null && recording.ExternalId != null
                    ? overrides.GetValueOrDefault((recording.ProviderId, CanonicalCatalogKeys.Hash(recording.ExternalId))) : null;
                manual ??= snapshot == null ? null : overrides.GetValueOrDefault((snapshot.ProviderId, snapshot.ExternalIdHash));
                if (recording.RecordingId.HasValue && tracks.FirstOrDefault(item => item.CanonicalRecordingId == recording.RecordingId &&
                        promoted.Contains(item.Id.ToString("N"))) is { } promotedCopy)
                {
                    result.TryAdd(recording.PublicId, promotedCopy.BackendItemId);
                    continue;
                }
                if (recording.ProviderId is { } providerId && Mode(providerId) == ProviderUseMode.Off) continue;
                LibraryTrackRecord? track;
                if (manual != null)
                {
                    // A rejection or provider pin must never be replaced by an automatic local copy.
                    track = manual.Decision == ManualOverrideDecision.Pin && manual.LibraryTrackId.HasValue
                        ? tracks.FirstOrDefault(item => item.Id == manual.LibraryTrackId) : null;
                }
                else
                {
                    if (recording.ProviderId is { } automaticProvider && Mode(automaticProvider) != ProviderUseMode.Automatic)
                        continue;
                    var isrc = CleanIsrc(recording.Isrc);
                    track = recording.RecordingId.HasValue
                        ? tracks.FirstOrDefault(item => item.CanonicalRecordingId == recording.RecordingId &&
                            (isrc == null || string.IsNullOrWhiteSpace(item.Isrc) || CleanIsrc(item.Isrc) == isrc)) : null;
                    track ??= isrc == null ? null : tracks.FirstOrDefault(item => (item.Isrc == isrc || item.FileIsrc == isrc) &&
                        (!recording.RecordingId.HasValue || !item.CanonicalRecordingId.HasValue || item.CanonicalRecordingId == recording.RecordingId));
                    if (snapshot != null &&
                        TrackSnapshotMetadata.MatchingSource(snapshot) is { } source)
                    {
                        if (CleanIsrc(recording.Isrc) is { } requestedIsrc && CleanIsrc(source.Isrc) is { } snapshotIsrc &&
                            requestedIsrc != snapshotIsrc) continue;
                        source = source with { Isrc = source.Isrc ?? CleanIsrc(recording.Isrc) };
                        var scope = new TrackMatchScope(context.Principal.UserId, context.BackendInstanceId,
                            snapshot.ProviderAccountId, 2, snapshot.SnapshotVersion, access.LibraryIds.ToHashSet(StringComparer.Ordinal));
                        var match = engine.Decide(scope, source, candidates);
                        track = match.State == TrackMatchReviewState.Accepted
                            ? tracks.First(item => item.Id == match.SelectedLibraryTrackId)
                            : track != null && LocalCopyPreference.KnownRecordingMatches(source, LocalCopyPreference.ToCandidate(track)) &&
                              (policy?.Preferences.ExplicitFilter != "CleanOnly" ||
                               TrackMatchSignals.Explicitness(LocalCopyPreference.ToCandidate(track)) == false) ? track : null;
                    }
                    // Without a shared identifier, search takes the library song with the same title, main artist and
                    // length. The matcher's own decision on a stored copy of the service song stands.
                    if (track == null && snapshot == null && recording.Facts is { } facts)
                        track = words?.SameRecording(facts, recording.RecordingId, isrc);
                }
                if (track != null) result.TryAdd(recording.PublicId, track.BackendItemId);
            }
            if (_recordingCache?.IsEnabled == true && cacheScope == db.FeedReadKey(context with { Policy = policy }, "library-recording-matches", access))
                foreach (var recording in recordings)
                    if (keys.TryGetValue(recording, out var key))
                        await _recordingCache.SetAsync(key, new RecordingMatchCacheEntry(result.GetValueOrDefault(recording.PublicId)), TimeSpan.FromMinutes(10));
            return CurrentMatches();

            IReadOnlyDictionary<string, string> CurrentMatches()
            {
                var current = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var recording in requested)
                    if ((cachedMatches.TryGetValue(recording, out var cached) ? cached : result.GetValueOrDefault(recording.PublicId)) is { } native)
                        current.TryAdd(recording.PublicId, native);
                return current;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || context.CancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            _logger?.LogWarning("Native recording lookup unavailable ({ErrorType}); retaining external results", error.GetType().Name);
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    // The listener's stored copies of these service songs and recordings, newest first, and the one that stands for each recording.
    private static async Task<(ExternalMetadataSnapshotRecord[] Stored, Dictionary<Guid, ExternalMetadataSnapshotRecord> ByRecording)> StoredServiceSongsAsync(
        AllstarrDbContext db, ProtocolExecutionContext context, Guid userId, (string ProviderId, string ExternalIdHash)[] sources, Guid[] ids,
        CancellationToken cancellationToken)
    {
        var knownIdentities = ids.Length == 0 ? [] : await db.ProviderTrackIdentities.AsNoTracking().Where(item =>
                ids.Contains(item.CanonicalRecordingId) && item.ResourceKind == ProviderResourceKind.Track &&
                (item.Verification == ProviderIdentityVerification.Verified || item.Verification == ProviderIdentityVerification.Pinned) &&
                item.VerificationMethod != CatalogIdentityPolicy.SupersededVerificationMethod &&
                (item.Scope == ProviderIdentityScope.Catalog || item.Scope == ProviderIdentityScope.Account &&
                 db.ProviderAccounts.Any(account => account.Id == item.ProviderAccountId && account.Enabled &&
                     (account.OwnerUserId == null || account.OwnerUserId == userId))))
            .ToArrayAsync(cancellationToken);
        var knownIdentitiesBySource = knownIdentities.ToLookup(item => (item.ProviderId, item.ExternalIdHash));
        var directSources = sources.ToHashSet();
        var candidateSources = sources.Concat(knownIdentities.Select(item => (item.ProviderId, item.ExternalIdHash))).ToArray();
        var hashes = candidateSources.Select(item => item.ExternalIdHash).Distinct().ToArray();
        var providers = candidateSources.Select(item => item.ProviderId).Distinct().ToArray();
        var storedSnapshots = (await db.ExternalMetadataSnapshots.AsNoTracking().Where(item =>
                item.OwnerUserId == userId && item.Protocol == context.Protocol.ToString().ToLowerInvariant() &&
                item.BackendInstanceId == context.BackendInstanceId && item.BackendPrincipalId == context.VerifiedBackendPrincipalId &&
                item.ResourceKind == "track" && hashes.Contains(item.ExternalIdHash) && providers.Contains(item.ProviderId) &&
                (item.ProviderAccountId == null || db.ProviderAccounts.Any(account => account.Id == item.ProviderAccountId &&
                    account.Enabled && (account.OwnerUserId == null || account.OwnerUserId == userId))))
            .OrderByDescending(item => item.RetrievedAt).ThenByDescending(item => item.SnapshotVersion)
            .ToArrayAsync(cancellationToken))
            .Where(item => directSources.Contains((item.ProviderId, item.ExternalIdHash)) ||
                knownIdentitiesBySource[(item.ProviderId, item.ExternalIdHash)].Any(identity =>
                    (!item.ProviderTrackIdentityId.HasValue || identity.Id == item.ProviderTrackIdentityId) &&
                    (identity.Scope == ProviderIdentityScope.Catalog || identity.ProviderAccountId == item.ProviderAccountId)))
            .ToArray();
        var identityIds = storedSnapshots.Select(item => item.ProviderTrackIdentityId).OfType<Guid>().Distinct().ToArray();
        var snapshotHashes = storedSnapshots.Select(item => item.ExternalIdHash).Distinct().ToArray();
        var snapshotProviders = storedSnapshots.Select(item => item.ProviderId).Distinct().ToArray();
        var identitiesBySource = (await db.ProviderTrackIdentities.AsNoTracking().Where(item =>
                item.ResourceKind == ProviderResourceKind.Track &&
                (item.Verification == ProviderIdentityVerification.Verified || item.Verification == ProviderIdentityVerification.Pinned) &&
                item.VerificationMethod != CatalogIdentityPolicy.SupersededVerificationMethod &&
                (identityIds.Contains(item.Id) || snapshotHashes.Contains(item.ExternalIdHash) && snapshotProviders.Contains(item.ProviderId)) &&
                (item.Scope == ProviderIdentityScope.Catalog || item.Scope == ProviderIdentityScope.Account &&
                 db.ProviderAccounts.Any(account => account.Id == item.ProviderAccountId && account.Enabled &&
                     (account.OwnerUserId == null || account.OwnerUserId == userId))))
            .ToArrayAsync(cancellationToken)).ToLookup(item => (item.ProviderId, item.ExternalIdHash));
        var snapshotsByRecording = new Dictionary<Guid, ExternalMetadataSnapshotRecord>();
        var requestedRecordingIds = ids.ToHashSet();
        foreach (var snapshot in storedSnapshots.GroupBy(item => (item.ProviderId, item.ExternalIdHash, item.ProviderAccountId))
                     .Select(group => group.First()))
        {
            var matchingIds = identitiesBySource[(snapshot.ProviderId, snapshot.ExternalIdHash)]
                .Where(item => (!snapshot.ProviderTrackIdentityId.HasValue || item.Id == snapshot.ProviderTrackIdentityId) &&
                    (item.Scope == ProviderIdentityScope.Catalog || item.ProviderAccountId == snapshot.ProviderAccountId))
                .Select(item => item.CanonicalRecordingId).Distinct().Take(2).ToArray();
            if (matchingIds.Length == 1 && requestedRecordingIds.Contains(matchingIds[0]))
                snapshotsByRecording.TryAdd(matchingIds[0], snapshot);
        }
        return (storedSnapshots, snapshotsByRecording);
    }

    public async Task<IReadOnlyDictionary<string, Guid>> FindSharedRecordingsAsync(ProtocolExecutionContext context,
        IReadOnlyCollection<string> backendItemIds, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, Guid>(StringComparer.Ordinal);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (context.Principal == null || backendItemIds.Count == 0) return result;
            EnsureStorageReady();
            var spellings = backendItemIds.SelectMany(id => Guid.TryParse(id, out var parsed)
                ? new[] { id, parsed.ToString("N"), parsed.ToString("D") } : [id]).Distinct(StringComparer.Ordinal).ToArray();
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            // Most songs are their recording's only file: one indexed read says so before the listener's libraries are asked for.
            var protocol = context.Protocol.ToString().ToLowerInvariant();
            var gone = LibraryTrackRecord.Gone;
            var indexed = db.LibraryTracks.AsNoTracking().Where(track => track.Protocol == protocol &&
                track.BackendInstanceId == context.BackendInstanceId && track.IndexedAt != gone);
            if (!await indexed.AnyAsync(track => spellings.Contains(track.BackendItemId) && track.CanonicalRecordingId != null &&
                    indexed.Any(other => other.CanonicalRecordingId == track.CanonicalRecordingId && other.BackendItemId != track.BackendItemId),
                    cancellationToken))
                return result;
            var access = await _libraryAccess.ResolveAsync(context, cancellationToken);
            if (!access.Succeeded || access.LibraryIds.Length == 0) return result;
            var visible = LibraryTrackAccess.Query(db, context, access);
            var shared = await visible.Where(track => spellings.Contains(track.BackendItemId) && track.CanonicalRecordingId != null &&
                    visible.Any(other => other.CanonicalRecordingId == track.CanonicalRecordingId && other.BackendItemId != track.BackendItemId))
                .Select(track => new { track.BackendItemId, track.CanonicalRecordingId }).ToArrayAsync(cancellationToken);
            if (shared.Length == 0) return result;
            var byItem = shared.GroupBy(item => ItemKey(item.BackendItemId), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First().CanonicalRecordingId!.Value, StringComparer.Ordinal);
            foreach (var id in backendItemIds)
                if (byItem.TryGetValue(ItemKey(id), out var recording)) result[id] = recording;
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || context.CancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            _logger?.LogWarning("Shared recording lookup unavailable ({ErrorType}); reading songs as asked", error.GetType().Name);
            return new Dictionary<string, Guid>(StringComparer.Ordinal);
        }

        static string ItemKey(string id) => Guid.TryParse(id, out var parsed) ? parsed.ToString("N") : id;
    }

    internal static string? CleanIsrc(string? value)
    {
        var normalized = value?.Trim().Replace("-", "", StringComparison.Ordinal).ToUpperInvariant();
        return normalized?.Length == 12 ? normalized : null;
    }
}
