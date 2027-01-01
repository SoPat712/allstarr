using System.Collections.Concurrent;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

public sealed partial class TrackMatchCommandService
{
    public async Task<TrackRematchCommandResult> RematchSnapshotAsync(
        TrackMatchActor actor,
        Guid externalSnapshotId,
        string correlationId,
        CancellationToken cancellationToken = default)
        => await CoalesceRematchAsync(
            actor,
            externalSnapshotId,
            () => RematchSnapshotAsync(
                actor, externalSnapshotId, correlationId, "manual-rematch-v3", null,
                ConcurrentWriteRetries, cancellationToken),
            cancellationToken);

    public async Task<TrackRematchCommandResult> RematchSnapshotAsync(
        ProtocolExecutionContext context,
        Guid externalSnapshotId,
        string correlationId,
        string policyVersion,
        CancellationToken cancellationToken = default)
    {
        var actor = context.RequireActor();
        var matchActor = new TrackMatchActor(
            actor.EffectiveUserId ?? throw new UnauthorizedAccessException("A user owner is required."),
            actor.Kind == ProviderActorKind.Administrator);
        return await CoalesceRematchAsync(
            matchActor,
            externalSnapshotId,
            () => RematchSnapshotAsync(
                matchActor,
                externalSnapshotId,
                correlationId,
                policyVersion,
                context,
                ConcurrentWriteRetries,
                cancellationToken),
            cancellationToken);
    }

    private async Task<TrackRematchCommandResult> CoalesceRematchAsync(
        TrackMatchActor actor,
        Guid externalSnapshotId,
        Func<Task<TrackRematchCommandResult>> rematch,
        CancellationToken cancellationToken)
    {
        var key = (actor.UserId, actor.IsAdministrator, externalSnapshotId);
        var created = new Lazy<Task<TrackRematchCommandResult>>(
            rematch,
            LazyThreadSafetyMode.ExecutionAndPublication);
        var pending = _rematches.GetOrAdd(key, created);
        try
        {
            return await pending.Value.WaitAsync(cancellationToken);
        }
        finally
        {
            _rematches.TryRemove(
                new KeyValuePair<
                    (Guid UserId, bool IsAdministrator, Guid SnapshotId),
                    Lazy<Task<TrackRematchCommandResult>>>(key, pending));
        }
    }

    // One song being matched again: what is known about it, and what has been decided so far.
    private sealed class RematchedSong(
        AllstarrDbContext db, ExternalMetadataSnapshotRecord snapshot, ProtocolExecutionContext? execution, string policyVersion)
    {
        public AllstarrDbContext Db => db;
        public ExternalMetadataSnapshotRecord Snapshot => snapshot;
        public ProtocolExecutionContext? Execution => execution;
        public string PolicyVersion => policyVersion;

        public ProviderTrackIdentityRecord? SourceIdentity { get; set; }
        public ManualTrackOverrideRecord? Manual { get; set; }
        public TrackMatchRecord? LatestDecision { get; set; }
        /// <summary>The latest decision, or the one an earlier snapshot of the same song had.</summary>
        public TrackMatchRecord? ExistingSelection { get; set; }
        public int LatestVersion => LatestDecision?.DecisionVersion ?? 0;

        public RematchLibrary SharedLibrary { get; set; } = null!;
        public IReadOnlyList<LibraryTrackRecord> Library => SharedLibrary.Tracks;
        public string? Isrc { get; set; }
        public ExternalTrackMatchSnapshot Source { get; set; } = null!;
        public bool AutomaticSource { get; set; }

        public TrackMatchCandidateSet LocalCandidates { get; set; } = null!;
        public TrackMatchScope Scope { get; set; } = null!;
        public ScopedTrackMatchOverride? RejectedLibraryTrack { get; set; }
        public TrackMatchDecision Decision { get; set; } = null!;
        public PlayableTrackMatch? Playable { get; set; }
        public HashSet<Guid> UnavailableIdentities { get; } = [];

        public LibraryTrackRecord? SelectedTrack { get; set; }
    }

    private async Task<TrackRematchCommandResult> RematchSnapshotAsync(
        TrackMatchActor actor,
        Guid externalSnapshotId,
        string correlationId,
        string policyVersion,
        ProtocolExecutionContext? execution,
        int retriesRemaining,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var snapshot = await db.ExternalMetadataSnapshots.SingleOrDefaultAsync(
            item => item.Id == externalSnapshotId,
            cancellationToken);
        if (snapshot == null)
            return new(false, TrackMatchCommandFailure.NotFound, "This song isn't in the list any more. Reload the page.");
        if (!actor.IsAdministrator && snapshot.OwnerUserId != actor.UserId)
            return new(false, TrackMatchCommandFailure.Forbidden, "This song belongs to another listener's list.");
        if (snapshot.ResourceKind != "track" || snapshot.ProviderId == "allstarr")
            return new(false, TrackMatchCommandFailure.Invalid, "A track snapshot is required");
        // Work in the background runs as the song's owner, so their music services are compared as on a request of theirs;
        // without them only library songs are, and a song matched to a service copy would look unmatched.
        if (execution == null &&
            (await OwnerAccount.LoadAsync(db, [snapshot.OwnerUserId], cancellationToken)).GetValueOrDefault(snapshot.OwnerUserId) is { } owner)
            execution = owner.Execution(snapshot.OwnerUserId, snapshot.Protocol, snapshot.BackendInstanceId, snapshot.BackendPrincipalId,
                correlationId, clock.UtcNow.AddMinutes(2), cancellationToken);

        var song = new RematchedSong(db, snapshot, execution, policyVersion);
        await ReadCurrentMatchAsync(song, actor, cancellationToken);
        if (await ManualMatchTookOverAsync(song, cancellationToken) is { } manualMatch) return manualMatch;
        // A pin to a service copy decides the song, and a decision row can only name a library copy, so leave it.
        if (song.Manual is { Decision: ManualOverrideDecision.Pin, LibraryTrackId: null })
            return new(true, State: "pinned", Confidence: song.LatestDecision?.Confidence ?? 0, DecisionVersion: song.LatestVersion);
        if (!await ReadLibraryAsync(song, cancellationToken))
            return await LocalLibraryUnavailableAsync(db, snapshot, correlationId, policyVersion, cancellationToken);
        await DescribeSourceAsync(song, cancellationToken);
        if (await DecideAsync(song, cancellationToken) is { } kept) return kept;
        song.SelectedTrack = song.Decision.SelectedLibraryTrackId is { } selectedId
            ? song.Library.SingleOrDefault(item => item.Id == selectedId)
            : null;

        Guid? recordingId;
        try
        {
            recordingId = await DecidedRecordingAsync(song, actor, cancellationToken);
        }
        catch (InvalidOperationException) when (retriesRemaining > 0)
        {
            return await RetryAsync();
        }
        if (song.Playable?.SelectedExternal != null && IsServiceMatch(song) && !recordingId.HasValue)
            return new(false, TrackMatchCommandFailure.Conflict,
                "The source recording has conflicting identity evidence; review the match before merging it.")
            { Lasting = true };

        var input = DecisionInput(song, recordingId);
        if (song.Manual == null && song.AutomaticSource)
            input = AlbumPlaceSuggestions.Keep(song.LatestDecision, input, id => song.Library.Any(item => item.Id == id));
        var record = ToRecord(input, snapshot.OwnerUserId, correlationId, clock.UtcNow);
        if (await ManualMatchTookOverAsync(song, cancellationToken) is { } laterManualMatch) return laterManualMatch;
        db.TrackMatches.Add(record);
        if (TrackRematchAllService.IsManagedPolicy(policyVersion))
            db.AuditEvents.Add(TrackRematchAllService.SuccessAudit(
                snapshot.OwnerUserId, snapshot.Id, correlationId, record.DecisionVersion, record.DecidedAt,
                song.Decision.State == TrackMatchReviewState.Accepted && song.SelectedTrack != null &&
                song.ExistingSelection is { State: TrackMatchState.Accepted, LibraryTrackId: null }));
        var renames = TrackIdentityService.PendingRenames(db);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            foreach (var (oldId, newId) in renames) nativeEvents?.Renamed(oldId, newId);
        }
        catch (DbUpdateException exception)
        {
            db.ChangeTracker.Clear();
            if (await SameDecisionSavedElsewhereAsync(db, snapshot, input, cancellationToken) is { } winner)
                record = winner;
            else if (retriesRemaining <= 0 || !IsConcurrentMatchWrite(exception))
                throw;
            else
                return await RetryAsync();
        }

        if (events != null) await events.MatchAsync(snapshot.Id, snapshot.OwnerUserId, automatic: true);
        if (crossLinks != null && song.SourceIdentity != null)
            await crossLinks.EnqueueAsync(snapshot.OwnerUserId, song.SourceIdentity.Id, correlationId, cancellationToken);
        return new(
            true,
            State: song.Decision.State.ToString().ToLowerInvariant(),
            Confidence: song.Decision.Confidence,
            CandidateCount: song.Decision.Candidates.Count,
            DecisionVersion: record.DecisionVersion);

        Task<TrackRematchCommandResult> RetryAsync() => RematchSnapshotAsync(
            actor, externalSnapshotId, correlationId, policyVersion, execution, retriesRemaining - 1, cancellationToken);
    }

    private static async Task ReadCurrentMatchAsync(RematchedSong song, TrackMatchActor actor, CancellationToken cancellationToken)
    {
        var (db, snapshot) = (song.Db, song.Snapshot);
        var source = snapshot.ProviderTrackIdentityId.HasValue
            ? await db.ProviderTrackIdentities.SingleOrDefaultAsync(
                item => item.Id == snapshot.ProviderTrackIdentityId.Value,
                cancellationToken)
            : null;
        source ??= await db.ProviderTrackIdentities
            .Where(item => item.ProviderId == snapshot.ProviderId &&
                           item.ResourceKind == ProviderResourceKind.Track &&
                           item.ExternalIdHash == snapshot.ExternalIdHash &&
                           (item.Scope == ProviderIdentityScope.Catalog ||
                            item.ProviderAccountId == snapshot.ProviderAccountId))
            .OrderByDescending(item => item.ProviderAccountId == snapshot.ProviderAccountId)
            .FirstOrDefaultAsync(cancellationToken);
        song.SourceIdentity = source;
        song.Manual = (await ManualTrackOverrides.ReadAsync(
            db, snapshot, actor.UserId, cancellationToken)).Effective;
        song.LatestDecision = await db.TrackMatches.AsNoTracking()
            .Where(item => item.ExternalSnapshotId == snapshot.Id)
            .OrderByDescending(item => item.DecisionVersion)
            .FirstOrDefaultAsync(cancellationToken);
        song.ExistingSelection = song.LatestDecision ?? await db.TrackMatches.AsNoTracking()
            .Where(item => item.OwnerUserId == snapshot.OwnerUserId &&
                db.ExternalMetadataSnapshots.Any(previous =>
                    previous.Id == item.ExternalSnapshotId &&
                    previous.OwnerUserId == snapshot.OwnerUserId &&
                    previous.Protocol == snapshot.Protocol &&
                    previous.BackendInstanceId == snapshot.BackendInstanceId &&
                    previous.BackendPrincipalId == snapshot.BackendPrincipalId &&
                    previous.ProviderId == snapshot.ProviderId &&
                    previous.ExternalIdHash == snapshot.ExternalIdHash))
            .OrderByDescending(item => item.DecidedAt)
            .ThenByDescending(item => item.DecisionVersion)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private static async Task<TrackRematchCommandResult?> ManualMatchTookOverAsync(RematchedSong song, CancellationToken cancellationToken) =>
        TrackRematchAllService.RequiresAuthorityGuard(song.PolicyVersion) &&
        await HasManualAuthorityAsync(song.Db, song.Snapshot, cancellationToken)
            ? new(false, TrackMatchCommandFailure.Conflict, "A manual match became authoritative while the full rematch was running")
            { Lasting = true }
            : null;

    // False when the song has a library copy and the library can't say now whether it is still there.
    private async Task<bool> ReadLibraryAsync(RematchedSong song, CancellationToken cancellationToken)
    {
        BackendLibraryAccessContext access;
        try
        {
            access = song.Execution == null
                ? await libraryAccess.ResolveUserAsync(song.Snapshot.OwnerUserId, cancellationToken)
                : new(song.Execution, await libraryAccess.ResolveAsync(song.Execution, cancellationToken));
        }
        catch (Exception exception) when (song.ExistingSelection?.LibraryTrackId.HasValue == true &&
            !cancellationToken.IsCancellationRequested &&
            exception is HttpRequestException or InvalidOperationException or UnauthorizedAccessException or OperationCanceledException)
        {
            return false;
        }
        song.SharedLibrary = await RematchLibraryAsync(song.Db, song.Snapshot, access, cancellationToken);
        return song.ExistingSelection?.LibraryTrackId is not { } existingLocalId ||
            await LocalLibraryAvailableAsync(song.Db, song.Snapshot, existingLocalId, access, song.SharedLibrary, cancellationToken);
    }

    // The songs of one run are compared with the same library. Reading and indexing thousands of files for each of them, and
    // looking through every job for a failed scan, took most of the nightly run, so they share a copy for a moment, or until a
    // file changes.
    private static readonly TimeSpan RematchLibraryLifetime = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, RematchLibrary> _rematchLibraries = new(StringComparer.Ordinal);
    private sealed record RematchLibrary(long Revision, DateTimeOffset LoadedAt, IReadOnlyList<LibraryTrackRecord> Tracks,
        TrackMatchCandidateSet Candidates, IReadOnlyList<FailedScan> FailedScans);
    private sealed record FailedScan(DateTimeOffset? At, LibraryIndexJobPayload Scan);

    private async Task<RematchLibrary> RematchLibraryAsync(AllstarrDbContext db, ExternalMetadataSnapshotRecord snapshot,
        BackendLibraryAccessContext access, CancellationToken cancellationToken)
    {
        var (revision, now) = (db.LibraryReadRevision, clock.UtcNow);
        if (access.Context == null || !access.Access.Succeeded)
            return new(revision, now, [], decisionEngine.PrepareCandidates([]), []);
        var key = $"{snapshot.OwnerUserId}|{access.Context.Protocol}|{access.Context.BackendInstanceId}|{snapshot.BackendInstanceId}|" +
            string.Join(',', access.Access.LibraryIds.Order(StringComparer.Ordinal));
        if (_rematchLibraries.TryGetValue(key, out var shared) && shared.Revision == revision && now - shared.LoadedAt < RematchLibraryLifetime)
            return shared;
        var tracks = await LibraryTrackAccess.Query(db, access).Where(item => item.BackendInstanceId == snapshot.BackendInstanceId)
            .ToListAsync(cancellationToken);
        var recordingIds = tracks.Where(item => item.CanonicalRecordingId.HasValue)
            .Select(item => item.CanonicalRecordingId!.Value).Distinct().ToArray();
        var explicitness = await db.CanonicalRecordings.AsNoTracking().Where(item => recordingIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, item => item.IsExplicit, cancellationToken);
        var candidates = decisionEngine.PrepareCandidates(tracks.Select(item => LocalCopyPreference.ToCandidate(item) with
        {
            IsExplicit = item.CanonicalRecordingId is { } recordingId ? explicitness.GetValueOrDefault(recordingId) : null
        }));
        if (_rematchLibraries.Count >= 8) _rematchLibraries.Clear();
        return _rematchLibraries[key] = new(revision, now, tracks, candidates,
            await FailedScansAsync(db, snapshot.OwnerUserId, now - LocalLibraryAvailability.MaximumIndexAge, cancellationToken));
    }

    private static async Task<FailedScan[]> FailedScansAsync(AllstarrDbContext db, Guid owner, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var failures = await db.Jobs.AsNoTracking()
            .Where(item => item.Type == "library.index" && item.OwnerUserId == owner && item.LastErrorCode != null &&
                item.LastAttemptCompletedAt >= since)
            .Select(item => new { item.LastAttemptCompletedAt, item.PayloadJson })
            .ToArrayAsync(cancellationToken);
        return failures.Select(item => Read(item.PayloadJson) is { } scan ? new FailedScan(item.LastAttemptCompletedAt, scan) : null)
            .OfType<FailedScan>().ToArray();

        static LibraryIndexJobPayload? Read(string json)
        {
            try { return JsonSerializer.Deserialize<LibraryIndexJobPayload>(json); }
            catch (JsonException) { return null; }
        }
    }

    private async Task DescribeSourceAsync(RematchedSong song, CancellationToken cancellationToken)
    {
        var (db, snapshot, source) = (song.Db, song.Snapshot, song.SourceIdentity);
        var payload = ReadMetadata(snapshot.PayloadJson);
        song.Isrc = payload.Isrc;
        var musicBrainzIsrcs = await LoadMusicBrainzIsrcsAsync(db, [payload.MusicBrainzRecordingId], cancellationToken);
        song.Source = new ExternalTrackMatchSnapshot(
            snapshot.Id.ToString("N"),
            source?.ProviderId ?? snapshot.ProviderId,
            source?.ExternalId ?? snapshot.ExternalIdHash,
            payload.Title ?? "Unknown",
            payload.Artist ?? "Unknown",
            payload.Album,
            payload.AlbumArtist,
            ReadDurationMilliseconds(snapshot.PayloadJson),
            payload.Isrc,
            payload.MusicBrainzRecordingId,
            payload.IsExplicit)
        {
            DurationProvenance = payload.DurationProvenance,
            MusicBrainzRecordingIsrcs = musicBrainzIsrcs.GetValueOrDefault(payload.MusicBrainzRecordingId ?? "")
        };
        var ownerPolicy = effectivePolicies == null ? null :
            await effectivePolicies.ResolveForUserAsync(snapshot.OwnerUserId, cancellationToken);
        song.AutomaticSource = ownerPolicy?.IsAutomatic(song.Source.ProviderId) ??
            await AutomaticSourceAsync(snapshot.OwnerUserId, song.Source.ProviderId, cancellationToken);
        if (!song.AutomaticSource || source == null) return;
        var aliases = (await LoadCrossLinksAsync(db, [source.CanonicalRecordingId], cancellationToken))
            .GetValueOrDefault(source.CanonicalRecordingId);
        song.Source = song.Source with { ExactProviderAliases = FilterAutomaticCrossLinks(aliases, ownerPolicy) };
    }

    // Compares the song with the library, then with the music services if the library alone doesn't settle it.
    // Returns an answer when the match the song has stays as it is.
    private async Task<TrackRematchCommandResult?> DecideAsync(RematchedSong song, CancellationToken cancellationToken)
    {
        PrepareLibraryCandidates(song);
        var snapshot = song.Snapshot;
        var rejectsEveryCopy = song.Manual is { Decision: ManualOverrideDecision.Reject, LibraryTrackId: null };
        var engine = await DecisionEngineAsync(cancellationToken, snapshot.OwnerUserId);
        song.Decision = engine.Decide(song.Scope, song.Source, song.LocalCandidates, song.RejectedLibraryTrack);
        var searchAgain = song.PolicyVersion is TrackRematchAllService.RolloutPolicyVersion or TrackRematchAllService.RolloutFallbackPolicyVersion &&
                          song.ExistingSelection?.State != TrackMatchState.Accepted;
        if (song.AutomaticSource && song.Execution != null && playableSearch != null &&
            song.Manual?.Decision is not ManualOverrideDecision.Pin && !rejectsEveryCopy &&
            song.Decision.State != TrackMatchReviewState.Pinned &&
            (searchAgain || !engine.CanSkipProviderComparison(song.Decision)))
        {
            song.Playable = await FindServiceCopiesAsync(song, playableSearch, song.Execution, searchAgain, cancellationToken);
            song.Decision = song.Playable.Decision;
            // A search that some services didn't answer, or that found no service copy of a song that had them,
            // failed rather than proved the copies gone, so it can't replace a stronger match.
            return song.RejectedLibraryTrack == null && song.ExistingSelection is { } previous &&
                Strength(song.Decision.State) < Strength(previous.State) &&
                (song.Playable.SearchIncomplete || !song.Decision.Candidates.Any(candidate => !candidate.IsLocal) &&
                    StoredProviderEvidence(previous.CandidateResultsJson).Length > 0)
                ? new(false, TrackMatchCommandFailure.ServicesUnavailable,
                    song.Playable.SearchIncomplete
                        ? "Some music services didn't answer, so the current match was kept. Try again in a minute."
                        : "No music service found this song this time, so the current match was kept.")
                : null;
        }
        // When no service was asked, a match to a service copy cannot be judged, so it stays rather than looking unmatched.
        return song.AutomaticSource && song.Manual?.Decision is not ManualOverrideDecision.Reject && song.RejectedLibraryTrack == null &&
            song.LatestDecision is { LibraryTrackId: null } kept && Strength(song.Decision.State) < Strength(kept.State)
            ? new(true, State: kept.State.ToString().ToLowerInvariant(), Confidence: kept.Confidence, DecisionVersion: song.LatestVersion)
            : null;
    }

    private void PrepareLibraryCandidates(RematchedSong song)
    {
        var (snapshot, library, manual) = (song.Snapshot, song.Library, song.Manual);
        song.LocalCandidates = song.AutomaticSource ? song.SharedLibrary.Candidates : decisionEngine.PrepareCandidates([]);
        song.Scope = new TrackMatchScope(
            snapshot.OwnerUserId,
            snapshot.BackendInstanceId,
            snapshot.ProviderAccountId,
            2,
            snapshot.SnapshotVersion,
            library.Select(item => item.BackendLibraryId).ToHashSet(StringComparer.Ordinal));
        song.RejectedLibraryTrack = manual is { Decision: ManualOverrideDecision.Reject, LibraryTrackId: { } rejected } &&
            library.Any(item => item.Id == rejected)
                ? new ScopedTrackMatchOverride(snapshot.OwnerUserId, song.Source.ProviderId, song.Source.ExternalId, null,
                    new HashSet<Guid> { rejected })
                : null;
    }

    private static async Task<PlayableTrackMatch> FindServiceCopiesAsync(RematchedSong song, TrackMatchPlayableSearch search,
        ProtocolExecutionContext execution, bool searchAgain, CancellationToken cancellationToken)
    {
        var source = song.SourceIdentity;
        var knownCopies = source == null
            ? []
            : await song.Db.ProviderTrackIdentities.AsNoTracking()
                .Where(item =>
                    item.CanonicalRecordingId == source.CanonicalRecordingId &&
                    item.Id != source.Id &&
                    item.ResourceKind == ProviderResourceKind.Track &&
                    item.VerificationMethod != "source-snapshot-hash" &&
                    item.VerificationMethod != CatalogIdentityPolicy.SupersededVerificationMethod &&
                    (item.Verification == ProviderIdentityVerification.Verified ||
                     item.Verification == ProviderIdentityVerification.Pinned))
                .ToArrayAsync(cancellationToken);
        var reused = source == null || searchAgain
            ? null
            : await search.ReuseAsync(
                execution, song.Source, song.Scope, knownCopies,
                song.LocalCandidates.Select(song.Source), song.RejectedLibraryTrack, cancellationToken, song.UnavailableIdentities);
        return reused ?? await search.MatchAsync(
            execution,
            song.Source,
            song.Scope,
            song.Library.Select(LocalCopyPreference.ToCandidate).ToArray(),
            song.RejectedLibraryTrack,
            cancellationToken,
            allowIncompleteSearch: song.PolicyVersion != TrackRematchAllService.RolloutPolicyVersion);
    }

    // Whether the song now plays from a service copy, not a library one.
    private static bool IsServiceMatch(RematchedSong song) =>
        song.Decision.State is TrackMatchReviewState.Accepted or TrackMatchReviewState.Suggested &&
        song.Playable != null && song.SelectedTrack == null;

    // The recording the decision belongs to; a service copy's id is linked to it. Null when that link was refused.
    private async Task<Guid?> DecidedRecordingAsync(RematchedSong song, TrackMatchActor actor, CancellationToken cancellationToken)
    {
        if (!IsServiceMatch(song) || song.Playable!.SelectedExternal is not { } selectedExternal)
        {
            var selected = song.SelectedTrack;
            return selected != null && song.ExistingSelection is { State: TrackMatchState.Accepted } existing &&
                StoredProviderEvidence(existing.CandidateResultsJson).Length > 0
                    ? existing.CanonicalRecordingId ?? song.SourceIdentity?.CanonicalRecordingId ?? selected.CanonicalRecordingId
                    : selected?.CanonicalRecordingId ?? song.SourceIdentity?.CanonicalRecordingId;
        }
        song.SourceIdentity ??= await AddSourceIdentityAsync(song, actor, cancellationToken);
        // A service song under another code belongs to a recording of its own until a person says otherwise.
        return TrackMatchDecisionEngine.AwaitsConfirmation(song.Decision)
            ? song.SourceIdentity.CanonicalRecordingId
            : await LinkExternalIdentitiesAsync(
                song.Db,
                CatalogActor(actor, song.Snapshot),
                song.SourceIdentity,
                selectedExternal,
                song.Playable.RoutableExternalCandidates,
                song.UnavailableIdentities,
                song.Decision.State,
                song.LatestVersion + 1,
                clock.UtcNow,
                cancellationToken);
    }

    private async Task<ProviderTrackIdentityRecord> AddSourceIdentityAsync(
        RematchedSong song, TrackMatchActor actor, CancellationToken cancellationToken)
    {
        // A source whose ISRC a recording already carries is that recording, not a second one beside it.
        var code = string.IsNullOrWhiteSpace(song.Isrc) ? null
            : song.Isrc.Trim().Replace("-", "", StringComparison.Ordinal).ToUpperInvariant();
        var known = code == null ? null : await song.Db.CanonicalRecordings.Where(item => item.MergedIntoId == null &&
                item.Identifiers.Any(identifier => identifier.Kind == RecordingIdentifierKinds.Isrc && identifier.Value == code))
            .Select(item => (Guid?)item.Id).FirstOrDefaultAsync(cancellationToken);
        if (known == null)
        {
            var canonical = TrackIdentityService.CreateProvisionalRecording(actor.UserId, clock.UtcNow, song.Isrc);
            song.Db.CanonicalRecordings.Add(canonical);
            known = canonical.Id;
        }
        return AddSourceSnapshotIdentity(song.Db, song.Snapshot, known.Value, song.LatestVersion + 1, clock.UtcNow);
    }

    private static MatchDecisionInput DecisionInput(RematchedSong song, Guid? recordingId)
    {
        var (snapshot, version) = (song.Snapshot, song.LatestVersion + 1);
        var input = IsServiceMatch(song) && recordingId.HasValue
            ? MatchDecisionInput.FromExternalDecision(
                snapshot.Id, recordingId.Value, song.Decision, version, snapshot.SnapshotVersion, song.LocalCandidates.Revision, song.PolicyVersion)
            : MatchDecisionInput.FromDecision(
                snapshot.Id, recordingId, song.Decision, version, snapshot.SnapshotVersion, song.LocalCandidates.Revision, song.PolicyVersion);
        var serviceCopies = song.ExistingSelection == null ? [] : StoredProviderEvidence(song.ExistingSelection.CandidateResultsJson);
        return song.SelectedTrack == null || serviceCopies.Length == 0 ? input : input with
        {
            CandidateResultsJson = JsonSerializer.Serialize(
                song.Decision.Candidates.Select(item => JsonSerializer.SerializeToElement(item)).Concat(serviceCopies))
        };
    }

    // The decision another request saved under the same version, when it says the same.
    private static async Task<TrackMatchRecord?> SameDecisionSavedElsewhereAsync(AllstarrDbContext db,
        ExternalMetadataSnapshotRecord snapshot, MatchDecisionInput input, CancellationToken cancellationToken)
    {
        var winner = await db.TrackMatches.AsNoTracking().SingleOrDefaultAsync(item =>
            item.OwnerUserId == snapshot.OwnerUserId &&
            item.ExternalSnapshotId == snapshot.Id &&
            item.DecisionVersion == input.DecisionVersion,
            cancellationToken);
        var comparable = winner?.CanonicalRecordingId.HasValue == true &&
                         input.CanonicalRecordingId.HasValue &&
                         !input.LibraryTrackId.HasValue
            ? input with { CanonicalRecordingId = winner.CanonicalRecordingId }
            : input;
        return winner != null && MatchesImmutableDecision(winner, comparable) ? winner : null;
    }

    private static int Strength(TrackMatchReviewState state) => state switch
    {
        TrackMatchReviewState.Accepted or TrackMatchReviewState.Pinned => 2,
        TrackMatchReviewState.Suggested or TrackMatchReviewState.Ambiguous => 1,
        _ => 0
    };

    private static int Strength(TrackMatchState state) => state switch
    {
        TrackMatchState.Accepted or TrackMatchState.Pinned => 2,
        TrackMatchState.Suggested or TrackMatchState.Ambiguous => 1,
        _ => 0
    };

    private async Task<TrackRematchCommandResult> LocalLibraryUnavailableAsync(
        AllstarrDbContext db,
        ExternalMetadataSnapshotRecord snapshot,
        string correlationId,
        string policyVersion,
        CancellationToken cancellationToken)
    {
        if (!TrackRematchAllService.IsManagedPolicy(policyVersion))
        {
            db.AuditEvents.Add(new AuditEventRecord
            {
                Id = Guid.CreateVersion7(),
                ActorUserId = snapshot.OwnerUserId,
                Category = "track-rematch",
                Action = "automatic.review",
                Outcome = "retry_local_library_unavailable",
                CorrelationId = correlationId,
                DetailsJson = JsonSerializer.Serialize(new { row = TrackRematchAllService.RowHash(snapshot.Id) }),
                CreatedAt = clock.UtcNow
            });
            await db.SaveChangesAsync(cancellationToken);
        }
        return new(false, TrackMatchCommandFailure.LocalLibraryUnavailable,
            "Your media server isn't answering, so the current match was kept. Try again once it does.");
    }

    private async Task<bool> LocalLibraryAvailableAsync(
        AllstarrDbContext db,
        ExternalMetadataSnapshotRecord snapshot,
        Guid existingLocalId,
        BackendLibraryAccessContext access,
        RematchLibrary shared,
        CancellationToken cancellationToken)
    {
        if (configuration != null && snapshot.Protocol.Equals("jellyfin", StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(configuration["Jellyfin:Url"]) || string.IsNullOrWhiteSpace(configuration["Jellyfin:ApiKey"])))
            return false;
        if (access.Context == null || !access.Access.Succeeded) return false;
        // A song the media server itself says it no longer has isn't coming back: the library is there without it, and the
        // song is matched again. Its own index time is only that mark, so the library's other songs tell how fresh it is.
        // It counts whether or not the listener can open its library, which may have been removed along with it.
        var protocol = snapshot.Protocol.ToLowerInvariant();
        var existing = shared.Tracks.FirstOrDefault(item => item.Id == existingLocalId) ??
            await db.LibraryTracks.AsNoTracking().FirstOrDefaultAsync(item => item.Id == existingLocalId &&
                item.IndexedAt == LibraryTrackRecord.Gone && item.Protocol == protocol &&
                item.BackendInstanceId == snapshot.BackendInstanceId, cancellationToken);
        if (existing == null) return false;
        var library = shared.Tracks.Where(item => item.BackendLibraryId == existing.BackendLibraryId).ToArray();
        // A removed library has no songs left to tell, so the listener's others do.
        var lastIndexedAt = (library.Length == 0 && LibraryTrackRecord.IsGone(existing.IndexedAt) ? shared.Tracks : library)
            .Max(item => (DateTimeOffset?)item.IndexedAt);
        if (lastIndexedAt == null || clock.UtcNow - lastIndexedAt >= LocalLibraryAvailability.MaximumIndexAge) return false;
        return !shared.FailedScans.Any(item => item.At >= lastIndexedAt &&
            item.Scan.BackendInstanceId == snapshot.BackendInstanceId && item.Scan.BackendPrincipalId == snapshot.BackendPrincipalId &&
            (item.Scan.BackendLibraryId == null || item.Scan.BackendLibraryId == existing.BackendLibraryId));
    }

    private static async Task<bool> HasManualAuthorityAsync(
        AllstarrDbContext db,
        ExternalMetadataSnapshotRecord snapshot,
        CancellationToken cancellationToken)
    {
        return await ManualTrackOverrides.ForSource(db, snapshot).AsNoTracking().AnyAsync(item =>
            item.RevokedAt == null && (item.OwnerUserId == snapshot.OwnerUserId || item.OwnerUserId == null),
            cancellationToken);
    }

    private static async Task<Guid?> LinkExternalIdentitiesAsync(
        AllstarrDbContext db,
        ProviderActorContext actor,
        ProviderTrackIdentityRecord source,
        Song selected,
        IReadOnlyList<Song> routable,
        IReadOnlySet<Guid> unavailableIdentities,
        TrackMatchReviewState state,
        int decisionVersion,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var verificationMethod = state == TrackMatchReviewState.Suggested
            ? "automatic-suggestion"
            : "automatic-match";
        var canonicalRecordingId = await LinkExternalIdentityAsync(
            db, actor, source, selected, source.CanonicalRecordingId, true, verificationMethod,
            decisionVersion, now, unavailableIdentities, cancellationToken);
        if (!canonicalRecordingId.HasValue)
            return null;
        foreach (var alternate in routable.Where(song =>
                     !string.Equals(song.ExternalProvider, selected.ExternalProvider, StringComparison.OrdinalIgnoreCase) ||
                     !string.Equals(song.ExternalId, selected.ExternalId, StringComparison.Ordinal)))
        {
            await LinkExternalIdentityAsync(
                db, actor, source, alternate, canonicalRecordingId.Value, false, verificationMethod,
                decisionVersion, now, unavailableIdentities, cancellationToken);
        }
        return canonicalRecordingId;
    }

    private static async Task<Guid?> LinkExternalIdentityAsync(
        AllstarrDbContext db,
        ProviderActorContext actor,
        ProviderTrackIdentityRecord source,
        Song song,
        Guid canonicalRecordingId,
        bool primary,
        string verificationMethod,
        int decisionVersion,
        DateTimeOffset now,
        IReadOnlySet<Guid> unavailableIdentities,
        CancellationToken cancellationToken)
    {
        var providerId = allstarr.Providers.Apple.AppleMusicClient.NormalizeProviderId(
            song.ExternalProvider!);
        var externalId = song.ExternalId!.Trim();
        var externalHash = CanonicalCatalogKeys.Hash(externalId);
        var identity = await db.ProviderTrackIdentities.SingleOrDefaultAsync(item =>
            item.ProviderId == providerId &&
            item.ResourceKind == ProviderResourceKind.Track &&
            item.CatalogNamespace == "default" &&
            item.Scope == ProviderIdentityScope.Catalog &&
            item.ExternalIdHash == externalHash,
            cancellationToken);
        if (identity != null && primary)
        {
            canonicalRecordingId = identity.CanonicalRecordingId;
            var mergedId = await TryMergeProvisionalIdentityAsync(
                db, source, canonicalRecordingId, actor, "match-source-merge", now, cancellationToken);
            if (!mergedId.HasValue) return null;
            canonicalRecordingId = mergedId.Value;
        }
        if (identity != null && identity.CanonicalRecordingId != canonicalRecordingId)
            return canonicalRecordingId;

        var recording = db.CanonicalRecordings.Local.FirstOrDefault(item => item.Id == canonicalRecordingId)
            ?? await db.CanonicalRecordings.SingleAsync(item => item.Id == canonicalRecordingId, cancellationToken);
        await db.ProviderTrackIdentities.Where(item =>
            item.CanonicalRecordingId == canonicalRecordingId && item.ProviderId == providerId &&
            item.ResourceKind == ProviderResourceKind.Track && item.CatalogNamespace == "default" &&
            item.Scope == ProviderIdentityScope.Catalog).LoadAsync(cancellationToken);
        var active = CatalogIdentityPolicy.OrderForPlayback(db.ProviderTrackIdentities.Local.Where(item =>
            item.CanonicalRecordingId == canonicalRecordingId && item.ProviderId == providerId &&
            item.ResourceKind == ProviderResourceKind.Track && item.CatalogNamespace == "default" &&
            item.Scope == ProviderIdentityScope.Catalog && CatalogIdentityPolicy.IsActive(item))).ToArray();
        var current = active.FirstOrDefault(item => item.Verification == ProviderIdentityVerification.Pinned)
            ?? active.FirstOrDefault(CatalogIdentityPolicy.IsPlaybackEligible)
            ?? active.FirstOrDefault();
        if (current != null && current.Id != identity?.Id)
        {
            var strictlyBetter = verificationMethod == "automatic-match" &&
                (current.VerificationMethod == "automatic-suggestion" || unavailableIdentities.Contains(current.Id));
            if (current.Verification == ProviderIdentityVerification.Pinned || !strictlyBetter)
            {
                foreach (var duplicate in active.Where(item => item.Id != current.Id))
                    CatalogIdentityPolicy.Supersede(duplicate, now);
                return canonicalRecordingId;
            }
        }
        // Fence competing provider choices through the recording's existing concurrency token.
        recording.Revision++;
        recording.UpdatedAt = now;
        foreach (var previous in active.Where(item => item.Id != identity?.Id))
            CatalogIdentityPolicy.Supersede(previous, now);
        if (identity != null)
        {
            if (identity.Verification != ProviderIdentityVerification.Pinned &&
                (identity.VerificationMethod == CatalogIdentityPolicy.SupersededVerificationMethod ||
                 identity.VerificationMethod == ManualTrackAuthorityPolicy.ReleasedProviderVerificationMethod ||
                 verificationMethod == "automatic-match" && identity.VerificationMethod == "automatic-suggestion"))
            {
                identity.VerificationMethod = verificationMethod;
                identity.DecisionVersion = decisionVersion;
                identity.VerifiedAt = now;
                identity.UpdatedAt = now;
                identity.Revision++;
            }
            return canonicalRecordingId;
        }

        identity = new ProviderTrackIdentityRecord
        {
            Id = Guid.CreateVersion7(),
            CanonicalRecordingId = canonicalRecordingId,
            ProviderId = providerId,
            ResourceKind = ProviderResourceKind.Track,
            CatalogNamespace = "default",
            Scope = ProviderIdentityScope.Catalog,
            ExternalId = externalId,
            ExternalIdHash = externalHash,
            Verification = ProviderIdentityVerification.Verified,
            VerificationMethod = verificationMethod,
            DecisionVersion = decisionVersion,
            VerifiedAt = now,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.ProviderTrackIdentities.Add(identity);
        return canonicalRecordingId;
    }
}
