using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.Storage;
using allstarr.Providers.Contracts;
using allstarr.Services.Common;

namespace allstarr.Core.Matching;

public enum TrackMatchReviewState
{
    Unresolved = 0,
    Suggested = 1,
    Accepted = 2,
    Rejected = 3,
    Pinned = 4,
    Ambiguous = 5
}

public sealed record TrackMatchScope(
    Guid UserId,
    string BackendInstanceId,
    Guid? ProviderAccountId,
    int PolicyVersion,
    long SourceSnapshotVersion,
    IReadOnlySet<string> AccessibleLibraryIds);

public sealed record ExternalTrackMatchSnapshot(
    string SnapshotId,
    string ProviderId,
    string ExternalId,
    string Title,
    string Artist,
    string? Album,
    string? AlbumArtist,
    long? DurationMilliseconds,
    string? Isrc,
    string? MusicBrainzRecordingId,
    bool? IsExplicit,
    Guid? CanonicalRecordingId = null)
{
    public string? DurationProvenance { get; init; }

    public IReadOnlyList<string>? MusicBrainzRecordingIsrcs { get; init; }

    public IReadOnlyDictionary<string, string>? ExactProviderAliases { get; init; }
}

public sealed record LocalTrackMatchCandidate(
    Guid LibraryTrackId,
    Guid? OwnerUserId,
    string BackendInstanceId,
    string? BackendLibraryId,
    string BackendItemId,
    Guid? CanonicalRecordingId,
    string Title,
    string Artist,
    string? Album,
    string? AlbumArtist,
    long? DurationMilliseconds,
    string? Isrc,
    string? MusicBrainzRecordingId,
    bool? IsExplicit,
    IReadOnlyDictionary<string, string>? ProviderTrackIds = null,
    bool IsLocal = true,
    bool IsBestVersion = false,
    string? ExternalProvider = null)
{
    public string? FileFormat { get; init; }
    public DateTimeOffset SourceModifiedAt { get; init; }
    /// <summary>The recording code in the library song's own file: proof when it is the source's code, and nothing otherwise.</summary>
    public string? FileIsrc { get; init; }
}

public sealed record ScopedTrackMatchOverride(
    Guid UserId,
    string ProviderId,
    string ExternalId,
    Guid? PinnedLibraryTrackId,
    IReadOnlySet<Guid>? RejectedLibraryTrackIds = null);

public sealed record TrackMatchCandidateScore(
    Guid LibraryTrackId,
    string BackendItemId,
    double Confidence,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<string> Warnings,
    IReadOnlyDictionary<string, double>? Components = null,
    string? Title = null,
    string? Artist = null,
    string? Album = null,
    long? DurationMilliseconds = null,
    string? SourceIsrc = null,
    string? CandidateIsrc = null,
    IReadOnlyDictionary<string, string>? ProviderTrackIds = null,
    string? NormalizedSourceTitle = null,
    string? NormalizedCandidateTitle = null,
    double? ArtistOverlap = null,
    double? AlbumEvidence = null,
    long? DurationDeltaMilliseconds = null,
    bool IsLocal = true,
    bool IsBestVersion = false)
{
    public string? FileFormat { get; init; }
    public DateTimeOffset SourceModifiedAt { get; init; }
    public bool? IsExplicit { get; init; }
    public string? AlbumArtist { get; init; }
    public Guid? CanonicalRecordingId { get; init; }
    public string? MusicBrainzRecordingId { get; init; }
    public int CandidateOrder { get; init; }
    public ExternalTrackMatchSnapshot? Source { get; init; }
    public IReadOnlyList<string>? ProviderPriority { get; init; }
    public TrackMatchPolicy? Policy { get; init; }
    public bool CandidatesTruncated { get; init; }
}

public sealed record TrackMatchDecision(
    TrackMatchReviewState State,
    Guid? SelectedLibraryTrackId,
    string? SelectedBackendItemId,
    double Confidence,
    IReadOnlyList<TrackMatchCandidateScore> Candidates,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<string> Warnings,
    int PolicyVersion,
    long SourceSnapshotVersion,
    double AcceptThreshold = 0.88,
    double SuggestThreshold = 0.72,
    double AmbiguityDelta = 0.005,
    bool RequiresReview = false);

public sealed class TrackMatchPolicy
{
    public ProviderExplicitContentPolicy ExplicitContent { get; init; } = ProviderExplicitContentPolicy.Allow;

    public double LocalPriorityWindow { get; init; } = 0.07;

    public IReadOnlyList<double> ProviderPriorityWindows { get; init; } = [0.05, 0.03, 0.01];

    public double AcceptThreshold { get; init; } = 0.88;

    public double SuggestThreshold { get; init; } = 0.72;

    public double AmbiguityDelta { get; init; } = 0.005;

    public int DurationToleranceSeconds { get; init; } = 8;

    public void Validate()
    {
        if (LocalPriorityWindow is < 0 or > 1 ||
            ProviderPriorityWindows == null ||
            ProviderPriorityWindows.Any(window => window is < 0 or > 1) ||
            AcceptThreshold is <= 0 or > 1 ||
            SuggestThreshold is < 0 or > 1 ||
            SuggestThreshold > AcceptThreshold ||
            AmbiguityDelta is < 0 or > 1 ||
            DurationToleranceSeconds < 0)
        {
            throw new InvalidOperationException("The track match policy is invalid.");
        }
    }
}

public sealed class TrackMatchDecisionEngine
{
    public const string AlgorithmVersion = "library-primary-v36";
    private const double ScoreEpsilon = 0.0000001;

    private readonly TrackMatchPolicy _policy;

    public TrackMatchDecisionEngine(TrackMatchPolicy? policy = null)
    {
        _policy = policy ?? new TrackMatchPolicy();
        _policy.Validate();
    }

    public TrackMatchDecisionEngine WithLocalPriorityWindow(
        double value, ProviderExplicitContentPolicy? explicitContent = null) => new(new TrackMatchPolicy
        {
            LocalPriorityWindow = value,
            ExplicitContent = explicitContent ?? _policy.ExplicitContent,
            ProviderPriorityWindows = _policy.ProviderPriorityWindows,
            AcceptThreshold = _policy.AcceptThreshold,
            SuggestThreshold = _policy.SuggestThreshold,
            AmbiguityDelta = _policy.AmbiguityDelta,
            DurationToleranceSeconds = _policy.DurationToleranceSeconds
        });

    /// <summary>
    /// A number for the library a match was made from; a match with another number is made again. Explicit ratings stay out of
    /// it: they belong to the recording, and only some callers look them up, so the others took every match for outdated.
    /// </summary>
    public static long LibraryIndexRevision(IEnumerable<LocalTrackMatchCandidate> candidates)
    {
        var json = JsonSerializer.Serialize(candidates
            .OrderBy(candidate => candidate.LibraryTrackId)
            .Select(candidate => new
            {
                candidate.LibraryTrackId,
                candidate.CanonicalRecordingId,
                candidate.Title,
                candidate.Artist,
                candidate.Album,
                candidate.AlbumArtist,
                candidate.DurationMilliseconds,
                Isrc = candidate.Isrc ?? candidate.FileIsrc,
                candidate.MusicBrainzRecordingId,
                candidate.IsLocal,
                candidate.FileFormat,
                candidate.SourceModifiedAt,
                ProviderTrackIds = candidate.ProviderTrackIds?.OrderBy(item => item.Key)
            }));
        return BinaryPrimitives.ReadInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    public TrackMatchCandidateSet PrepareCandidates(IEnumerable<LocalTrackMatchCandidate> candidates)
    {
        var items = candidates.ToArray();
        return new(new TrackMatchCandidateIndex(items), LibraryIndexRevision(items));
    }

    public IReadOnlyList<TrackMatchCandidateScore> ScoreCandidates(
        ExternalTrackMatchSnapshot source,
        IEnumerable<LocalTrackMatchCandidate> candidates,
        IReadOnlyList<string>? providerPriority = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(candidates);
        ValidateSource(source);
        if (!HasLabels(source)) return [];
        var singleAlbum = TrackMatchSignals.SourceAlbumIsSingle(source);
        var scored = candidates
            .Where(candidate => _policy.ExplicitContent != ProviderExplicitContentPolicy.CleanOnly || candidate.IsExplicit == false)
            .Select(candidate => candidate with
            {
                IsExplicit = TrackMatchSignals.Explicitness(candidate),
                Isrc = string.IsNullOrWhiteSpace(candidate.Isrc) && TrackMatchSignals.FileCodeNamesSource(source, candidate)
                    ? candidate.FileIsrc : candidate.Isrc
            })
            .Select(candidate => new RankedCandidate(
                candidate,
                ScoreCandidate(source, candidate, singleAlbum),
                Priority(candidate, providerPriority)))
            .ToArray();
        var albumArrangements = FuzzyMatcher.RecordingVersionTags(source.Album);
        if (albumArrangements.Contains("instrumental") || albumArrangements.Contains("karaoke"))
        {
            var matchingArrangements = scored.Where(candidate => IsAcceptanceQualified(candidate.Score) &&
                FuzzyMatcher.SourceAlbumMarkersMatch(source.Title, source.Album, candidate.Candidate.Album)).ToArray();
            scored = scored.Select(candidate =>
                TrackMatchSignals.SourceAlbumRequiresConfirmation(source, candidate.Candidate, _policy.DurationToleranceSeconds) &&
                (source.IsExplicit == true ||
                 TrackMatchSignals.HasStrongDuration(source) && source.DurationMilliseconds is > 0 && candidate.Candidate.DurationMilliseconds is > 0 &&
                 !TrackMatchSignals.DurationMismatch(source, candidate.Candidate, _policy.DurationToleranceSeconds) &&
                 !matchingArrangements.Any(other => other.Candidate.DurationMilliseconds is > 0 &&
                     Math.Abs(source.DurationMilliseconds.Value - other.Candidate.DurationMilliseconds.Value) <
                     Math.Abs(source.DurationMilliseconds.Value - candidate.Candidate.DurationMilliseconds.Value)))
                    ? candidate with { Score = ScoreCandidate(source, candidate.Candidate, singleAlbum, allowVocalSourceAlbumMarkers: true) }
                    : candidate).ToArray();
        }
        if (singleAlbum)
        {
            var recordingProviders = RecordingCorroboration(scored.Where(candidate =>
                    !candidate.Candidate.IsLocal && IsAcceptanceQualified(candidate.Score) &&
                    TrackMatchSignals.ExactRecordingFieldsMatch(source, candidate.Candidate))
                .Select(candidate => candidate.Candidate), distinctProvidersOnly: true);
            var corroboratedRecordings = scored.Where(candidate => !candidate.Candidate.IsLocal &&
                IsAcceptanceQualified(candidate.Score) && Corroboration(candidate.Candidate, recordingProviders) >= 2).ToArray();
            scored = scored.Select(candidate =>
                candidate.Score.Reasons.Contains("single_album_recording_corroborated") &&
                Corroboration(candidate.Candidate, recordingProviders) < 2 &&
                !(candidate.Candidate.IsLocal && string.IsNullOrWhiteSpace(candidate.Candidate.Isrc) &&
                  corroboratedRecordings.Any(other => SameAlbumEdition(candidate.Candidate.Album, other.Candidate.Album) == true &&
                      SameRecordingIdentity(candidate.Candidate, other.Candidate, source.Artist)))
                    ? candidate with { Score = ScoreCandidate(source, candidate.Candidate) }
                    : candidate).ToArray();
        }
        if (source.IsExplicit == false && scored.Any(candidate =>
                (candidate.Candidate.IsExplicit == false || FuzzyMatcher.HasCleanRecordingLabel(candidate.Candidate.Title)) &&
                candidate.Score.Confidence >= _policy.SuggestThreshold &&
                IsRecordingAllowed(candidate.Score) && HasStrongArtistEvidence(candidate.Score) &&
                HasDurationWithinTolerance(candidate.Score) && HasSameSemanticVersion(candidate.Score) &&
                HasSameTitleAnnotations(candidate.Score)))
        {
            scored = scored.Select(candidate => candidate.Candidate.IsExplicit == true
                ? candidate with
                {
                    Score = candidate.Score with
                    {
                        Confidence = 0,
                        Reasons = candidate.Score.Reasons.Append("clean_version_available").ToArray(),
                        Components = new Dictionary<string, double>(candidate.Score.Components ?? new Dictionary<string, double>())
                        {
                            ["recordingAllowed"] = 0,
                            ["explicitContent"] = 0
                        }
                    }
                }
                : candidate).ToArray();
        }
        var ranked = scored
            .OrderByDescending(candidate => candidate.Score.Confidence)
            .ThenBy(candidate => candidate.Score.LibraryTrackId)
            .ToArray();
        if (ranked.Length == 0) return [];

        var highestConfidence = ranked[0].Score.Confidence;
        var accepted = scored.Where(candidate => IsAcceptanceQualified(candidate.Score)).ToArray();
        var hasAllowedRecording = ranked.Any(candidate => IsRecordingAllowed(candidate.Score));
        var eligible = accepted.Length > 0 ? accepted : ranked
            .Where(candidate => candidate.Score.Confidence + candidate.Priority.Window + ScoreEpsilon >=
                                highestConfidence &&
                                (IsRecordingAllowed(candidate.Score) || !hasAllowedRecording));
        var corroboration = RecordingCorroboration(accepted.Select(candidate => candidate.Candidate));
        var preferred = accepted.Length > 0 && !accepted.Any(candidate => candidate.Candidate.IsLocal)
            ? accepted
                .OrderBy(candidate => candidate.Priority.Rank)
                .ThenByDescending(candidate => SameAlbumEdition(source.Album, candidate.Candidate.Album) == true)
                .ThenByDescending(candidate => FuzzyMatcher.SourceAlbumMarkersMatch(source.Title, source.Album, candidate.Candidate.Album))
                .ThenByDescending(candidate => !source.IsExplicit.HasValue &&
                    candidate.Candidate.IsExplicit == (_policy.ExplicitContent == ProviderExplicitContentPolicy.Allow))
                .ThenByDescending(candidate => Corroboration(candidate.Candidate, corroboration))
                .ThenByDescending(candidate => ReleasePreference(candidate.Candidate.Album))
                .ThenByDescending(candidate => candidate.Score.Confidence)
                .ToArray()
            : eligible
                .OrderByDescending(candidate => candidate.Candidate.IsLocal && IsAcceptanceQualified(candidate.Score))
                .ThenBy(candidate => candidate.Priority.Rank)
                .ThenByDescending(candidate => candidate.Score.Confidence)
                .ThenBy(candidate => candidate.Score.LibraryTrackId)
                .ToArray();
        var first = preferred[0];
        if (first.Candidate.IsLocal && IsAcceptanceQualified(first.Score))
        {
            var copy = preferred.Where(candidate => IsAcceptanceQualified(candidate.Score) &&
                    SameLibraryRecording(first.Candidate, candidate.Candidate))
                .OrderByDescending(candidate => LocalCopyPreference.FormatRank(candidate.Candidate.FileFormat))
                .ThenByDescending(candidate => candidate.Candidate.SourceModifiedAt)
                .ThenByDescending(candidate => candidate.Score.Confidence)
                .ThenBy(candidate => candidate.Candidate.LibraryTrackId)
                .FirstOrDefault();
            if (copy != null) preferred = new[] { copy }.Concat(preferred.Where(candidate => candidate != copy)).ToArray();
        }
        var selected = preferred[0];
        return preferred.Concat(ranked.Except(preferred))
            .Select(candidate => ExplainPrioritySelection(
                candidate,
                candidate.Score.LibraryTrackId == selected.Score.LibraryTrackId &&
                candidate.Score.LibraryTrackId != ranked[0].Score.LibraryTrackId))
            .ToArray();
    }

    internal static bool MatchesSourceVariant(ExternalTrackMatchSnapshot source, LocalTrackMatchCandidate candidate,
        int durationToleranceSeconds = 8, TrackMatchCandidateScore? score = null) =>
        (!source.IsExplicit.HasValue || !TrackMatchSignals.Explicitness(candidate).HasValue || source.IsExplicit == TrackMatchSignals.Explicitness(candidate)) &&
        (TrackMatchSignals.MusicBrainzIsrcMatches(source, candidate) && TrackMatchSignals.ExactRecordingFieldsMatch(source, candidate) ||
         TrackMatchSignals.WeakDurationIdentityMatches(source, candidate) &&
         (TrackMatchSignals.WeakDurationAlbumMatches(source, candidate) || score?.Components?.GetValueOrDefault("weakDurationAlbumAgreement") == 1) ||
         source.DurationMilliseconds is not > 0 || candidate.DurationMilliseconds is not > 0 ||
         Math.Abs(source.DurationMilliseconds.Value - candidate.DurationMilliseconds.Value) <= durationToleranceSeconds * 1000L) &&
        TrackMatchSignals.RecordingVersionsMatch(source, candidate, durationToleranceSeconds,
            score?.Components?.GetValueOrDefault("sourceAlbumVocalEvidence") == 1) &&
        FuzzyMatcher.TitleAnnotationsMatch(source.Title, source.Artist, candidate.Title, candidate.Artist);

    internal static bool? SameAlbumEdition(string? sourceAlbum, string? candidateAlbum)
    {
        var source = FuzzyMatcher.NormalizeAlbumForMatching(sourceAlbum);
        var candidate = FuzzyMatcher.NormalizeAlbumForMatching(candidateAlbum);
        return source.Length == 0 || candidate.Length == 0 ? null : source == candidate;
    }

    private TrackMatchCandidateScore ExplainPrioritySelection(
        RankedCandidate candidate,
        bool displacedHigherConfidence)
    {
        var components = new Dictionary<string, double>(
            candidate.Score.Components ?? new Dictionary<string, double>())
        {
            ["priorityWindow"] = candidate.Priority.Window,
            ["routingPriority"] = candidate.Priority.Rank,
            ["acceptanceQualified"] = IsAcceptanceQualified(candidate.Score) ? 1 : 0
        };
        return candidate.Score with
        {
            Components = components,
            Reasons = displacedHigherConfidence
                ? candidate.Score.Reasons
                    .Append(IsAcceptanceQualified(candidate.Score)
                        ? "accepted_route_priority_selected"
                        : candidate.Candidate.IsLocal
                        ? "local_priority_window_selected"
                        : "provider_priority_window_selected")
                    .ToArray()
                : candidate.Score.Reasons
        };
    }

    private CandidatePriority Priority(
        LocalTrackMatchCandidate candidate,
        IReadOnlyList<string>? providerPriority)
    {
        if (candidate.IsLocal) return new(0, _policy.LocalPriorityWindow);
        if (candidate.ProviderTrackIds == null || providerPriority == null) return CandidatePriority.Fallback;

        var providers = candidate.ProviderTrackIds.Keys
            .Select(NormalizeProvider)
            .ToHashSet(StringComparer.Ordinal);
        var ordered = providerPriority
            .Select(NormalizeProvider)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var index = Array.FindIndex(ordered, providers.Contains);
        return index < 0
            ? CandidatePriority.Fallback
            : new(index + 1, index < _policy.ProviderPriorityWindows.Count
                ? _policy.ProviderPriorityWindows[index]
                : 0);
    }

    internal static string NormalizeProvider(string provider) => ProviderIds.CompactKey(provider);

    public bool CanSkipProviderComparison(TrackMatchDecision decision) =>
        decision.State == TrackMatchReviewState.Accepted &&
        decision.Candidates.FirstOrDefault() is { IsLocal: true };

    internal static bool IsRoutableExternalCandidate(
        TrackMatchDecision decision, TrackMatchCandidateScore score) =>
        decision.State switch
        {
            TrackMatchReviewState.Accepted =>
                IsAcceptedExternalCandidate(score, decision.AcceptThreshold),
            TrackMatchReviewState.Suggested =>
                IsRecordingAllowed(score) &&
                score.Confidence >= decision.SuggestThreshold &&
                HasStrongArtistEvidence(score, decision.AcceptThreshold) &&
                HasDurationWithinTolerance(score) &&
                HasSameSemanticVersion(score) &&
                HasSameTitleAnnotations(score),
            _ => false
        };

    internal static bool IsAcceptedExternalCandidate(TrackMatchCandidateScore score, double acceptThreshold) =>
        IsRecordingAllowed(score) && score.Confidence >= acceptThreshold &&
        HasStrongArtistEvidence(score, acceptThreshold) && HasDurationWithinTolerance(score) &&
        HasSameSemanticVersion(score) && HasSameTitleAnnotations(score) && HasMatchingExplicitness(score) &&
        HasConfirmedSourceAlbum(score) && HasConfirmedRecording(score);

    private bool IsAcceptanceQualified(TrackMatchCandidateScore score) =>
        IsRecordingAllowed(score) && score.Confidence >= _policy.AcceptThreshold &&
        HasStrongArtistEvidence(score) &&
        HasDurationWithinTolerance(score) && HasCloseTitleWithoutDuration(score) &&
        HasSameSemanticVersion(score) &&
        HasSameTitleAnnotations(score) && HasMatchingExplicitness(score) && HasConfirmedSourceAlbum(score) &&
        HasConfirmedRecording(score);

    // With no song length to confirm it, a one-letter difference can be another song by the same artist.
    private static bool HasCloseTitleWithoutDuration(TrackMatchCandidateScore score) =>
        score.Components == null || score.Components.ContainsKey("duration") ||
        score.Components.GetValueOrDefault("title", 1) >= 0.9;

    private static bool HasConfirmedSourceAlbum(TrackMatchCandidateScore score) =>
        score.Components?.GetValueOrDefault("sourceAlbumConfirmation", 1) != 0;

    // Everything but one piece of evidence agrees, and only a person can say whether that one matters.
    private static bool HasConfirmedRecording(TrackMatchCandidateScore score) =>
        score.Components?.GetValueOrDefault("recordingConfirmation", 1) != 0;

    internal static bool AwaitsConfirmation(TrackMatchDecision decision) =>
        decision.Candidates.FirstOrDefault(item => item.LibraryTrackId == decision.SelectedLibraryTrackId) is { } score &&
        !HasConfirmedRecording(score);

    private static bool HasMatchingExplicitness(TrackMatchCandidateScore score) =>
        score.Components?.GetValueOrDefault("explicitContent", 1) != 0;

    private static bool IsRecordingAllowed(TrackMatchCandidateScore score) =>
        score.Components?.GetValueOrDefault("recordingAllowed", 1) != 0;

    private static bool HasSameSemanticVersion(TrackMatchCandidateScore score) =>
        score.Components == null || !score.Components.TryGetValue("versionTags", out var match) || match > 0;

    private static bool HasSameTitleAnnotations(TrackMatchCandidateScore score) =>
        score.Components == null || !score.Components.TryGetValue("titleAnnotations", out var match) || match > 0;

    private static bool HasDurationWithinTolerance(TrackMatchCandidateScore score) =>
        score.Components?.GetValueOrDefault("weakDurationAlbumAgreement") == 1 ||
        score.Components == null ||
        !score.Components.TryGetValue("duration", out var duration) ||
        duration >= 0.5;

    public TrackMatchDecision Decide(
        TrackMatchScope scope,
        ExternalTrackMatchSnapshot source,
        TrackMatchCandidateSet candidates,
        ScopedTrackMatchOverride? manualOverride = null,
        IReadOnlyList<string>? providerPriority = null)
    {
        // The songs the strongest evidence names settle most matches. When none of them is accepted (another length,
        // say), every song that any lookup finds is compared, or a wrong early hit would hide the right file.
        var closest = candidates.SelectClosest(source);
        var decision = Decide(scope, source, closest, manualOverride, providerPriority);
        if (decision.State is TrackMatchReviewState.Accepted or TrackMatchReviewState.Pinned) return decision;
        var all = candidates.Select(source);
        return all.Count == closest.Count ? decision : Decide(scope, source, all, manualOverride, providerPriority);
    }

    public TrackMatchDecision Decide(
        TrackMatchScope scope,
        ExternalTrackMatchSnapshot source,
        IReadOnlyList<LocalTrackMatchCandidate> candidates,
        ScopedTrackMatchOverride? manualOverride = null,
        IReadOnlyList<string>? providerPriority = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(candidates);
        ValidateScope(scope);
        ValidateSource(source);
        ValidateOverride(scope, source, manualOverride);
        if (!HasLabels(source))
            return Result(TrackMatchReviewState.Unresolved, null, 0, [], [], ["source_missing_title_or_artist"], scope);

        var scopedCandidates = candidates
            .Where(candidate => IsVisible(scope, candidate))
            .Select(candidate => candidate with
            {
                IsExplicit = _policy.ExplicitContent == ProviderExplicitContentPolicy.CleanOnly
                    ? candidate.IsExplicit : TrackMatchSignals.Explicitness(candidate)
            })
            .ToList();
        if (scopedCandidates.Select(candidate => candidate.LibraryTrackId).Distinct().Count() != scopedCandidates.Count)
        {
            throw new ArgumentException("A library track candidate may appear only once.", nameof(candidates));
        }

        var visible = scopedCandidates
            .Where(candidate => manualOverride?.RejectedLibraryTrackIds?.Contains(candidate.LibraryTrackId) != true)
            .ToList();
        if (manualOverride?.PinnedLibraryTrackId is { } pinnedId)
            return Pinned(scope, source, visible.SingleOrDefault(candidate => candidate.LibraryTrackId == pinnedId));

        var rankedScores = ScoreCandidates(source, visible, providerPriority);
        if (rankedScores.Count == 0)
        {
            return Result(
                scopedCandidates.Count > 0 && manualOverride?.RejectedLibraryTrackIds?.Count > 0
                    ? TrackMatchReviewState.Rejected
                    : TrackMatchReviewState.Unresolved,
                null,
                0,
                [],
                [],
                [scopedCandidates.Count > 0 ? "manual_override_rejected_all" : "no_indexed_candidate"],
                scope);
        }

        var inputOrder = visible.Select((candidate, index) => (candidate.LibraryTrackId, Index: index))
            .ToDictionary(item => item.LibraryTrackId, item => item.Index);
        var scores = rankedScores.Take(20).Select(score => score with
        {
            CandidateOrder = inputOrder[score.LibraryTrackId]
        }).ToList();
        scores[0] = scores[0] with
        {
            Source = source with
            {
                ExactProviderAliases = source.ExactProviderAliases?.Take(100)
                    .ToDictionary(item => item.Key, item => item.Value)
            },
            ProviderPriority = providerPriority?.Take(100).ToArray(),
            Policy = _policy,
            CandidatesTruncated = rankedScores.Count > scores.Count || providerPriority?.Count > 100 ||
                                  source.ExactProviderAliases?.Count > 100
        };
        var best = scores[0];
        var selected = visible[inputOrder[best.LibraryTrackId]];
        var runnerUp = RunnerUp(source, best, selected, rankedScores, visible, inputOrder, providerPriority);
        if (runnerUp != null &&
            best.Confidence >= _policy.SuggestThreshold &&
            best.Confidence - runnerUp.Confidence <= _policy.AmbiguityDelta)
        {
            return Result(
                TrackMatchReviewState.Ambiguous,
                null,
                best.Confidence,
                scores,
                best.Reasons,
                ["ambiguous_top_candidates"],
                scope);
        }

        var decisionScore = best.Confidence;
        var strongArtistEvidence = HasStrongArtistEvidence(best);
        var state = IsAcceptanceQualified(best)
            ? TrackMatchReviewState.Accepted
            : IsRecordingAllowed(best) && decisionScore >= _policy.SuggestThreshold && strongArtistEvidence && HasSameSemanticVersion(best)
                ? TrackMatchReviewState.Suggested
                : TrackMatchReviewState.Unresolved;
        return Result(
            state,
            state is TrackMatchReviewState.Accepted or TrackMatchReviewState.Suggested
                ? selected
                : null,
            decisionScore,
            scores,
            best.Reasons,
            ReviewReasons(state, best),
            scope);
    }

    // The song someone chose by hand, unless they can't see it or its explicitness isn't allowed.
    private TrackMatchDecision Pinned(TrackMatchScope scope, ExternalTrackMatchSnapshot source, LocalTrackMatchCandidate? pinned)
    {
        if (pinned == null)
            return Result(TrackMatchReviewState.Unresolved, null, 0, [], [], ["manual_override_target_not_visible"], scope);
        if (_policy.ExplicitContent == ProviderExplicitContentPolicy.CleanOnly && pinned.IsExplicit != false ||
            (source.IsExplicit == false || allstarr.Core.Music.CleanRecordingPolicy.RequiresCleanVersion(source.Title)) && pinned.IsExplicit == true)
            return Result(TrackMatchReviewState.Unresolved, null, 0, [], [], ["manual_override_target_not_allowed"], scope);
        return Result(TrackMatchReviewState.Pinned, pinned, 1, [Score(source, pinned, 1, ["manual_override_pinned"], [])],
            ["manual_override_pinned"], [], scope);
    }

    // The best-scored candidate that is another song than the selected one, so that the choice between them may be unclear.
    private TrackMatchCandidateScore? RunnerUp(ExternalTrackMatchSnapshot source, TrackMatchCandidateScore best,
        LocalTrackMatchCandidate selected, IReadOnlyList<TrackMatchCandidateScore> rankedScores,
        IReadOnlyList<LocalTrackMatchCandidate> visible, Dictionary<Guid, int> positions, IReadOnlyList<string>? providerPriority)
    {
        var selectedRank = Priority(selected, providerPriority).Rank;
        var bestQualifies = IsAcceptanceQualified(best);
        var bestIsVariant = MatchesSourceVariant(source, selected, _policy.DurationToleranceSeconds, best);
        var bestCarriesMarkers = FuzzyMatcher.CarriesSourceAlbumMarkers(source.Title, source.Album, selected.Title, selected.Album);
        var qualifiedIds = rankedScores.Where(IsAcceptanceQualified).Select(score => score.LibraryTrackId).ToHashSet();
        var corroboration = RecordingCorroboration(visible.Where(candidate => qualifiedIds.Contains(candidate.LibraryTrackId)).ToArray());
        return rankedScores.FirstOrDefault(score =>
        {
            if (score.LibraryTrackId == best.LibraryTrackId || !IsRecordingAllowed(score) ||
                bestQualifies && !HasSameSemanticVersion(score)) return false;
            var rival = visible[positions[score.LibraryTrackId]];
            return Priority(rival, providerPriority).Rank == selectedRank &&
                (!bestIsVariant || MatchesSourceVariant(source, rival, _policy.DurationToleranceSeconds, score)) &&
                // A copy without the version the source album names is another recording, not a rival.
                (!bestCarriesMarkers || FuzzyMatcher.CarriesSourceAlbumMarkers(source.Title, source.Album, rival.Title, rival.Album)) &&
                !SameLibraryRecording(selected, rival) &&
                !SameSongInLibrary(selected, rival) &&
                !OtherEditionOfSelected(source, selected, rival) &&
                !SameBareListing(source, selected, rival) &&
                !SameRecordingIdentity(selected, rival, source.Artist) &&
                (selected.IsLocal || !CanResolveProviderDuplicate(source, selected, rival, corroboration,
                    bestQualifies && qualifiedIds.Contains(score.LibraryTrackId)));
        });
    }

    private IReadOnlyList<string> ReviewReasons(TrackMatchReviewState state, TrackMatchCandidateScore best) => state switch
    {
        TrackMatchReviewState.Unresolved when !HasSameSemanticVersion(best) && best.Confidence < _policy.AcceptThreshold =>
            ["below_accept_threshold_review", "semantic_version_mismatch_review"],
        TrackMatchReviewState.Unresolved when !HasSameSemanticVersion(best) => ["semantic_version_mismatch_review"],
        TrackMatchReviewState.Suggested when !HasMatchingExplicitness(best) => ["explicitness_mismatch_review"],
        TrackMatchReviewState.Suggested when !HasConfirmedSourceAlbum(best) => ["source_album_marker_confirmation"],
        TrackMatchReviewState.Suggested when !HasSameTitleAnnotations(best) => ["title_annotation_mismatch_review"],
        TrackMatchReviewState.Suggested => ["below_accept_threshold_review"],
        TrackMatchReviewState.Unresolved when best.Confidence >= _policy.SuggestThreshold && !HasStrongArtistEvidence(best) =>
            [WeakArtistEvidence],
        TrackMatchReviewState.Unresolved => ["below_suggestion_threshold"],
        _ => []
    };

    private bool CanResolveProviderDuplicate(
        ExternalTrackMatchSnapshot source, LocalTrackMatchCandidate left, LocalTrackMatchCandidate right,
        IReadOnlyDictionary<string, int> corroboration, bool bothQualified)
    {
        var sameTitle = FuzzyMatcher.NormalizeTitleForMatching(left.Title, left.Artist, string.Join(", ", right.Artist, source.Artist)) ==
                        FuzzyMatcher.NormalizeTitleForMatching(right.Title, right.Artist, string.Join(", ", left.Artist, source.Artist));
        var sameArtists = FuzzyMatcher.SplitCredits(left.Artist).Select(FuzzyMatcher.NormalizeForMatching)
            .ToHashSet(StringComparer.Ordinal).SetEquals(
                FuzzyMatcher.SplitCredits(right.Artist).Select(FuzzyMatcher.NormalizeForMatching));
        if (!source.IsExplicit.HasValue && left.IsExplicit.HasValue && right.IsExplicit.HasValue &&
            left.IsExplicit != right.IsExplicit)
            return bothQualified && sameTitle && sameArtists &&
                   left.DurationMilliseconds is > 0 && right.DurationMilliseconds is > 0 &&
                   Math.Abs(left.DurationMilliseconds.Value - right.DurationMilliseconds.Value) <= _policy.DurationToleranceSeconds * 1000L &&
                   SameAlbumEdition(left.Album, right.Album) == true ||
                   SameAlbumEdition(source.Album, left.Album) != true || SameAlbumEdition(source.Album, right.Album) != true;
        var samePrimaryArtist = FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.SplitCredits(left.Artist).FirstOrDefault() ?? "") ==
                                FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.SplitCredits(right.Artist).FirstOrDefault() ?? "");
        if (bothQualified && sameTitle && samePrimaryArtist && string.IsNullOrWhiteSpace(source.Isrc) &&
            !(left.CanonicalRecordingId.HasValue && right.CanonicalRecordingId.HasValue &&
              left.CanonicalRecordingId != right.CanonicalRecordingId) &&
            !(TrackMatchSignals.RecordingIdentity(left) is { Length: > 0 } leftRecording &&
              TrackMatchSignals.RecordingIdentity(right) is { Length: > 0 } rightRecording &&
              !FuzzyMatcher.IdentifiersEqual(leftRecording, rightRecording)) &&
            FuzzyMatcher.RecordingVersionsMatch(left.Title, left.Album, right.Title, right.Album) &&
            Corroboration(left, corroboration) > Math.Max(1, Corroboration(right, corroboration)))
            return true;
        if (left.DurationMilliseconds is > 0 && right.DurationMilliseconds is > 0 &&
            Math.Abs(left.DurationMilliseconds.Value - right.DurationMilliseconds.Value) > _policy.DurationToleranceSeconds * 1000L ||
            !FuzzyMatcher.RecordingVersionsMatch(left.Title, left.Album, right.Title, right.Album) &&
            !(MatchesSourceVariant(source, left, _policy.DurationToleranceSeconds) &&
              MatchesSourceVariant(source, right, _policy.DurationToleranceSeconds))) return false;
        if (left.CanonicalRecordingId.HasValue && right.CanonicalRecordingId.HasValue &&
            left.CanonicalRecordingId != right.CanonicalRecordingId ||
            TrackMatchSignals.RecordingIdentity(left) is { Length: > 0 } leftId &&
            TrackMatchSignals.RecordingIdentity(right) is { Length: > 0 } rightId &&
            !FuzzyMatcher.IdentifiersEqual(leftId, rightId) ||
            left.Isrc is { Length: > 0 } && right.Isrc is { Length: > 0 } &&
            !FuzzyMatcher.IdentifiersEqual(left.Isrc, right.Isrc)) return false;
        return SameAlbumEdition(source.Album, left.Album) == true &&
               SameAlbumEdition(source.Album, right.Album) != true ||
               FuzzyMatcher.SourceAlbumMarkersMatch(source.Title, source.Album, left.Album) &&
               !FuzzyMatcher.SourceAlbumMarkersMatch(source.Title, source.Album, right.Album) ||
               source.DurationMilliseconds is > 0 && left.DurationMilliseconds is > 0 &&
               right.DurationMilliseconds is not > 0 &&
               Math.Abs(source.DurationMilliseconds.Value - left.DurationMilliseconds.Value) <= _policy.DurationToleranceSeconds * 1000L ||
               source.IsExplicit.HasValue && left.IsExplicit == source.IsExplicit && !right.IsExplicit.HasValue;
    }

    private static Dictionary<string, int> RecordingCorroboration(IEnumerable<LocalTrackMatchCandidate> candidates,
        bool distinctProvidersOnly = false) =>
        candidates.Where(candidate => !string.IsNullOrWhiteSpace(candidate.Isrc))
            .GroupBy(candidate => NormalizeIsrc(candidate.Isrc!), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.SelectMany(candidate =>
                    (candidate.ProviderTrackIds?.Keys ?? Enumerable.Empty<string>())
                    .Select(provider => NormalizeProvider(provider) +
                        (distinctProvidersOnly ? "" : ":" + FuzzyMatcher.NormalizeAlbumForMatching(candidate.Album))))
                .Distinct(StringComparer.Ordinal).Count(), StringComparer.Ordinal);

    private static int Corroboration(LocalTrackMatchCandidate candidate, IReadOnlyDictionary<string, int> counts) =>
        string.IsNullOrWhiteSpace(candidate.Isrc) ? 0 : counts.GetValueOrDefault(NormalizeIsrc(candidate.Isrc));

    private static string NormalizeIsrc(string value) => value.Replace("-", "", StringComparison.Ordinal).Trim().ToUpperInvariant();

    private static int ReleasePreference(string? album)
    {
        var normalized = FuzzyMatcher.NormalizeAlbumForMatching(album);
        if (new[] { "video album", "compilation", "playlist", "greatest hits" }.Any(normalized.Contains)) return -2;
        return new[] { "deluxe", "expanded", "anniversary" }.Any(normalized.Contains) ? -1 : 0;
    }

    private sealed record RankedCandidate(
        LocalTrackMatchCandidate Candidate,
        TrackMatchCandidateScore Score,
        CandidatePriority Priority);

    private readonly record struct CandidatePriority(int Rank, double Window)
    {
        public static CandidatePriority Fallback { get; } = new(int.MaxValue, 0);
    }

    /// <summary>Everything about the best candidate agrees except its artists.</summary>
    internal const string WeakArtistEvidence = "weak_artist_evidence_review";

    private bool HasStrongArtistEvidence(TrackMatchCandidateScore score) =>
        HasStrongArtistEvidence(score, _policy.AcceptThreshold);

    private static bool HasStrongArtistEvidence(TrackMatchCandidateScore score, double acceptThreshold) =>
        score.Components == null ||
        !score.Components.TryGetValue("artist", out var artistScore) ||
        artistScore >= 0.7 ||
        (score.Confidence >= acceptThreshold &&
         score.Components.GetValueOrDefault("primaryArtist") >= 0.98 &&
         score.Components.GetValueOrDefault("title") >= 0.98 &&
         score.Components.GetValueOrDefault("album") >= 0.98 &&
         score.Components.GetValueOrDefault("duration") >= 0.95);

    private TrackMatchCandidateScore ScoreCandidate(
        ExternalTrackMatchSnapshot source,
        LocalTrackMatchCandidate candidate,
        bool singleAlbumAgreement = false,
        bool allowVocalSourceAlbumMarkers = false)
    {
        var counterpart = _policy.ExplicitContent == ProviderExplicitContentPolicy.CleanOnly && source.IsExplicit != false && candidate.IsExplicit == false &&
            allstarr.Core.Music.CleanRecordingPolicy.IsCounterpart(
                new allstarr.Models.Domain.Song
                {
                    Id = $"ext-{source.ProviderId}-song-{source.ExternalId}",
                    Title = source.Title,
                    Artist = source.Artist,
                    Album = source.Album ?? "",
                    Duration = source.DurationMilliseconds is > 0 ? (int)(source.DurationMilliseconds.Value / 1000) : null
                },
                new allstarr.Models.Domain.Song
                {
                    Id = candidate.BackendItemId,
                    Title = candidate.Title,
                    Artist = candidate.Artist,
                    Album = candidate.Album ?? "",
                    Duration = candidate.DurationMilliseconds is > 0 ? (int)(candidate.DurationMilliseconds.Value / 1000) : null,
                    ExplicitContentLyrics = 0
                });
        var matchingSource = source with { Title = MatchingTitle(source.Title, source.Album, candidate.Album) };
        var matchingCandidate = candidate with { Title = MatchingTitle(candidate.Title, candidate.Album, source.Album) };
        var outcome = counterpart
            ? TrackMatchRuleSet.Accept("clean_counterpart", "Verified clean version with matching title, artist, album and duration.", "cleanCounterpart")
            : TrackMatchRuleSet.Evaluate(matchingSource, matchingCandidate, _policy, singleAlbumAgreement, allowVocalSourceAlbumMarkers);
        if ((source.Title != matchingSource.Title || candidate.Title != matchingCandidate.Title) &&
            !outcome.Reasons.Contains("title_decorators_ignored"))
            outcome = outcome with { Reasons = outcome.Reasons.Append("title_decorators_ignored").ToArray() };
        var score = Score(source, candidate, outcome.Confidence, outcome.Reasons, outcome.Warnings, outcome.Components);
        return score.IsBestVersion ? score with
        {
            Confidence = Math.Min(1, score.Confidence + 0.05),
            Reasons = score.Reasons.Append("ArtistGrid best version +5").ToArray()
        } : score;
    }

    private static string MatchingTitle(string title, string? album, string? counterpartAlbum)
    {
        var stripped = FuzzyMatcher.WithoutAlbumAnnotation(title, album);
        return stripped == FuzzyMatcher.WithoutAlbumAnnotation(title, counterpartAlbum, ownAlbum: false) ? stripped : title;
    }

    internal static bool SameLibraryRecording(LocalTrackMatchCandidate left, LocalTrackMatchCandidate right)
    {
        if (!left.IsLocal || !right.IsLocal ||
            !FuzzyMatcher.RecordingVersionsMatch(left.Title, left.Album, right.Title, right.Album) ||
            !FuzzyMatcher.TitleAnnotationsMatch(left.Title, left.Artist, right.Title, right.Artist) ||
            TrackMatchSignals.Explicitness(left).HasValue && TrackMatchSignals.Explicitness(right).HasValue &&
            TrackMatchSignals.Explicitness(left) != TrackMatchSignals.Explicitness(right) ||
            left.Isrc is { Length: > 0 } && right.Isrc is { Length: > 0 } && !FuzzyMatcher.IdentifiersEqual(left.Isrc, right.Isrc) ||
            TrackMatchSignals.RecordingIdentity(left) is { Length: > 0 } leftId &&
            TrackMatchSignals.RecordingIdentity(right) is { Length: > 0 } rightId && !FuzzyMatcher.IdentifiersEqual(leftId, rightId) ||
            left.DurationMilliseconds is > 0 && right.DurationMilliseconds is > 0 &&
            Math.Abs(left.DurationMilliseconds.Value - right.DurationMilliseconds.Value) > 3_000)
            return false;
        // Separate internal records can describe copies of the same album file.
        return SameAlbumEdition(left.Album, right.Album) == true &&
               FuzzyMatcher.NormalizeTitleForMatching(left.Title, left.Artist, right.Artist) ==
               FuzzyMatcher.NormalizeTitleForMatching(right.Title, right.Artist, left.Artist) &&
               FuzzyMatcher.SplitCredits(left.Artist).Select(FuzzyMatcher.NormalizeForMatching).ToHashSet(StringComparer.Ordinal)
                   .SetEquals(FuzzyMatcher.SplitCredits(right.Artist).Select(FuzzyMatcher.NormalizeForMatching));
    }

    // Two rips of a song differ by seconds; an edit or an extended version differs by far more.
    private const int SameSongSeconds = 12;

    /// <summary>
    /// Two library copies of one song: same title, artists, version and explicitness, about the same length, and no codes
    /// that say otherwise. Nothing is left to choose between them, so the first in the listener's own order is taken.
    /// </summary>
    internal static bool SameSongInLibrary(LocalTrackMatchCandidate left, LocalTrackMatchCandidate right) =>
        left.IsLocal && right.IsLocal &&
        !(left.Isrc is { Length: > 0 } && right.Isrc is { Length: > 0 } && !FuzzyMatcher.IdentifiersEqual(left.Isrc, right.Isrc)) &&
        !(TrackMatchSignals.RecordingIdentity(left) is { Length: > 0 } leftId && TrackMatchSignals.RecordingIdentity(right) is { Length: > 0 } rightId &&
          !FuzzyMatcher.IdentifiersEqual(leftId, rightId)) &&
        FuzzyMatcher.RecordingVersionsMatch(left.Title, left.Album, right.Title, right.Album) &&
        FuzzyMatcher.TitleAnnotationsMatch(left.Title, left.Artist, right.Title, right.Artist) &&
        !(TrackMatchSignals.Explicitness(left).HasValue && TrackMatchSignals.Explicitness(right).HasValue &&
          TrackMatchSignals.Explicitness(left) != TrackMatchSignals.Explicitness(right)) &&
        !(left.DurationMilliseconds is > 0 && right.DurationMilliseconds is > 0 &&
          Math.Abs(left.DurationMilliseconds.Value - right.DurationMilliseconds.Value) > SameSongSeconds * 1000L) &&
        FuzzyMatcher.NormalizeTitleForMatching(left.Title, left.Artist, right.Artist) ==
        FuzzyMatcher.NormalizeTitleForMatching(right.Title, right.Artist, left.Artist) &&
        FuzzyMatcher.SplitCredits(left.Artist).Select(FuzzyMatcher.NormalizeForMatching).ToHashSet(StringComparer.Ordinal)
            .SetEquals(FuzzyMatcher.SplitCredits(right.Artist).Select(FuzzyMatcher.NormalizeForMatching));

    // The clean and the explicit edition of one song on the services: the same title, version and lead artist, and
    // lengths within three seconds. When the source does not say which it wants, the listener's explicit setting has
    // already chosen between them, so the other one is not a rival for a person to settle.
    internal static bool OtherEditionOfSelected(ExternalTrackMatchSnapshot source, LocalTrackMatchCandidate selected, LocalTrackMatchCandidate other) =>
        !source.IsExplicit.HasValue && !selected.IsLocal && !other.IsLocal &&
        TrackMatchSignals.Explicitness(selected) is { } chosen && TrackMatchSignals.Explicitness(other) is { } edition && chosen != edition &&
        FuzzyMatcher.RecordingVersionsMatch(selected.Title, selected.Album, other.Title, other.Album) &&
        FuzzyMatcher.TitleAnnotationsMatch(selected.Title, selected.Artist, other.Title, other.Artist) &&
        selected.DurationMilliseconds is > 0 && other.DurationMilliseconds is > 0 &&
        Math.Abs(selected.DurationMilliseconds.Value - other.DurationMilliseconds.Value) <= 3_000 &&
        FuzzyMatcher.NormalizeTitleForMatching(selected.Title, selected.Artist, other.Artist) ==
        FuzzyMatcher.NormalizeTitleForMatching(other.Title, other.Artist, selected.Artist) &&
        FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.SplitCredits(selected.Artist).FirstOrDefault() ?? "") is { Length: > 0 } lead &&
        lead == FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.SplitCredits(other.Artist).FirstOrDefault() ?? "");

    // Amazon's search answers, for one, carry no album, length or code, and list a song once for every release it is on.
    // Listings that agree in all they do say leave nothing to choose between, so the first may stand for the rest. A source
    // that gives only a title and artist itself doesn't say which recording it means, and stays a question for a person.
    private static bool SameBareListing(ExternalTrackMatchSnapshot source, LocalTrackMatchCandidate left, LocalTrackMatchCandidate right) =>
        (!string.IsNullOrWhiteSpace(source.Album) || source.DurationMilliseconds is > 0) &&
        IsBareListing(left) && IsBareListing(right) && left.IsExplicit == right.IsExplicit &&
        FuzzyMatcher.NormalizeForMatching(left.Title) == FuzzyMatcher.NormalizeForMatching(right.Title) &&
        FuzzyMatcher.SplitCredits(left.Artist).Select(FuzzyMatcher.NormalizeForMatching).ToHashSet(StringComparer.Ordinal)
            .SetEquals(FuzzyMatcher.SplitCredits(right.Artist).Select(FuzzyMatcher.NormalizeForMatching));

    private static bool IsBareListing(LocalTrackMatchCandidate candidate) =>
        !candidate.IsLocal && string.IsNullOrWhiteSpace(candidate.Album) && candidate.DurationMilliseconds is not > 0 &&
        string.IsNullOrWhiteSpace(candidate.Isrc) && candidate.CanonicalRecordingId == null &&
        string.IsNullOrWhiteSpace(TrackMatchSignals.RecordingIdentity(candidate));

    internal static bool SameRecordingIdentity(
        LocalTrackMatchCandidate left,
        LocalTrackMatchCandidate right,
        string? sourceArtist = null)
    {
        if (!FuzzyMatcher.RecordingVersionsMatch(left.Title, left.Album, right.Title, right.Album) ||
            FuzzyMatcher.IsContinuousMixExcerpt(left.Title, left.Album) !=
            FuzzyMatcher.IsContinuousMixExcerpt(right.Title, right.Album) ||
            TrackMatchSignals.Explicitness(left).HasValue && TrackMatchSignals.Explicitness(right).HasValue &&
            TrackMatchSignals.Explicitness(left) != TrackMatchSignals.Explicitness(right))
            return false;

        if (left.CanonicalRecordingId.HasValue &&
            left.CanonicalRecordingId == right.CanonicalRecordingId)
            return true;

        var leftRecording = TrackMatchSignals.RecordingIdentity(left);
        var rightRecording = TrackMatchSignals.RecordingIdentity(right);
        if (!string.IsNullOrWhiteSpace(leftRecording) &&
            !string.IsNullOrWhiteSpace(rightRecording))
            return FuzzyMatcher.IdentifiersEqual(leftRecording, rightRecording);

        if (FuzzyMatcher.IdentifiersEqual(left.Isrc, right.Isrc)) return true;
        if (left.CanonicalRecordingId.HasValue &&
            right.CanonicalRecordingId.HasValue &&
            string.IsNullOrWhiteSpace(leftRecording) &&
            string.IsNullOrWhiteSpace(rightRecording))
            return false;
        if (!FuzzyMatcher.SemanticVersionTags(left.Title)
                .SetEquals(FuzzyMatcher.SemanticVersionTags(right.Title)) ||
            !FuzzyMatcher.TitleAnnotationsMatch(left.Title, left.Artist, right.Title, right.Artist) ||
            !left.DurationMilliseconds.HasValue ||
            !right.DurationMilliseconds.HasValue ||
            Math.Abs(left.DurationMilliseconds.Value - right.DurationMilliseconds.Value) > 3_000)
            return false;

        var leftTitle = FuzzyMatcher.NormalizeTitleForMatching(left.Title, left.Artist, right.Artist);
        var rightTitle = FuzzyMatcher.NormalizeTitleForMatching(right.Title, right.Artist, left.Artist);
        var sameTitle = leftTitle.Equals(rightTitle, StringComparison.Ordinal);
        var sameArtist = FuzzyMatcher.SplitCredits(left.Artist)
            .Select(FuzzyMatcher.NormalizeForMatching)
            .ToHashSet(StringComparer.Ordinal)
            .SetEquals(
                FuzzyMatcher.SplitCredits(right.Artist)
                    .Select(FuzzyMatcher.NormalizeForMatching)
                    .ToHashSet(StringComparer.Ordinal));
        var sameAlbum = !string.IsNullOrWhiteSpace(left.Album) &&
                        !string.IsNullOrWhiteSpace(right.Album) &&
                        FuzzyMatcher.NormalizeForMatching(left.Album)
                            .Equals(
                                FuzzyMatcher.NormalizeForMatching(right.Album),
                                StringComparison.Ordinal);
        var sourceCredits = FuzzyMatcher.SplitCredits(sourceArtist).Select(FuzzyMatcher.NormalizeForMatching)
            .ToHashSet(StringComparer.Ordinal);
        var leftCredits = FuzzyMatcher.SplitCredits(left.Artist).Select(FuzzyMatcher.NormalizeForMatching).ToArray();
        var rightCredits = FuzzyMatcher.SplitCredits(right.Artist).Select(FuzzyMatcher.NormalizeForMatching).ToArray();
        var sharedSourceCredits = sourceCredits.Count > 1 && leftCredits.Length > 0 && rightCredits.Length > 0 &&
            leftCredits.All(sourceCredits.Contains) && rightCredits.All(sourceCredits.Contains);
        return sameTitle && sameArtist ||
               TrackMatchSignals.Similarity(leftTitle, rightTitle) >= 0.9 &&
               (TrackMatchSignals.ArtistSimilarity(left.Artist, right.Artist) >= 0.85 || sameAlbum && sharedSourceCredits) &&
               (sameAlbum ||
                TrackMatchSignals.ComparableSimilarity(left.Album, right.Album) >= 0.9);
    }

    private static bool IsVisible(TrackMatchScope scope, LocalTrackMatchCandidate candidate) =>
        candidate.BackendInstanceId.Equals(scope.BackendInstanceId, StringComparison.Ordinal) &&
        (candidate.IsLocal
            ? candidate.BackendLibraryId != null && scope.AccessibleLibraryIds.Contains(candidate.BackendLibraryId)
            : (!candidate.OwnerUserId.HasValue || candidate.OwnerUserId == scope.UserId));

    private static void ValidateScope(TrackMatchScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope.AccessibleLibraryIds);
        if (scope.UserId == Guid.Empty ||
            scope.ProviderAccountId == Guid.Empty ||
            scope.PolicyVersion <= 0 ||
            scope.SourceSnapshotVersion <= 0 ||
            string.IsNullOrWhiteSpace(scope.BackendInstanceId))
        {
            throw new ArgumentException("A complete scoped match context is required.", nameof(scope));
        }
    }

    private static void ValidateSource(ExternalTrackMatchSnapshot source)
    {
        if (string.IsNullOrWhiteSpace(source.SnapshotId) ||
            string.IsNullOrWhiteSpace(source.ProviderId) ||
            string.IsNullOrWhiteSpace(source.ExternalId))
        {
            throw new ArgumentException("The external track snapshot is incomplete.", nameof(source));
        }
    }

    // Services sometimes list a song with an empty title or artist. Such a song cannot be compared with the library, so
    // it is left unresolved; failing instead made the job that asked retry it forever.
    private static bool HasLabels(ExternalTrackMatchSnapshot source) =>
        !string.IsNullOrWhiteSpace(source.Title) && !string.IsNullOrWhiteSpace(source.Artist);

    private static void ValidateOverride(
        TrackMatchScope scope,
        ExternalTrackMatchSnapshot source,
        ScopedTrackMatchOverride? value)
    {
        if (value != null &&
            (value.UserId != scope.UserId ||
             !value.ProviderId.Equals(source.ProviderId, StringComparison.Ordinal) ||
             !value.ExternalId.Equals(source.ExternalId, StringComparison.Ordinal)))
        {
            throw new UnauthorizedAccessException("The manual override is outside the match scope.");
        }
    }

    private static TrackMatchCandidateScore Score(
        ExternalTrackMatchSnapshot source,
        LocalTrackMatchCandidate candidate,
        double confidence,
        IReadOnlyList<string> reasons,
        IReadOnlyList<string> warnings,
        IReadOnlyDictionary<string, double>? components = null) => new(
        candidate.LibraryTrackId,
        candidate.BackendItemId,
        confidence,
        reasons,
        warnings,
        components,
        candidate.Title,
        candidate.Artist,
        candidate.Album,
        candidate.DurationMilliseconds,
        source.Isrc,
        candidate.Isrc,
        candidate.ProviderTrackIds,
        FuzzyMatcher.NormalizeTitleForMatching(MatchingTitle(source.Title, source.Album, candidate.Album), source.Artist, candidate.Artist),
        FuzzyMatcher.NormalizeTitleForMatching(MatchingTitle(candidate.Title, candidate.Album, source.Album), candidate.Artist, source.Artist),
        TrackMatchSignals.ArtistSimilarity(source.Artist, candidate.Artist),
        AlbumEvidence(source, candidate),
        source.DurationMilliseconds.HasValue && candidate.DurationMilliseconds.HasValue
            ? Math.Abs(source.DurationMilliseconds.Value - candidate.DurationMilliseconds.Value)
            : null,
        candidate.IsLocal,
        !candidate.IsLocal && candidate.IsBestVersion &&
        string.Equals(candidate.ExternalProvider, "artistgrid", StringComparison.OrdinalIgnoreCase))
        {
            FileFormat = candidate.FileFormat,
            SourceModifiedAt = candidate.SourceModifiedAt,
            IsExplicit = candidate.IsExplicit,
            AlbumArtist = candidate.AlbumArtist,
            CanonicalRecordingId = candidate.CanonicalRecordingId,
            MusicBrainzRecordingId = candidate.MusicBrainzRecordingId
        };

    private static double? AlbumEvidence(
        ExternalTrackMatchSnapshot source,
        LocalTrackMatchCandidate candidate)
    {
        var album = TrackMatchSignals.ComparableSimilarity(source.Album, candidate.Album);
        var albumArtist = TrackMatchSignals.ComparableSimilarity(source.AlbumArtist, candidate.AlbumArtist);
        return album.HasValue || albumArtist.HasValue
            ? Math.Max(album ?? 0, albumArtist ?? 0)
            : null;
    }

    private TrackMatchDecision Result(
        TrackMatchReviewState state,
        LocalTrackMatchCandidate? selected,
        double confidence,
        IReadOnlyList<TrackMatchCandidateScore> candidates,
        IReadOnlyList<string> reasons,
        IReadOnlyList<string> warnings,
        TrackMatchScope scope) => new(
        state,
        selected?.LibraryTrackId,
        selected?.BackendItemId,
        confidence,
        candidates,
        reasons,
        warnings,
        scope.PolicyVersion,
        scope.SourceSnapshotVersion,
        _policy.AcceptThreshold,
        _policy.SuggestThreshold,
        _policy.AmbiguityDelta,
        state is TrackMatchReviewState.Suggested or TrackMatchReviewState.Ambiguous or
            TrackMatchReviewState.Unresolved or TrackMatchReviewState.Rejected);
}

public sealed class TrackMatchCandidateSet(TrackMatchCandidateIndex index, long revision)
{
    public long Revision { get; } = revision;

    /// <summary>Every song any lookup finds for the source, strongest evidence first.</summary>
    internal IReadOnlyList<LocalTrackMatchCandidate> Select(ExternalTrackMatchSnapshot source) =>
        index.Select(source);

    internal IReadOnlyList<LocalTrackMatchCandidate> SelectClosest(ExternalTrackMatchSnapshot source) =>
        index.SelectClosest(source);
}

public static class TrackMatchOverridePolicy
{
    public static Guid? TopCandidateLibraryTrackId(string? candidatesJson)
    {
        try
        {
            using var document = JsonDocument.Parse(candidatesJson ?? "[]");
            if (document.RootElement.ValueKind != JsonValueKind.Array ||
                document.RootElement.GetArrayLength() == 0)
                return null;
            var candidate = document.RootElement[0];
            return candidate.TryGetProperty("LibraryTrackId", out var id) &&
                   id.TryGetGuid(out var value)
                ? value
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static bool IsEffectiveRejection(
        ManualTrackOverrideRecord? manual,
        TrackMatchRecord? decision)
    {
        if (manual?.Decision != ManualOverrideDecision.Reject)
            return false;
        if (!manual.LibraryTrackId.HasValue)
            return true;
        if (decision?.State == TrackMatchState.Accepted ||
            decision?.LibraryTrackId.HasValue == true && decision.State != TrackMatchState.Rejected)
            return decision.LibraryTrackId == manual.LibraryTrackId;
        return decision == null ||
               decision.State == TrackMatchState.Rejected ||
               decision.LibraryTrackId == manual.LibraryTrackId ||
               TopCandidateLibraryTrackId(decision.CandidateResultsJson) == manual.LibraryTrackId;
    }
}

public sealed class TrackMatchCandidateIndex
{
    private readonly IReadOnlyDictionary<Guid, IReadOnlyList<LocalTrackMatchCandidate>> _byCanonical;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<LocalTrackMatchCandidate>> _byMusicBrainz;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<LocalTrackMatchCandidate>> _byIsrc;
    private readonly ILookup<string, LocalTrackMatchCandidate> _byFileIsrc;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<LocalTrackMatchCandidate>> _byMatchKey;
    private readonly IReadOnlyDictionary<(string Provider, string Id), IReadOnlyList<LocalTrackMatchCandidate>> _byProviderTrack;
    private readonly IReadOnlyDictionary<Guid, string> _libraryLeadArtists;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<LocalTrackMatchCandidate>> _libraryByLeadArtist;
    // Normalising a title and artist is most of the work of building an index and depends on nothing but that text,
    // so a rebuild takes it from the previous index for every song whose title and artist are unchanged.
    private readonly Dictionary<(string? Title, string? Artist), string[]> _keysByText = new();
    private readonly Dictionary<string, string> _leadsByArtist = new(StringComparer.Ordinal);

    // Two rips of one song differ by a second or two; the rules still decide whether a song found this way matches.
    private const long SameArtistLengthToleranceMilliseconds = 3_000;

    // Enough for every real copy of a song, and a bound on what a title half the library shares costs.
    private const int MaximumCandidates = 300;

    // Which library songs a stored song snapshot could match depends only on that snapshot version and this index, and an
    // index lives while the library is unchanged. The Matches list asks it for thousands of snapshots each time it is
    // built, so the answers are kept here instead of reading every snapshot's metadata again.
    private const int MaximumSnapshotCandidates = 100_000;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid SnapshotId, int SnapshotVersion), Guid[]> _snapshotCandidates = new();

    internal IReadOnlyList<Guid> CandidateLibraryTrackIds(ExternalMetadataSnapshotRecord snapshot)
    {
        var key = (snapshot.Id, snapshot.SnapshotVersion);
        if (_snapshotCandidates.TryGetValue(key, out var known)) return known;
        var ids = TrackSnapshotMetadata.MatchingSource(snapshot) is { } source
            ? Select(source).Select(item => item.LibraryTrackId).ToArray()
            : [];
        if (_snapshotCandidates.Count >= MaximumSnapshotCandidates) _snapshotCandidates.Clear();
        _snapshotCandidates[key] = ids;
        return ids;
    }

    public TrackMatchCandidateIndex(IEnumerable<LocalTrackMatchCandidate> candidates, TrackMatchCandidateIndex? previous = null)
    {
        var items = candidates.ToArray();
        _byProviderTrack = items.SelectMany(candidate => (candidate.ProviderTrackIds ?? new Dictionary<string, string>())
                .Select(pair => new { Key = (pair.Key.ToLowerInvariant(), pair.Value), Candidate = candidate }))
            .GroupBy(item => item.Key).ToDictionary(group => group.Key,
                group => (IReadOnlyList<LocalTrackMatchCandidate>)group.Select(item => item.Candidate)
                    .DistinctBy(item => item.LibraryTrackId).ToArray());
        _byCanonical = items
            .Where(item => item.CanonicalRecordingId.HasValue)
            .GroupBy(item => item.CanonicalRecordingId!.Value)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<LocalTrackMatchCandidate>)group.ToArray());
        _byMusicBrainz = items
            .Where(item => !string.IsNullOrWhiteSpace(TrackMatchSignals.RecordingIdentity(item)))
            .GroupBy(item => TrackMatchSignals.RecordingIdentity(item)!.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key,
                group => (IReadOnlyList<LocalTrackMatchCandidate>)group.ToArray(), StringComparer.OrdinalIgnoreCase);
        _byIsrc = items
            .Where(item => NormalizeIsrc(item.Isrc) != null)
            .GroupBy(item => NormalizeIsrc(item.Isrc)!, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<LocalTrackMatchCandidate>)group.ToArray(),
                StringComparer.Ordinal);
        _byFileIsrc = items
            .Where(item => NormalizeIsrc(item.FileIsrc) != null)
            .ToLookup(item => NormalizeIsrc(item.FileIsrc)!, StringComparer.Ordinal);
        _byMatchKey = items
            .SelectMany(candidate => KeysFor(candidate.Title, candidate.Artist, previous)
                .Select(key => new { Key = key, Candidate = candidate }))
            .GroupBy(item => item.Key, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<LocalTrackMatchCandidate>)group
                    .Select(item => item.Candidate)
                    .DistinctBy(item => item.LibraryTrackId)
                    .ToArray(),
                StringComparer.Ordinal);
        var leads = new Dictionary<Guid, string>();
        foreach (var item in items.Where(item => item.IsLocal)) leads.TryAdd(item.LibraryTrackId, LeadFor(item.Artist, previous));
        _libraryLeadArtists = leads;
        _libraryByLeadArtist = items
            .Where(item => item.IsLocal && item.DurationMilliseconds is > 0)
            .DistinctBy(item => item.LibraryTrackId)
            .GroupBy(item => leads[item.LibraryTrackId], StringComparer.Ordinal)
            .Where(group => group.Key.Length > 0)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<LocalTrackMatchCandidate>)group.ToArray(), StringComparer.Ordinal);
    }

    /// <summary>
    /// Every song that meets any of the lookups, strongest evidence first. Titles such as "Intro" are on hundreds of
    /// albums, so the list is capped, and songs by the source's main artist come before others with the title.
    /// </summary>
    public IReadOnlyList<LocalTrackMatchCandidate> Select(ExternalTrackMatchSnapshot source)
    {
        var isrc = NormalizeIsrc(source.Isrc);
        var recordingId = TrackMatchSignals.RecordingIdentity(source);
        IEnumerable<LocalTrackMatchCandidate> named =
        [
            .. source.CanonicalRecordingId is { } canonicalId ? _byCanonical.GetValueOrDefault(canonicalId) ?? [] : [],
            .. string.IsNullOrWhiteSpace(recordingId) ? [] : _byMusicBrainz.GetValueOrDefault(recordingId.Trim()) ?? [],
            .. isrc == null ? [] : _byIsrc.GetValueOrDefault(isrc) ?? [],
            .. isrc == null ? [] : _byFileIsrc[isrc],
            .. ByAlias(source)
        ];
        var keys = BuildMatchKeys(source.Title, source.Artist).ToArray();
        var lead = LeadArtist(source.Artist);
        var titled = Keyed(keys, "title-artist:")
            .Concat(Keyed(keys, "title:").OrderByDescending(item => lead.Length > 0 &&
                _libraryLeadArtists.GetValueOrDefault(item.LibraryTrackId) == lead))
            .Concat(Keyed(keys, "token-pair:"))
            .ToArray();
        // A single shared word finds mostly other songs, so it only counts when the title found nothing.
        if (titled.Length == 0) titled = Keyed(keys, "title-token:").ToArray();
        return WithLibraryCopies(named.DistinctBy(item => item.LibraryTrackId).ToArray())
            .Concat(SameArtistSpellings(source))
            .Concat(titled)
            .DistinctBy(item => item.LibraryTrackId)
            .Take(MaximumCandidates)
            .ToArray();
    }

    private IEnumerable<LocalTrackMatchCandidate> Keyed(string[] keys, string prefix) =>
        keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))
            .SelectMany(key => _byMatchKey.GetValueOrDefault(key) ?? []);

    /// <summary>The songs the strongest lookup that finds any names.</summary>
    internal IReadOnlyList<LocalTrackMatchCandidate> SelectClosest(ExternalTrackMatchSnapshot source)
    {
        if (source.CanonicalRecordingId.HasValue &&
            _byCanonical.TryGetValue(source.CanonicalRecordingId.Value, out var canonicalCandidates))
            return WithLibraryCopies(canonicalCandidates);

        var recordingId = TrackMatchSignals.RecordingIdentity(source);
        if (!string.IsNullOrWhiteSpace(recordingId) &&
            _byMusicBrainz.TryGetValue(recordingId.Trim(), out var recordingCandidates))
            return WithLibraryCopies(recordingCandidates);

        var isrc = NormalizeIsrc(source.Isrc);
        if (isrc != null && _byIsrc.TryGetValue(isrc, out var isrcCandidates))
            return WithLibraryCopies(isrcCandidates);

        // A file with the source's code and length is the song. A file's code rules nothing out, so when the ones that
        // have it are another length, the rest are looked at as well.
        var named = isrc == null ? [] : _byFileIsrc[isrc].ToArray();
        if (named.Any(item => source.DurationMilliseconds is not { } length || item.DurationMilliseconds is not { } own ||
                Math.Abs(own - length) <= SameArtistLengthToleranceMilliseconds))
            return WithLibraryCopies(named);
        var others = ByAliasOrTitle(source);
        return named.Length == 0 ? others : named.Concat(others).DistinctBy(item => item.LibraryTrackId).ToArray();
    }

    private IReadOnlyList<LocalTrackMatchCandidate> ByAliasOrTitle(ExternalTrackMatchSnapshot source)
    {
        var exactTracks = ByAlias(source);
        if (exactTracks.Length > 0) return WithLibraryCopies(exactTracks);

        var keys = BuildMatchKeys(source.Title, source.Artist).ToArray();
        if (keys.Length == 0) return [];
        return WithSameArtistSpellings(source, TitleMatches(keys));
    }

    private LocalTrackMatchCandidate[] ByAlias(ExternalTrackMatchSnapshot source) =>
        (source.ExactProviderAliases ?? new Dictionary<string, string>())
            .Append(new KeyValuePair<string, string>(source.ProviderId, source.ExternalId))
            .SelectMany(alias => _byProviderTrack.GetValueOrDefault((alias.Key.ToLowerInvariant(), alias.Value)) ?? [])
            .DistinctBy(item => item.LibraryTrackId).ToArray();

    private IReadOnlyList<LocalTrackMatchCandidate> TitleMatches(string[] keys)
    {
        var exactPair = keys.FirstOrDefault(key => key.StartsWith("title-artist:", StringComparison.Ordinal));
        if (exactPair != null && _byMatchKey.TryGetValue(exactPair, out var pairCandidates))
            return pairCandidates;
        var exactTitle = keys.FirstOrDefault(key => key.StartsWith("title:", StringComparison.Ordinal));
        if (exactTitle != null && _byMatchKey.TryGetValue(exactTitle, out var titleCandidates))
            return titleCandidates;

        var selected = new Dictionary<Guid, LocalTrackMatchCandidate>();
        foreach (var prefix in new[] { "token-pair:", "title-token:" })
        {
            foreach (var key in keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)))
            {
                if (!_byMatchKey.TryGetValue(key, out var candidates)) continue;
                foreach (var candidate in candidates)
                {
                    selected.TryAdd(candidate.LibraryTrackId, candidate);
                    if (selected.Count >= MaximumCandidates) return selected.Values.ToArray();
                }
            }
        }
        return selected.Values.ToArray();
    }

    // A library file the uploader spelled differently ("Kamakazi" for "Kamikaze") shares no title key with the song,
    // so when the title finds no library file by the song's main artist, that artist's files of the same length with
    // a near spelling (at most one letter in three differs) are looked at too. The whole library is already in memory
    // here, so this is one dictionary lookup per song and no query.
    private IReadOnlyList<LocalTrackMatchCandidate> WithSameArtistSpellings(
        ExternalTrackMatchSnapshot source, IReadOnlyList<LocalTrackMatchCandidate> found)
    {
        var lead = LeadArtist(source.Artist);
        if (found.Any(item => item.IsLocal && _libraryLeadArtists.GetValueOrDefault(item.LibraryTrackId) == lead)) return found;
        var spellings = SameArtistSpellings(source);
        return spellings.Length == 0 ? found : found.Concat(spellings).DistinctBy(item => item.LibraryTrackId).ToArray();
    }

    private LocalTrackMatchCandidate[] SameArtistSpellings(ExternalTrackMatchSnapshot source)
    {
        var lead = LeadArtist(source.Artist);
        if (source.DurationMilliseconds is not { } length || length <= 0 || lead.Length == 0 ||
            !_libraryByLeadArtist.TryGetValue(lead, out var songs))
            return [];
        var title = FuzzyMatcher.NormalizeTitleForMatching(source.Title, source.Artist);
        return songs.Where(item =>
                Math.Abs(item.DurationMilliseconds!.Value - length) <= SameArtistLengthToleranceMilliseconds &&
                NearSpelling(title, FuzzyMatcher.NormalizeTitleForMatching(item.Title, item.Artist)))
            .ToArray();
    }

    // Short titles ("Hit", "Hot") stay strict, as one letter there is often another song.
    private static bool NearSpelling(string left, string right) =>
        Math.Min(left.Length, right.Length) >= 5 && FuzzyMatcher.EditDistance(left, right) * 3 <= Math.Max(left.Length, right.Length);

    private static string LeadArtist(string? artist) =>
        FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.SplitCredits(artist).FirstOrDefault() ?? string.Empty);

    // Only the constructor writes these, so the finished index is read-only and safe to read from any thread.
    private string[] KeysFor(string? title, string? artist, TrackMatchCandidateIndex? previous)
    {
        if (_keysByText.TryGetValue((title, artist), out var keys)) return keys;
        if (previous == null || !previous._keysByText.TryGetValue((title, artist), out keys))
            keys = BuildMatchKeys(title, artist).ToArray();
        return _keysByText[(title, artist)] = keys;
    }

    private string LeadFor(string? artist, TrackMatchCandidateIndex? previous)
    {
        if (artist == null) return LeadArtist(artist);
        if (_leadsByArtist.TryGetValue(artist, out var lead)) return lead;
        if (previous == null || !previous._leadsByArtist.TryGetValue(artist, out lead)) lead = LeadArtist(artist);
        return _leadsByArtist[artist] = lead;
    }

    private IReadOnlyList<LocalTrackMatchCandidate> WithLibraryCopies(IReadOnlyList<LocalTrackMatchCandidate> matches) =>
        matches.Concat(matches.Where(item => item.IsLocal).SelectMany(item =>
                _byMatchKey.GetValueOrDefault("title:" + FuzzyMatcher.NormalizeTitleForMatching(item.Title, item.Artist)) ?? [])
            .Where(copy => matches.Any(item => TrackMatchDecisionEngine.SameLibraryRecording(item, copy))))
            .DistinctBy(item => item.LibraryTrackId).ToArray();

    private static IEnumerable<string> BuildMatchKeys(string? titleValue, string? artistValue)
    {
        var title = FuzzyMatcher.NormalizeTitleForMatching(titleValue ?? string.Empty, artistValue);
        var artist = FuzzyMatcher.NormalizeForMatching(artistValue ?? string.Empty);
        if (title.Length == 0) yield break;
        yield return $"title:{title}";
        if (artist.Length > 0) yield return $"title-artist:{title}|{artist}";

        var titleTokens = title.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(IsMeaningfulToken).Distinct(StringComparer.Ordinal).Take(8).ToArray();
        var artistTokens = artist.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(IsMeaningfulToken).Distinct(StringComparer.Ordinal).Take(4).ToArray();
        foreach (var token in titleTokens) yield return $"title-token:{token}";
        foreach (var titleToken in titleTokens)
            foreach (var artistToken in artistTokens)
                yield return $"token-pair:{titleToken}|{artistToken}";
    }

    private static string? NormalizeIsrc(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = value.Replace("-", string.Empty, StringComparison.Ordinal).Trim().ToUpperInvariant();
        return normalized.Length == 12 && normalized.All(char.IsLetterOrDigit) ? normalized : null;
    }

    private static bool IsMeaningfulToken(string token) => token.Length >= 3 && token is not
        ("the" or "and" or "feat" or "with" or "from" or "remaster" or "remastered" or "version" or "edit" or "mix");
}
