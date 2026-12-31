using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Playlists;

// Finding what each song of a playlist plays from.
public sealed partial class PlaylistOrchestrationService
{
    // One playlist being matched: its songs, the listener's library and what is known about both.
    private sealed class PlaylistMatching(ProtocolExecutionContext execution, PlaylistLinkRecord link, PlaylistSourceSnapshotRecord snapshot)
    {
        public ProtocolExecutionContext Execution => execution;
        public PlaylistLinkRecord Link => link;
        public PlaylistSourceSnapshotRecord Snapshot => snapshot;

        public List<PlaylistSourceEntryRecord> Entries { get; set; } = [];
        public Dictionary<Guid, ExternalMetadataSnapshotRecord> Songs { get; set; } = [];
        public Dictionary<Guid, ProviderTrackIdentityRecord> SongIdentities { get; set; } = [];

        public IReadOnlySet<string> LibraryIds { get; set; } = new HashSet<string>();
        public Dictionary<Guid, LibraryTrackRecord> Library { get; set; } = [];
        public HashSet<Guid> LibraryTrackIds { get; set; } = [];
        public TrackMatchCandidateSet Candidates { get; set; } = null!;
        public long LibraryRevision { get; set; }

        public IReadOnlyList<ProviderTrackIdentityRecord> ServiceIdentities { get; set; } = [];
        public Dictionary<Guid, TrackMatchRecord> Matches { get; set; } = [];
        public IReadOnlyDictionary<Guid, ManualTrackOverrideLayers> Overrides { get; set; } = new Dictionary<Guid, ManualTrackOverrideLayers>();
        public IReadOnlyList<string> ProviderOrder { get; set; } = [];
        public EffectiveProviderPolicySnapshot? ProviderPolicy { get; set; }
    }

    private async Task<(ImmutablePlaylistSourceSnapshot Source, IReadOnlyList<PersistedPlaylistMatchDecision> Decisions, IReadOnlyDictionary<Guid, Guid?> DecisionIds)> MatchAndLoadAsync(
        ProtocolExecutionContext execution,
        PlaylistLinkRecord link,
        PlaylistSourceSnapshotRecord snapshot,
        Func<int, int, string, CancellationToken, Task>? progress,
        CancellationToken cancellationToken)
    {
        var effectiveMatcher = _effectivePolicies == null
            ? _matcher
            : _matcher.WithLocalPriorityWindow(
                (await _effectivePolicies.ResolveForUserAsync(link.OwnerUserId, cancellationToken)).LocalPreferenceWindow);
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var playlist = new PlaylistMatching(execution, link, snapshot);
        await ReadSongsAsync(db, playlist, cancellationToken);
        await ReadLibraryAsync(db, playlist, cancellationToken);
        await ReadKnownMatchesAsync(playlist, cancellationToken);
        await MatchChangedSongsAsync(playlist, effectiveMatcher, cancellationToken);

        var decisions = new List<PersistedPlaylistMatchDecision>(playlist.Entries.Count);
        foreach (var entry in playlist.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var song = playlist.Songs[entry.ExternalMetadataSnapshotId];
            decisions.Add(DecisionFor(playlist, entry, song));
            if (progress != null)
            {
                using var payload = JsonDocument.Parse(song.PayloadJson);
                var title = payload.RootElement.TryGetProperty("Title", out var value)
                    ? value.GetString() ?? "Unknown track"
                    : "Unknown track";
                await progress(decisions.Count, playlist.Entries.Count, title, cancellationToken);
            }
        }
        return (SourceSnapshot(playlist), decisions, playlist.Entries.ToDictionary(
            entry => entry.Id, entry => (Guid?)playlist.Matches[entry.ExternalMetadataSnapshotId].Id));
    }

    private static async Task ReadSongsAsync(AllstarrDbContext db, PlaylistMatching playlist, CancellationToken cancellationToken)
    {
        var (link, snapshot, principalId) = (playlist.Link, playlist.Snapshot, playlist.Execution.VerifiedBackendPrincipalId);
        playlist.Entries = await db.PlaylistSourceEntries.AsNoTracking().Where(item =>
            item.PlaylistSourceSnapshotId == snapshot.Id)
            .OrderBy(item => item.SourcePosition).ToListAsync(cancellationToken);
        var songIds = playlist.Entries.Select(entry => entry.ExternalMetadataSnapshotId).ToList();
        playlist.Songs = await db.ExternalMetadataSnapshots.AsNoTracking().Where(item =>
            songIds.Contains(item.Id) &&
            item.OwnerUserId == link.OwnerUserId &&
            item.ProviderAccountId == link.ProviderAccountId &&
            item.BackendInstanceId == link.TargetBackendInstanceId &&
            item.BackendPrincipalId == principalId)
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        var identityIds = playlist.Songs.Values
            .Where(item => item.ProviderTrackIdentityId.HasValue)
            .Select(item => item.ProviderTrackIdentityId!.Value)
            .Distinct()
            .ToArray();
        playlist.SongIdentities = await db.ProviderTrackIdentities.AsNoTracking()
            .Where(item => identityIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, cancellationToken);
    }

    private async Task ReadLibraryAsync(AllstarrDbContext db, PlaylistMatching playlist, CancellationToken cancellationToken)
    {
        var link = playlist.Link;
        var access = await _libraryAccess.ResolveAsync(playlist.Execution, cancellationToken);
        playlist.LibraryIds = access.LibraryIds.ToHashSet(StringComparer.Ordinal);
        var candidates = await LibraryTrackAccess.Query(db, playlist.Execution, access)
            .Where(item => item.BackendInstanceId == link.TargetBackendInstanceId)
            .Select(item => new LibraryTrackRecord
            {
                Id = item.Id,
                OwnerUserId = item.OwnerUserId,
                CanonicalRecordingId = item.CanonicalRecordingId,
                BackendLibraryId = item.BackendLibraryId,
                Protocol = item.Protocol,
                BackendInstanceId = item.BackendInstanceId,
                BackendItemId = item.BackendItemId,
                FilePath = item.FilePath,
                SourceModifiedAt = item.SourceModifiedAt,
                Title = item.Title,
                Artist = item.Artist,
                Album = item.Album,
                AlbumArtist = item.AlbumArtist,
                DurationMilliseconds = item.DurationMilliseconds,
                Isrc = item.Isrc,
                MusicBrainzRecordingId = item.MusicBrainzRecordingId,
                ProviderIdsJson = item.ProviderIdsJson
            })
            .ToListAsync(cancellationToken);
        playlist.Library = candidates.ToDictionary(item => item.Id);
        playlist.LibraryTrackIds = playlist.Library.Keys.ToHashSet();
        var matchedBefore = await RecordingsMatchedBeforeAsync(db, link, playlist.LibraryTrackIds, cancellationToken);
        var recordingByServiceId = playlist.SongIdentities.Values
            .SelectMany(identity => new[]
            {
                new { Key = $"{identity.ProviderId}:{identity.ExternalId}", identity.CanonicalRecordingId },
                new { Key = $"{identity.ProviderId}:{identity.ExternalIdHash}", identity.CanonicalRecordingId }
            })
            .GroupBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.First().CanonicalRecordingId,
                StringComparer.OrdinalIgnoreCase);

        var mappedCandidates = candidates.Select(LocalCopyPreference.ToCandidate)
            .Select(candidate =>
            {
                var canonicalRecordingId = candidate.ProviderTrackIds?
                    .Select(item => recordingByServiceId.TryGetValue(
                        $"{item.Key}:{item.Value}", out var identityCanonical)
                            ? (Guid?)identityCanonical
                            : null)
                    .FirstOrDefault(item => item.HasValue);
                if (!canonicalRecordingId.HasValue &&
                    matchedBefore.TryGetValue(candidate.LibraryTrackId, out var acceptedCanonical))
                    canonicalRecordingId = acceptedCanonical;
                return !candidate.CanonicalRecordingId.HasValue && canonicalRecordingId.HasValue
                    ? candidate with { CanonicalRecordingId = canonicalRecordingId }
                    : candidate;
            })
            .ToArray();
        playlist.Candidates = _matcher.PrepareCandidates(mappedCandidates);
        playlist.LibraryRevision = TrackMatchDecisionEngine.LibraryIndexRevision(candidates.Select(LocalCopyPreference.ToCandidate));
    }

    // The recording each library song was last accepted or pinned for.
    private static async Task<Dictionary<Guid, Guid>> RecordingsMatchedBeforeAsync(
        AllstarrDbContext db, PlaylistLinkRecord link, HashSet<Guid> libraryTrackIds, CancellationToken cancellationToken)
    {
        var candidateDecisions = db.TrackMatches.AsNoTracking()
            .Where(item =>
                item.OwnerUserId == link.OwnerUserId &&
                item.CanonicalRecordingId.HasValue &&
                item.LibraryTrackId.HasValue &&
                libraryTrackIds.Contains(item.LibraryTrackId.Value));
        var latestCandidateVersions = candidateDecisions
            .GroupBy(item => item.ExternalSnapshotId)
            .Select(group => new
            {
                ExternalSnapshotId = group.Key,
                DecisionVersion = group.Max(item => item.DecisionVersion)
            });
        var latestCandidateDecisions =
            from decision in candidateDecisions
            join version in latestCandidateVersions
                on new { decision.ExternalSnapshotId, decision.DecisionVersion }
                equals new { version.ExternalSnapshotId, version.DecisionVersion }
            select new { decision.State, decision.DecidedAt, decision.LibraryTrackId, decision.CanonicalRecordingId };
        return (await latestCandidateDecisions.ToListAsync(cancellationToken))
            .Where(item => item.State is TrackMatchState.Accepted or TrackMatchState.Pinned)
            .OrderByDescending(item => item.DecidedAt)
            .GroupBy(item => item.LibraryTrackId!.Value)
            .ToDictionary(group => group.Key, group => group.First().CanonicalRecordingId!.Value);
    }

    private async Task ReadKnownMatchesAsync(PlaylistMatching playlist, CancellationToken cancellationToken)
    {
        var link = playlist.Link;
        var actor = playlist.Execution.RequireActor();
        var viewerUserId = actor.EffectiveUserId ?? link.OwnerUserId;
        var known = await _trackMatches.GetResolutionDataAsync(
            new TrackMatchActor(viewerUserId, actor.Kind == ProviderActorKind.Administrator),
            link.OwnerUserId,
            playlist.Entries.Select(entry => entry.ExternalMetadataSnapshotId).ToList(),
            cancellationToken);
        playlist.ServiceIdentities = known.ProviderIdentities;
        playlist.Matches = known.LatestDecisions.ToDictionary(item => item.ExternalSnapshotId);
        playlist.Overrides = ManualTrackOverrides.Index(playlist.Songs.Values, known.ActiveOverrides, viewerUserId);
        playlist.ProviderOrder = _providerGateway == null
            ? new[] { link.SourceProviderId }
                .Concat(known.ProviderIdentities.Select(item => item.ProviderId))
                .Concat(playlist.Overrides.Values.Select(item => item.Effective?.TargetProviderId)
                    .OfType<string>())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : await _providerGateway.GetPlayableProviderOrderAsync(actor, cancellationToken);
        playlist.ProviderPolicy = _effectivePolicies == null ? null :
            await _effectivePolicies.ResolveForUserAsync(viewerUserId, cancellationToken);
    }

    // Matches the songs whose stored match was made from another library, version of the song or set of rules.
    private async Task MatchChangedSongsAsync(PlaylistMatching playlist, TrackMatchDecisionEngine effectiveMatcher, CancellationToken cancellationToken)
    {
        var (link, snapshot) = (playlist.Link, playlist.Snapshot);
        var pending = new Dictionary<Guid, MatchDecisionInput>();
        foreach (var entry in playlist.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var song = playlist.Songs[entry.ExternalMetadataSnapshotId];
            if (pending.ContainsKey(song.Id))
                continue;
            var manual = playlist.Overrides.GetValueOrDefault(song.Id)?.Effective;
            var stored = playlist.Matches.GetValueOrDefault(song.Id);
            var automaticSource = playlist.ProviderPolicy?.IsAutomatic(song.ProviderId) != false;
            var candidates = automaticSource ? playlist.Candidates : _matcher.PrepareCandidates([]);
            var libraryRevision = automaticSource ? playlist.LibraryRevision : candidates.Revision;
            if (stored != null &&
                stored.SourceSnapshotVersion == song.SnapshotVersion &&
                stored.LibraryIndexRevision == libraryRevision &&
                stored.MatcherVersion == TrackMatchDecisionEngine.AlgorithmVersion &&
                stored.PolicyVersion == link.PolicyVersion)
                continue;

            var source = SourceTrack(playlist, song);
            var rejectedOverride =
                manual is { Decision: ManualOverrideDecision.Reject, LibraryTrackId: { } rejected } &&
                manual.MatcherVersion == TrackMatchDecisionEngine.AlgorithmVersion
                    ? new ScopedTrackMatchOverride(link.OwnerUserId, source.ProviderId, source.ExternalId, null, new HashSet<Guid> { rejected })
                    : null;
            var match = effectiveMatcher.Decide(
                new TrackMatchScope(link.OwnerUserId, link.TargetBackendInstanceId, link.ProviderAccountId, 1, snapshot.SnapshotVersion, playlist.LibraryIds),
                source,
                candidates,
                rejectedOverride);
            var recordingId = match.SelectedLibraryTrackId is { } selected && playlist.Library.TryGetValue(selected, out var matched)
                ? source.CanonicalRecordingId ?? matched.CanonicalRecordingId
                : null;
            var decided = MatchDecisionInput.FromDecision(
                song.Id,
                recordingId,
                match,
                (stored?.DecisionVersion ?? 0) + 1,
                song.SnapshotVersion,
                libraryRevision,
                link.PolicyVersion);
            pending[song.Id] = manual == null && automaticSource ? AlbumPlaceSuggestions.Keep(stored, decided, playlist.LibraryTrackIds.Contains) : decided;
        }
        if (pending.Count == 0) return;
        foreach (var saved in await _trackMatches.RecordDecisionsAsync(playlist.Execution, pending.Values, cancellationToken))
            playlist.Matches[saved.ExternalSnapshotId] = saved;
    }

    private static ExternalTrackMatchSnapshot SourceTrack(PlaylistMatching playlist, ExternalMetadataSnapshotRecord song)
    {
        using var payload = JsonDocument.Parse(song.PayloadJson);
        var root = payload.RootElement;
        var artists = root.GetProperty("Artists").EnumerateArray().Select(item => item.GetString()).Where(item => item != null).ToArray();
        var recordingId = song.ProviderTrackIdentityId.HasValue &&
                          playlist.SongIdentities.TryGetValue(song.ProviderTrackIdentityId.Value, out var identity)
            ? identity.CanonicalRecordingId
            : root.TryGetProperty("CanonicalRecordingId", out var canonical) &&
              canonical.ValueKind == JsonValueKind.String &&
              canonical.TryGetGuid(out var parsedCanonical)
                ? parsedCanonical
                : (Guid?)null;
        return new ExternalTrackMatchSnapshot(song.Id.ToString("N"), playlist.Link.SourceProviderId,
            song.ExternalIdHash, root.TryGetProperty("Title", out var title) ? title.GetString() ?? "Unknown" : "Unknown",
            artists.Length > 0 ? string.Join(", ", artists) : "Unknown",
            root.TryGetProperty("Album", out var album) ? album.GetString() : null, null,
            ReadDurationMilliseconds(root),
            root.TryGetProperty("Isrc", out var isrc) ? isrc.GetString() : null, TrackSnapshotMetadata.MusicBrainzRecordingId(root),
            root.TryGetProperty("IsExplicit", out var explicitValue) && explicitValue.ValueKind is JsonValueKind.True or JsonValueKind.False ? explicitValue.GetBoolean() : null,
            recordingId);
    }

    private static PersistedPlaylistMatchDecision DecisionFor(
        PlaylistMatching playlist, PlaylistSourceEntryRecord entry, ExternalMetadataSnapshotRecord song)
    {
        var manual = playlist.Overrides.GetValueOrDefault(song.Id)?.Effective;
        var stored = playlist.Matches[song.Id];
        var sourceIdentity = playlist.ServiceIdentities.FirstOrDefault(item =>
            song.ProviderTrackIdentityId.HasValue &&
            item.Id == song.ProviderTrackIdentityId.Value) ??
            playlist.ServiceIdentities.FirstOrDefault(item =>
                item.ProviderId.Equals(song.ProviderId, StringComparison.OrdinalIgnoreCase) &&
                item.ExternalIdHash == song.ExternalIdHash &&
                item.ResourceKind == ProviderResourceKind.Track);
        var canonicalId = stored.CanonicalRecordingId ?? sourceIdentity?.CanonicalRecordingId;
        var routeIdentities = canonicalId.HasValue
            ? playlist.ServiceIdentities.Where(item =>
                item.CanonicalRecordingId == canonicalId.Value &&
                item.ResourceKind == ProviderResourceKind.Track)
            : [];

        var classification = TrackClassifier.Classify(
            manual,
            stored,
            sourceIdentity,
            routeIdentities,
            playlist.ProviderOrder,
            playableLibraryTrackIds: playlist.LibraryTrackIds,
            providerPolicy: playlist.ProviderPolicy,
            sourceProviderId: song.ProviderId);
        var state = ToReviewState(classification.State);
        var libraryTrackId = classification.LibraryTrackId;
        var library = libraryTrackId.HasValue ? playlist.Library.GetValueOrDefault(libraryTrackId.Value) : null;
        var route = classification.RouteKind switch
        {
            TrackRouteKind.Local => new PlaylistResolvedRoute(
                TrackRouteKind.Local,
                libraryTrackId,
                library?.BackendItemId,
                library?.BackendInstanceId,
                library?.Protocol,
                library?.BackendLibraryId,
                CanonicalRecordingId: canonicalId),
            TrackRouteKind.External when classification.PrimaryProviderRoute is { } selected =>
                new PlaylistResolvedRoute(
                    TrackRouteKind.External,
                    ProviderId: selected.ProviderId,
                    ExternalId: selected.ExternalId,
                    CanonicalRecordingId: canonicalId),
            _ => new PlaylistResolvedRoute(
                TrackRouteKind.Unresolved,
                CanonicalRecordingId: canonicalId)
        };
        // What the matcher would have picked: its suggestion, or the best copy it held back only over the artists.
        var proposedId = state switch
        {
            TrackMatchReviewState.Suggested => libraryTrackId,
            TrackMatchReviewState.Unresolved when manual == null &&
                DeserializeStrings(stored.WarningsJson).Contains(TrackMatchDecisionEngine.WeakArtistEvidence) =>
                TrackMatchOverridePolicy.TopCandidateLibraryTrackId(stored.CandidateResultsJson),
            _ => null
        };
        return new PersistedPlaylistMatchDecision(entry.Id, song.Id, state,
            libraryTrackId, library?.BackendItemId, library?.BackendInstanceId, stored.Confidence,
            stored.Threshold, stored.DecisionVersion, DeserializeStrings(stored.ReasonsJson), DeserializeStrings(stored.WarningsJson),
            Route: route)
        {
            ProposedBackendItemId = proposedId is { } id && playlist.Library.TryGetValue(id, out var proposed) ? proposed.BackendItemId : null
        };
    }

    private static ImmutablePlaylistSourceSnapshot SourceSnapshot(PlaylistMatching playlist)
    {
        var snapshot = playlist.Snapshot;
        return new(snapshot.Id, playlist.Link.Id, snapshot.ProviderRevision, snapshot.Name,
            playlist.Entries.Select(entry =>
            {
                var song = playlist.Songs[entry.ExternalMetadataSnapshotId];
                var identity = song.ProviderTrackIdentityId is { } identityId
                    ? playlist.SongIdentities.GetValueOrDefault(identityId)
                    : null;
                return new ImmutablePlaylistSourceEntry(
                    entry.Id,
                    entry.SourcePosition,
                    entry.ExternalMetadataSnapshotId,
                    song.ExternalIdHash,
                    new PlaylistSourceIdentity(
                        song.ProviderId,
                        song.ProviderAccountId,
                        song.ExternalIdHash,
                        song.ProviderRevision,
                        song.SnapshotVersion,
                        identity?.ExternalId),
                    PlaylistPersistenceService.ReadSourceMetadata(song.PayloadJson));
            }),
            snapshot.Description, snapshot.ArtworkReferenceKey);
    }

    private static TrackMatchReviewState ToReviewState(TrackMatchState state) => state switch
    {
        TrackMatchState.Accepted => TrackMatchReviewState.Accepted,
        TrackMatchState.Pinned => TrackMatchReviewState.Pinned,
        TrackMatchState.Suggested => TrackMatchReviewState.Suggested,
        TrackMatchState.Rejected => TrackMatchReviewState.Rejected,
        TrackMatchState.Ambiguous => TrackMatchReviewState.Ambiguous,
        _ => TrackMatchReviewState.Unresolved
    };

    private static IReadOnlyList<string> DeserializeStrings(string json) =>
        JsonSerializer.Deserialize<string[]>(json) ?? [];

    private static long? ReadDurationMilliseconds(JsonElement root)
    {
        if ((root.TryGetProperty("DurationMilliseconds", out var value) ||
             root.TryGetProperty("durationMilliseconds", out value)) &&
            value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out var milliseconds))
            return milliseconds;
        return root.TryGetProperty("durationSeconds", out value) && value.TryGetDouble(out var seconds)
            ? checked((long)Math.Round(seconds * 1000d))
            : null;
    }
}
