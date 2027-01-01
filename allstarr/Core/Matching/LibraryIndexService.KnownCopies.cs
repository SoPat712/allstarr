using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Providers.Contracts;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

public sealed partial class LibraryIndexService
{
    private async Task<KnownCopies> ReadKnownCopiesAsync(AllstarrDbContext db, ProtocolExecutionContext context,
        EffectiveProviderPolicySnapshot? policy, BackendLibraryAccess access, IReadOnlyList<LibraryRecordingLookup> recordings,
        CancellationToken cancellationToken)
    {
        var userId = context.Principal!.UserId;
        var sources = recordings.Where(item => item.ProviderId != null && item.ExternalId != null)
            .Select(item => (ProviderId: item.ProviderId!, ExternalIdHash: CanonicalCatalogKeys.Hash(item.ExternalId!))).ToArray();
        var ids = recordings.Where(item => item.RecordingId.HasValue).Select(item => item.RecordingId!.Value).ToArray();
        var isrcs = recordings.Select(item => CleanIsrc(item.Isrc)).OfType<string>().ToArray();
        var (storedSnapshots, snapshotsByRecording, recordingsBySnapshot) = await StoredServiceSongsAsync(db, context, userId, sources, ids, cancellationToken);
        var snapshots = storedSnapshots.GroupBy(item => (item.ProviderId, item.ExternalIdHash))
            .ToDictionary(group => group.Key, group => group.First());
        var overrideSources = sources.Concat(storedSnapshots.Select(item => (item.ProviderId, item.ExternalIdHash))).Distinct().ToArray();
        var overrides = (await ManualTrackOverrides.LoadAsync(db, userId, overrideSources, cancellationToken))
            .GroupBy(item => (item.SourceProviderId, item.SourceExternalIdHash))
            .ToDictionary(group => group.Key, group => ManualTrackOverrides.Select(group, userId).Effective!);
        var pinnedIds = overrides.Values.Where(item => item.Decision == ManualOverrideDecision.Pin && item.LibraryTrackId.HasValue)
            .Select(item => item.LibraryTrackId!.Value).ToArray();
        // A stored service song is compared with the whole library; without one, only the songs an identifier names are read.
        var prepared = snapshots.Count > 0 ? await OwnershipCandidatesAsync(context, access, cancellationToken) : null;
        var tracks = prepared?.Tracks ?? OrderOwnershipTracks(await LibraryTrackAccess.Query(db, context, access).Where(item =>
            pinnedIds.Contains(item.Id) || item.CanonicalRecordingId.HasValue && ids.Contains(item.CanonicalRecordingId.Value) ||
            item.Isrc != null && isrcs.Contains(item.Isrc) || item.FileIsrc != null && isrcs.Contains(item.FileIsrc)).ToArrayAsync(cancellationToken));
        var copyIds = tracks.Where(item => item.CanonicalRecordingId.HasValue && ids.Contains(item.CanonicalRecordingId.Value))
            .Select(item => item.Id.ToString("N")).ToArray();
        var promoted = copyIds.Length == 0 ? [] : await db.AuditEvents.Where(item => item.Action == "promotion.library-linked" &&
            item.SubjectType == "library-track" && copyIds.Contains(item.SubjectId)).Select(item => item.SubjectId).ToArrayAsync(cancellationToken);
        var coded = isrcs.Length == 0 ? [] : recordings.Where(item => CleanIsrc(item.Isrc) != null).Select(item => item.RecordingId).OfType<Guid>()
            .Concat(recordingsBySnapshot.Values).Distinct().ToArray();
        var musicBrainzIds = coded.Length == 0 ? [] : await db.RecordingIdentifiers.AsNoTracking()
            .Where(item => coded.Contains(item.RecordingId) && item.Kind == RecordingIdentifierKinds.MusicBrainz).ToArrayAsync(cancellationToken);
        var engine = new TrackMatchDecisionEngine(new TrackMatchPolicy
        {
            LocalPriorityWindow = policy?.LocalPreferenceWindow ?? .07,
            ExplicitContent = policy?.Preferences.ExplicitFilter == "CleanOnly"
                ? ProviderExplicitContentPolicy.CleanOnly : ProviderExplicitContentPolicy.Allow
        });
        return new(context, policy, access, Mode)
        {
            Tracks = tracks,
            Promoted = promoted,
            Snapshots = snapshots,
            SnapshotsByRecording = snapshotsByRecording,
            RecordingsBySnapshot = recordingsBySnapshot,
            Overrides = overrides,
            MusicBrainzIds = musicBrainzIds.ToLookup(item => item.RecordingId, item => item.Value),
            Engine = engine,
            Candidates = prepared?.Candidates ?? engine.PrepareCandidates(tracks.Select(LocalCopyPreference.ToCandidate)),
            Words = recordings.Any(item => item.Facts != null)
                ? (await OwnershipCandidatesAsync(context, access, cancellationToken)).Words : null
        };

        ProviderUseMode Mode(string providerId) => policy?.GetProviderMode(providerId) ??
            (_registry?.TryGet(providerId, out var descriptor) == true
                ? descriptor!.DefaultUseMode : ProviderUseMode.Automatic);
    }

    // The library songs and stored service songs a set of lookups can match, and the rules that choose between them.
    private sealed class KnownCopies(ProtocolExecutionContext context, EffectiveProviderPolicySnapshot? policy,
        BackendLibraryAccess access, Func<string, ProviderUseMode> mode)
    {
        public required LibraryTrackRecord[] Tracks { get; init; }
        public required string?[] Promoted { get; init; }
        public required Dictionary<(string, string), ExternalMetadataSnapshotRecord> Snapshots { get; init; }
        public required Dictionary<Guid, ExternalMetadataSnapshotRecord> SnapshotsByRecording { get; init; }
        public required Dictionary<Guid, Guid> RecordingsBySnapshot { get; init; }
        public required Dictionary<(string, string), ManualTrackOverrideRecord> Overrides { get; init; }
        public required ILookup<Guid, string> MusicBrainzIds { get; init; }
        public required TrackMatchDecisionEngine Engine { get; init; }
        public required TrackMatchCandidateSet Candidates { get; init; }
        public required LibraryTrackWords? Words { get; init; }

        // The listener's own copy of the song, or null when it has none or a person or a setting rules it out.
        public LibraryTrackRecord? Find(LibraryRecordingLookup recording)
        {
            (string, string)? source = recording.ProviderId != null && recording.ExternalId != null
                ? (recording.ProviderId, CanonicalCatalogKeys.Hash(recording.ExternalId)) : null;
            var snapshot = source is { } key ? Snapshots.GetValueOrDefault(key) : null;
            snapshot ??= recording.RecordingId is { } knownId ? SnapshotsByRecording.GetValueOrDefault(knownId) : null;
            var manual = source is { } asked ? Overrides.GetValueOrDefault(asked) : null;
            manual ??= snapshot == null ? null : Overrides.GetValueOrDefault((snapshot.ProviderId, snapshot.ExternalIdHash));
            if (recording.RecordingId.HasValue && Tracks.FirstOrDefault(item => item.CanonicalRecordingId == recording.RecordingId &&
                    Promoted.Contains(item.Id.ToString("N"))) is { } promotedCopy)
                return promotedCopy;
            if (recording.ProviderId is { } providerId && mode(providerId) == ProviderUseMode.Off) return null;
            // A rejection or provider pin must never be replaced by an automatic local copy.
            if (manual != null)
                return manual.Decision == ManualOverrideDecision.Pin && manual.LibraryTrackId.HasValue
                    ? Tracks.FirstOrDefault(item => item.Id == manual.LibraryTrackId) : null;
            if (recording.ProviderId is { } automaticProvider && mode(automaticProvider) != ProviderUseMode.Automatic) return null;
            var isrc = CleanIsrc(recording.Isrc);
            var track = ByIdentifier(recording.RecordingId, isrc);
            if (snapshot != null && TrackSnapshotMetadata.MatchingSource(snapshot) is { } stored)
            {
                if (isrc != null && CleanIsrc(stored.Isrc) is { } storedIsrc && isrc != storedIsrc) return null;
                track = Compare(snapshot, stored with { Isrc = stored.Isrc ?? isrc }, track);
                // A song asked for by its code alone is the recording its stored copy is of.
                var recordingId = recording.RecordingId ?? RecordingsBySnapshot.GetValueOrDefault(snapshot.Id);
                if (track != null && IsAnotherVersion(recordingId, CleanIsrc(stored.Isrc) ?? isrc, stored, track)) return null;
            }
            // Without a shared identifier, search takes the library song with the same title, main artist and
            // length. The matcher's own decision on a stored copy of the service song stands.
            if (track == null && snapshot == null && recording.Facts is { } facts)
                track = Words?.SameRecording(facts, recording.RecordingId, isrc);
            return track;
        }

        // The matcher lets a file leave out a guest. With another code on another album it is a song of its own, unless
        // MusicBrainz says both are one recording. Until it has answered, the service plays the song that was asked for.
        private bool IsAnotherVersion(Guid recordingId, string? isrc, ExternalTrackMatchSnapshot source, LibraryTrackRecord track) =>
            LocalCopyPreference.GuestUnderAnotherCode(isrc, source.Title, source.Artist, source.Album, track) &&
            !(track.MusicBrainzRecordingId is { Length: > 0 } file && MusicBrainzIds[recordingId].Contains(file, StringComparer.OrdinalIgnoreCase));

        private LibraryTrackRecord? ByIdentifier(Guid? recordingId, string? isrc)
        {
            var track = recordingId.HasValue
                ? Tracks.FirstOrDefault(item => item.CanonicalRecordingId == recordingId &&
                    (isrc == null || string.IsNullOrWhiteSpace(item.Isrc) || CleanIsrc(item.Isrc) == isrc)) : null;
            return track ?? (isrc == null ? null : Tracks.FirstOrDefault(item => (item.Isrc == isrc || item.FileIsrc == isrc) &&
                (!recordingId.HasValue || !item.CanonicalRecordingId.HasValue || item.CanonicalRecordingId == recordingId)));
        }

        private LibraryTrackRecord? Compare(ExternalMetadataSnapshotRecord snapshot, ExternalTrackMatchSnapshot source, LibraryTrackRecord? named)
        {
            var scope = new TrackMatchScope(context.Principal!.UserId, context.BackendInstanceId,
                snapshot.ProviderAccountId, 2, snapshot.SnapshotVersion, access.LibraryIds.ToHashSet(StringComparer.Ordinal));
            var match = Engine.Decide(scope, source, Candidates);
            if (match.State == TrackMatchReviewState.Accepted) return Tracks.First(item => item.Id == match.SelectedLibraryTrackId);
            return named != null && LocalCopyPreference.KnownRecordingMatches(source, LocalCopyPreference.ToCandidate(named)) &&
                (policy?.Preferences.ExplicitFilter != "CleanOnly" ||
                 TrackMatchSignals.Explicitness(LocalCopyPreference.ToCandidate(named)) == false) ? named : null;
        }
    }
}
