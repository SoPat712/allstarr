using System.Text.Json;
using allstarr.Core.Artwork;
using allstarr.Core.Music;
using allstarr.Core.Providers.AppleMusicKit;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Domain;

namespace allstarr.Core.Matching;

/// <summary>What the rows of one review share: the library songs, the known service ids, and who is looking.</summary>
internal sealed record TrackMatchReviewIndex(
    IReadOnlyDictionary<Guid, LibraryTrackRecord> Tracks,
    IReadOnlyDictionary<Guid, ProviderTrackIdentityRecord[]> Identities,
    IReadOnlyCollection<string> PlayableProviders,
    Guid ViewerUserId,
    bool IsAdministrator,
    EffectiveProviderPolicySnapshot? ProviderPolicy = null)
{
    public TrackRouteLibrary Routes { get; } = new(Tracks.Values);
    public IReadOnlySet<Guid> TrackIds { get; } = Tracks.Keys.ToHashSet();
    public IReadOnlySet<string> PlayableProviderSet { get; } = PlayableProviders.ToHashSet(StringComparer.Ordinal);
}

/// <summary>
/// One song on the Matches page. Rows are kept and shared by requests, so what only the shown rows need is built on demand.
/// </summary>
internal sealed class TrackMatchReviewRow
{
    private readonly TrackMatchReviewIndex _index;
    private readonly ExternalMetadataSnapshotRecord _snapshot;
    private readonly TrackMatchRecord? _decision;
    private readonly ManualTrackOverrideLayers _layers;
    private readonly ProviderTrackIdentityRecord? _sourceIdentity;
    private readonly ExternalMetadataSnapshotRecord? _mediaSnapshot;
    private readonly TrackRouteProjection _projection;
    private readonly DurableProviderRoute? _route;
    private readonly ProviderTrackIdentityRecord[] _providerIdentities;
    private readonly List<ManualAuthorityRow> _authorities;

    public TrackMatchReviewRow(
        TrackMatchReviewIndex index,
        ExternalMetadataSnapshotRecord snapshot,
        TrackMatchRecord? decision,
        ManualTrackOverrideLayers layers,
        ProviderTrackIdentityRecord? sourceIdentity,
        ExternalMetadataSnapshotRecord? mediaSnapshot = null,
        IReadOnlyList<string>? playlistNames = null)
    {
        (_index, _snapshot, _decision, _layers) = (index, snapshot, decision, layers);
        (_sourceIdentity, _mediaSnapshot) = (sourceIdentity, mediaSnapshot);
        var recordingId = decision?.CanonicalRecordingId ?? sourceIdentity?.CanonicalRecordingId;
        _projection = TrackRouteProjector.Project(snapshot, decision, layers.Effective, sourceIdentity, index.Routes,
            recordingId.HasValue ? index.Identities.GetValueOrDefault(recordingId.Value) ?? [] : [],
            index.PlayableProviders, index.ProviderPolicy);
        _route = State is TrackMatchState.Accepted or TrackMatchState.Pinned ? _projection.PrimaryProviderRoute : null;
        _providerIdentities = _projection.ProviderIdentities
            .DistinctBy(item => (AppleMusicClient.NormalizeProviderId(item.ProviderId), item.ExternalId)).ToArray();
        _authorities = layers.All.Select(authority => new ManualAuthorityRow(
            authority.Id,
            authority.Decision == ManualOverrideDecision.Reject ? "rejection" :
                authority.TargetProviderId != null ? "provider_match" : "local_match",
            authority.Revision,
            snapshot.Id,
            authority.Reason,
            authority.CreatedAt,
            authority.Id == layers.Effective?.Id && (authority.Decision != ManualOverrideDecision.Reject ||
                TrackMatchOverridePolicy.IsEffectiveRejection(authority, decision)),
            authority.OwnerUserId.HasValue ? "personal" : "household",
            authority.OwnerUserId == index.ViewerUserId || authority.OwnerUserId == null && index.IsAdministrator,
            authority.TargetProviderId,
            authority.TargetExternalId)).ToList();
        HasManualMatch = _authorities.Any(item => item.Kind != "rejection");
        HasManualRejection = _authorities.Any(item => item.Kind == "rejection");
        PlaysFrom = _route != null ? AppleMusicClient.NormalizeProviderId(_route.ProviderId) : LocalTrack != null ? "local" : null;
        PlaylistNames = playlistNames ?? [];
        var labels = TrackMatchReviewCandidates.Metadata(snapshot.PayloadJson);
        (Title, Artist, Album) = (labels.Title ?? "", labels.Artist ?? "", labels.Album ?? "");
    }

    public TrackMatchState State => _projection.ReviewState;
    public double? Confidence => _decision?.Confidence;
    public DateTimeOffset? DecidedAt => _decision?.DecidedAt;
    public Guid? DecisionId => _decision?.Id;
    public string ProviderId => _snapshot.ProviderId;
    public LibraryTrackRecord? LocalTrack => _projection.LibraryTrack;
    public bool HasManualMatch { get; }
    public bool HasManualRejection { get; }
    public string Title { get; }
    public string Artist { get; }
    public string Album { get; }
    public IReadOnlyList<string> PlaylistNames { get; }

    /// <summary>Where the song plays from now: a service id, "local" for a library song, or nothing while it has no match.</summary>
    public string? PlaysFrom { get; }

    /// <summary>The service copy the song plays from. Each call makes its own, so a request can fill in what it shows.</summary>
    public TrackMatchTargetLookup? TargetLookup(TrackMatchRecord? full) =>
        _route != null && TrackMatchTargetResolver.Create(_projection, full ?? _decision) is { } target
            ? new(_projection.CanonicalRecordingId, _snapshot.OwnerUserId, target, _snapshot, _route.IsManual)
            : null;

    /// <summary>Everything the page shows of the song; <paramref name="full"/> is its decision with the candidates.</summary>
    public object Details(TrackMatchTarget? target, TrackMatchRecord? full)
    {
        var metadata = TrackMatchReviewCandidates.Metadata(_snapshot.PayloadJson);
        var measured = new Song();
        if (_mediaSnapshot != null)
        {
            try
            {
                if (JsonSerializer.Deserialize<TrackMediaFacts>(_mediaSnapshot.PayloadJson) is { Media: not null } facts)
                    facts.Apply(measured);
            }
            catch (JsonException) { }
        }
        var measuredDuration = measured.PreciseDuration is { } duration ? (long?)Math.Round(duration.TotalMilliseconds) : null;
        var sourceDuration = measuredDuration ?? metadata.DurationMilliseconds;
        var sourceArtworkUrl = metadata.ArtworkUrl == null
            ? ProviderArtworkFallback.CoverPath(_snapshot.ProviderId)
            : SourceArtworkUrl(_snapshot.Id);
        var candidateArtworkUrl = LocalTrack?.CoverArtReference == null
            ? null
            : LocalArtworkUrl(LocalTrack.BackendItemId);
        return new
        {
            externalSnapshotId = _snapshot.Id,
            providerId = _snapshot.ProviderId,
            providerAccountId = _snapshot.ProviderAccountId,
            state = State.ToString().ToLowerInvariant(),
            decisionSource = _authorities.Count > 0
                ? "manual_authority"
                : _decision != null
                    ? "track_match_decision"
                    : _sourceIdentity != null
                        ? "canonical_provider_identity"
                        : "unresolved",
            confidence = _decision?.Confidence,
            threshold = _decision?.Threshold,
            decisionVersion = _decision?.DecisionVersion,
            algorithmVersion = _decision?.MatcherVersion,
            policyVersion = _decision?.PolicyVersion,
            sourceSnapshotVersion = _decision?.SourceSnapshotVersion,
            libraryIndexRevision = _decision?.LibraryIndexRevision,
            canonicalRecordingId = _projection.CanonicalRecordingId,
            libraryTrackId = LocalTrack?.Id,
            overrideId = _layers.Effective?.Id,
            overrideRevision = _layers.Effective?.Revision,
            manualAuthorities = _authorities,
            allowedAuthorityScopes = _index.IsAdministrator ? new[] { "personal", "household" } : ["personal"],
            effectiveAuthorityScope = _layers.EffectiveScope,
            title = metadata.Title,
            searchQuery = metadata.Title ?? string.Empty,
            artist = metadata.Artist,
            album = metadata.Album,
            playlistNames = PlaylistNames,
            artworkUrl = metadata.ArtworkUrl == null ? candidateArtworkUrl ?? sourceArtworkUrl : sourceArtworkUrl,
            sourceArtworkUrl,
            candidateArtworkUrl,
            isrc = metadata.Isrc,
            isExplicit = metadata.IsExplicit,
            durationMilliseconds = sourceDuration,
            media = ReportedMedia(measured),
            durationProvenance = sourceDuration.HasValue
                ? metadata.DurationProvenance ?? _snapshot.ProviderId
                : null,
            durationRetrievedAt = sourceDuration.HasValue
                ? (DateTimeOffset?)(measuredDuration.HasValue ? _mediaSnapshot!.RetrievedAt : _snapshot.RetrievedAt)
                : null,
            localTrack = LocalTrack == null ? null : new
            {
                id = LocalTrack.Id,
                backendItemId = LocalTrack.BackendItemId,
                backendLibraryId = LocalTrack.BackendLibraryId,
                title = LocalTrack.Title,
                artist = LocalTrack.Artist,
                album = LocalTrack.Album,
                durationMilliseconds = LocalTrack.DurationMilliseconds,
                durationProvenance = LocalTrack.DurationProvenance,
                durationRetrievedAt = LocalTrack.DurationRetrievedAt,
                artworkUrl = candidateArtworkUrl,
                providerIds = ParseObject(LocalTrack.ProviderIdsJson)
            },
            target,
            providerIdentities = _providerIdentities.Select(item => new
            {
                id = item.Id,
                providerId = AppleMusicClient.NormalizeProviderId(item.ProviderId),
                externalId = item.ExternalId,
                scope = item.Scope.ToString(),
                verification = item.Verification.ToString(),
                verificationMethod = item.VerificationMethod,
                revision = item.Revision
            }).ToArray(),
            candidates = TrackMatchReviewCandidates.Build(
                _snapshot, full ?? _decision, _projection, _index.Tracks, _index.PlayableProviderSet, _index.TrackIds),
            reasons = _decision == null && _sourceIdentity != null
                ? ["Existing canonical provider identity is available."]
                : TrackMatchReviewCandidates.ParseArray(_decision?.ReasonsJson),
            warnings = TrackMatchReviewCandidates.ParseArray(_decision?.WarningsJson),
            decidedAt = _decision?.DecidedAt,
            reviewedAt = _authorities.Count == 0
                ? null
                : (DateTimeOffset?)_authorities.Max(item => item.CreatedAt)
        };
    }

    /// <summary>Only what the bulk actions read, so selecting thousands of songs stays small.</summary>
    public object Selection(TrackMatchRecord? full)
    {
        var metadata = TrackMatchReviewCandidates.Metadata(_snapshot.PayloadJson);
        return new
        {
            externalSnapshotId = _snapshot.Id,
            providerId = _snapshot.ProviderId,
            title = metadata.Title,
            artist = metadata.Artist,
            target = _route == null ? null
                : new { providerId = AppleMusicClient.NormalizeProviderId(_route.ProviderId), externalId = _route.ExternalId },
            localTrack = LocalTrack == null ? null : new { id = LocalTrack.Id, backendItemId = LocalTrack.BackendItemId, title = LocalTrack.Title },
            providerIdentities = _providerIdentities.Select(item => new
            {
                providerId = AppleMusicClient.NormalizeProviderId(item.ProviderId),
                externalId = item.ExternalId,
                scope = item.Scope.ToString(),
                verification = item.Verification.ToString()
            }),
            candidates = TrackMatchReviewCandidates.Build(
                _snapshot, full ?? _decision, _projection, _index.Tracks, _index.PlayableProviderSet, _index.TrackIds, routesOnly: true),
            manualAuthorities = _authorities,
            allowedAuthorityScopes = _index.IsAdministrator ? new[] { "personal", "household" } : ["personal"]
        };
    }

    internal static string LocalArtworkUrl(string backendItemId) =>
        $"/api/admin/downloads/artwork/{Uri.EscapeDataString(backendItemId)}";

    internal static string SourceArtworkUrl(Guid externalSnapshotId) =>
        $"/api/admin/track-matches/{externalSnapshotId}/artwork";

    internal static object? ReportedMedia(Song song)
    {
        var codec = MediaToken(song.Codec);
        var container = MediaToken(song.Container);
        var bitrate = song.Bitrate > 0 ? song.Bitrate : null;
        var sampleRate = song.SampleRate > 0 ? song.SampleRate : null;
        var bitDepth = codec is "mp3" or "aac" or "opus" or "vorbis"
            ? null
            : song.BitDepth > 0 ? song.BitDepth : null;
        var channels = song.Channels > 0 ? song.Channels : null;
        return codec == null && container == null && bitrate == null && sampleRate == null &&
               bitDepth == null && channels == null
            ? null
            : new { codec, container, bitrate, sampleRate, bitDepth, channels };
    }

    private static string? MediaToken(string? value)
    {
        var token = value?.Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(token) || token.Length > 32 || token == "unknown" ||
               !char.IsAsciiLetterOrDigit(token[0]) ||
               token.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-'))
            ? null
            : token;
    }

    internal static object ParseObject(string? json)
    { try { return JsonSerializer.Deserialize<Dictionary<string, string>>(json ?? "{}") ?? []; } catch (JsonException) { return new Dictionary<string, string>(); } }

    private sealed record ManualAuthorityRow(
        Guid Id,
        string Kind,
        long Revision,
        Guid AuthoritySnapshotId,
        string Reason,
        DateTimeOffset CreatedAt,
        bool Effective,
        string Scope,
        bool CanEdit,
        string? TargetProviderId = null,
        string? TargetExternalId = null);
}
