using System.Text.Json;
using allstarr.Core.Capabilities;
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
                null, ConcurrentWriteRetries, cancellationToken),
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
                null,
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

    private async Task<TrackRematchCommandResult> RematchSnapshotAsync(
        TrackMatchActor actor,
        Guid externalSnapshotId,
        string correlationId,
        string policyVersion,
        ProtocolExecutionContext? execution,
        Guid? excludedProviderIdentityId,
        int retriesRemaining,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var snapshot = await db.ExternalMetadataSnapshots.SingleOrDefaultAsync(
            item => item.Id == externalSnapshotId,
            cancellationToken);
        if (snapshot == null)
            return new(false, TrackMatchCommandFailure.NotFound, "Track snapshot was not found");
        if (!actor.IsAdministrator && snapshot.OwnerUserId != actor.UserId)
            return new(false, TrackMatchCommandFailure.Forbidden, "Track snapshot is outside your account");
        if (snapshot.ResourceKind != "track" || snapshot.ProviderId == "allstarr")
            return new(false, TrackMatchCommandFailure.Invalid, "A track snapshot is required");
        // Work in the background runs as the song's owner, so their music services are compared as on a request of theirs;
        // without them only library songs are, and a song matched to a service copy would look unmatched.
        if (execution == null &&
            (await OwnerAccount.LoadAsync(db, [snapshot.OwnerUserId], cancellationToken)).GetValueOrDefault(snapshot.OwnerUserId) is { } owner)
            execution = owner.Execution(snapshot.OwnerUserId, snapshot.Protocol, snapshot.BackendInstanceId, snapshot.BackendPrincipalId,
                correlationId, clock.UtcNow.AddMinutes(2), cancellationToken);

        var catalogActor = CatalogActor(actor, snapshot);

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
        var manual = (await ManualTrackOverrides.ReadAsync(
            db, snapshot, actor.UserId, cancellationToken)).Effective;
        var latestDecision = await db.TrackMatches.AsNoTracking()
            .Where(item => item.ExternalSnapshotId == snapshot.Id)
            .OrderByDescending(item => item.DecisionVersion)
            .FirstOrDefaultAsync(cancellationToken);
        var latestVersion = latestDecision?.DecisionVersion ?? 0;
        var existingSelection = latestDecision ?? await db.TrackMatches.AsNoTracking()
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
        if (TrackRematchAllService.RequiresAuthorityGuard(policyVersion) &&
            await HasManualAuthorityAsync(
                db,
                snapshot,
                source?.CanonicalRecordingId ?? latestDecision?.CanonicalRecordingId,
                cancellationToken))
            return new(
                false,
                TrackMatchCommandFailure.Conflict,
                "A manual match became authoritative while the full rematch was running")
            { Lasting = true };
        // A pin to a service copy decides the song, and a decision row can only name a library copy, so leave it.
        if (manual is { Decision: ManualOverrideDecision.Pin, LibraryTrackId: null })
            return new(true, State: "pinned", Confidence: latestDecision?.Confidence ?? 0, DecisionVersion: latestVersion);
        BackendLibraryAccessContext access;
        try
        {
            access = execution == null
                ? await libraryAccess.ResolveUserAsync(snapshot.OwnerUserId, cancellationToken)
                : new(execution, await libraryAccess.ResolveAsync(execution, cancellationToken));
        }
        catch (Exception exception) when (existingSelection?.LibraryTrackId.HasValue == true &&
            !cancellationToken.IsCancellationRequested &&
            exception is HttpRequestException or InvalidOperationException or UnauthorizedAccessException or OperationCanceledException)
        {
            return await LocalLibraryUnavailableAsync(db, snapshot, correlationId, policyVersion, cancellationToken);
        }
        var candidateQuery = LibraryTrackAccess.Query(db, access);
        var candidates = await candidateQuery.Where(item =>
                item.BackendInstanceId == snapshot.BackendInstanceId)
            .ToListAsync(cancellationToken);
        if (existingSelection?.LibraryTrackId is { } existingLocalId &&
            !await LocalLibraryAvailableAsync(db, snapshot, existingLocalId, access, candidates, cancellationToken))
            return await LocalLibraryUnavailableAsync(db, snapshot, correlationId, policyVersion, cancellationToken);
        var payload = ReadMetadata(snapshot.PayloadJson);
        var musicBrainzIsrcs = await LoadMusicBrainzIsrcsAsync(db, [payload.MusicBrainzRecordingId], cancellationToken);
        var sourceTrack = new ExternalTrackMatchSnapshot(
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
        var automaticSource = ownerPolicy?.IsAutomatic(sourceTrack.ProviderId) ??
            await AutomaticSourceAsync(snapshot.OwnerUserId, sourceTrack.ProviderId, cancellationToken);
        if (automaticSource && source != null)
        {
            var aliases = (await LoadCrossLinksAsync(db, [source.CanonicalRecordingId], cancellationToken))
                .GetValueOrDefault(source.CanonicalRecordingId);
            sourceTrack = sourceTrack with
            {
                ExactProviderAliases = FilterAutomaticCrossLinks(aliases, ownerPolicy)
            };
        }
        var recordingIds = candidates.Where(item => item.CanonicalRecordingId.HasValue)
            .Select(item => item.CanonicalRecordingId!.Value).Distinct().ToArray();
        var explicitness = await db.CanonicalRecordings.AsNoTracking().Where(item => recordingIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, item => item.IsExplicit, cancellationToken);
        var localCandidates = decisionEngine.PrepareCandidates(automaticSource ? candidates.Select(item => ToLocalCandidate(item) with
        {
            IsExplicit = item.CanonicalRecordingId is { } recordingId ? explicitness.GetValueOrDefault(recordingId) : null
        }) : []);
        var libraryIndexRevision = localCandidates.Revision;
        var scope = new TrackMatchScope(

            snapshot.OwnerUserId,
            snapshot.BackendInstanceId,

            snapshot.ProviderAccountId,
            2,
            snapshot.SnapshotVersion,
            candidates.Select(item => item.BackendLibraryId).ToHashSet(StringComparer.Ordinal));
        var rejectedOverride =
            manual?.Decision == ManualOverrideDecision.Reject &&
            manual.LibraryTrackId.HasValue &&
            candidates.Any(item => item.Id == manual.LibraryTrackId.Value)
                ? new ScopedTrackMatchOverride(

                    snapshot.OwnerUserId,

                    sourceTrack.ProviderId,
                    sourceTrack.ExternalId,
                    null,
                    new HashSet<Guid> { manual.LibraryTrackId.Value })
                : null;
        var effectiveEngine = await DecisionEngineAsync(cancellationToken, snapshot.OwnerUserId);
        var decision = effectiveEngine.Decide(scope, sourceTrack, localCandidates, rejectedOverride);
        PlayableTrackMatch? playable = null;
        var servicesAsked = false;
        var unavailableIdentities = new HashSet<Guid>();
        if (excludedProviderIdentityId.HasValue) unavailableIdentities.Add(excludedProviderIdentityId.Value);
        var searchAgain = (policyVersion is TrackRematchAllService.RolloutPolicyVersion or TrackRematchAllService.RolloutFallbackPolicyVersion) &&
                          existingSelection?.State != TrackMatchState.Accepted;
        if (automaticSource && execution != null &&
            playableSearch != null &&
            manual?.Decision is not ManualOverrideDecision.Pin &&
            !(manual?.Decision == ManualOverrideDecision.Reject && !manual.LibraryTrackId.HasValue) &&
            decision.State != TrackMatchReviewState.Pinned &&
            (searchAgain || !effectiveEngine.CanSkipProviderComparison(decision)))
        {
            servicesAsked = true;
            var cachedRoutes = source == null
                ? []
                : await db.ProviderTrackIdentities.AsNoTracking()
                    .Where(item =>
                        item.CanonicalRecordingId == source.CanonicalRecordingId &&
                        item.Id != source.Id &&
                        item.Id != excludedProviderIdentityId &&
                        item.ResourceKind == ProviderResourceKind.Track &&
                        item.VerificationMethod != "source-snapshot-hash" &&
                        item.VerificationMethod != CatalogIdentityPolicy.SupersededVerificationMethod &&
                        (item.Verification == ProviderIdentityVerification.Verified ||
                         item.Verification == ProviderIdentityVerification.Pinned))
                    .ToArrayAsync(cancellationToken);
            playable = source == null || searchAgain
                ? null
                : await playableSearch.ReuseAsync(
                    execution, sourceTrack, scope, cachedRoutes,
                    localCandidates.Select(sourceTrack), rejectedOverride, cancellationToken, unavailableIdentities);
            playable ??= await playableSearch.MatchAsync(
                execution,
                sourceTrack,
                scope,
                candidates.Select(ToLocalCandidate).ToArray(),
                rejectedOverride,
                cancellationToken,
                allowIncompleteSearch: policyVersion != TrackRematchAllService.RolloutPolicyVersion);
            decision = playable.Decision;
            // A search that some services didn't answer, or that found no service copy of a song that had them,
            // failed rather than proved the copies gone, so it can't replace a stronger match.
            if (rejectedOverride == null && existingSelection is { } previous &&
                Strength(decision.State) < Strength(previous.State) &&
                (playable.SearchIncomplete || !decision.Candidates.Any(candidate => !candidate.IsLocal) &&
                    StoredProviderEvidence(previous.CandidateResultsJson).Length > 0))
                return new(false, TrackMatchCommandFailure.ServicesUnavailable,
                    "Some music services didn't answer, so the current match was kept. Try again in a minute.");
        }
        // When no service was asked, a match to a service copy cannot be judged, so it stays rather than looking unmatched.
        if (!servicesAsked && automaticSource && manual?.Decision is not ManualOverrideDecision.Reject && rejectedOverride == null &&
            latestDecision is { LibraryTrackId: null } kept && Strength(decision.State) < Strength(kept.State))
            return new(true, State: kept.State.ToString().ToLowerInvariant(), Confidence: kept.Confidence, DecisionVersion: latestVersion);
        var selected = decision.SelectedLibraryTrackId.HasValue
            ? candidates.SingleOrDefault(item => item.Id == decision.SelectedLibraryTrackId.Value)
            : null;
        var externalRoutable =
            (decision.State is TrackMatchReviewState.Accepted or TrackMatchReviewState.Suggested) &&
            playable != null &&
            selected == null;
        var selectedExternal = externalRoutable ? playable!.SelectedExternal : null;
        var retainedProviderEvidence = existingSelection == null ? [] : StoredProviderEvidence(existingSelection.CandidateResultsJson);
        Guid? canonicalRecordingId = selected != null && retainedProviderEvidence.Length > 0 &&
            existingSelection?.State == TrackMatchState.Accepted
                ? existingSelection.CanonicalRecordingId ?? source?.CanonicalRecordingId ?? selected.CanonicalRecordingId
                : selected?.CanonicalRecordingId ?? source?.CanonicalRecordingId;
        try
        {
            if (externalRoutable && selectedExternal != null)
            {
                if (source == null)
                {
                    // A source whose ISRC a recording already carries is that recording, not a second one beside it.
                    var code = string.IsNullOrWhiteSpace(payload.Isrc) ? null
                        : payload.Isrc.Trim().Replace("-", "", StringComparison.Ordinal).ToUpperInvariant();
                    var known = code == null ? null : await db.CanonicalRecordings.Where(item => item.MergedIntoId == null &&
                            item.Identifiers.Any(identifier => identifier.Kind == RecordingIdentifierKinds.Isrc && identifier.Value == code))
                        .Select(item => (Guid?)item.Id).FirstOrDefaultAsync(cancellationToken);
                    if (known == null)
                    {
                        var canonical = TrackIdentityService.CreateProvisionalRecording(actor.UserId, clock.UtcNow, payload.Isrc);
                        db.CanonicalRecordings.Add(canonical);
                        known = canonical.Id;
                    }
                    source = await AddSourceSnapshotIdentityAsync(
                        db, catalogActor, snapshot, known.Value, latestVersion + 1,
                        clock.UtcNow, cancellationToken);
                }
                // A service song under another code belongs to a recording of its own until a person says otherwise.
                canonicalRecordingId = TrackMatchDecisionEngine.AwaitsConfirmation(decision)
                    ? source.CanonicalRecordingId
                    : await LinkExternalIdentitiesAsync(
                        db,
                        catalogActor,
                        source,
                        selectedExternal,
                        playable!.RoutableExternalCandidates,
                        unavailableIdentities,
                        decision.State,
                        latestVersion + 1,
                        clock.UtcNow,
                        cancellationToken);
                if (!canonicalRecordingId.HasValue)
                    return new(false, TrackMatchCommandFailure.Conflict,
                        "The source recording has conflicting identity evidence; review the match before merging it.")
                    { Lasting = true };
            }
        }
        catch (InvalidOperationException) when (retriesRemaining > 0)
        {
            return await RematchSnapshotAsync(
                actor,
                externalSnapshotId,
                correlationId,
                policyVersion,
                execution,
                excludedProviderIdentityId,
                retriesRemaining - 1,
                cancellationToken);
        }
        var input = externalRoutable && canonicalRecordingId.HasValue
            ? MatchDecisionInput.FromExternalDecision(
                snapshot.Id,
                canonicalRecordingId.Value,
                decision,
                latestVersion + 1,
                snapshot.SnapshotVersion,
                libraryIndexRevision,
                policyVersion)
            : MatchDecisionInput.FromDecision(
                snapshot.Id,
                canonicalRecordingId,
                decision,
                latestVersion + 1,
                snapshot.SnapshotVersion,
                libraryIndexRevision,
                policyVersion);
        if (selected != null && retainedProviderEvidence.Length > 0)
            input = input with
            {
                CandidateResultsJson = JsonSerializer.Serialize(
                decision.Candidates.Select(item => JsonSerializer.SerializeToElement(item)).Concat(retainedProviderEvidence))
            };
        var record = ToRecord(
            input, snapshot.OwnerUserId,
            correlationId, clock.UtcNow);
        if (TrackRematchAllService.RequiresAuthorityGuard(policyVersion) &&
            await HasManualAuthorityAsync(
                db, snapshot, canonicalRecordingId, cancellationToken))
            return new(
                false,
                TrackMatchCommandFailure.Conflict,
                "A manual match became authoritative while the full rematch was running")
            { Lasting = true };
        db.TrackMatches.Add(record);
        if (TrackRematchAllService.IsManagedPolicy(policyVersion))
            db.AuditEvents.Add(TrackRematchAllService.SuccessAudit(

                snapshot.OwnerUserId,
                snapshot.Id,
                correlationId,
                record.DecisionVersion,
                record.DecidedAt,
                decision.State == TrackMatchReviewState.Accepted && selected != null &&
                existingSelection?.State == TrackMatchState.Accepted && !existingSelection.LibraryTrackId.HasValue));
        var renames = TrackIdentityService.PendingRenames(db);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            foreach (var (oldId, newId) in renames) nativeEvents?.Renamed(oldId, newId);
        }
        catch (DbUpdateException exception)
        {
            db.ChangeTracker.Clear();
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
            if (winner != null && MatchesImmutableDecision(winner, comparable))
            {
                record = winner;
            }
            else
            {
                if (retriesRemaining <= 0 || !IsConcurrentMatchWrite(exception))
                    throw;
                return await RematchSnapshotAsync(
                    actor,
                    externalSnapshotId,
                    correlationId,
                    policyVersion,
                    execution,
                    excludedProviderIdentityId,
                    retriesRemaining - 1,
                    cancellationToken);
            }
        }

        if (events != null) await events.MatchAsync(snapshot.Id, snapshot.OwnerUserId, automatic: true);
        if (crossLinks != null && source != null)
            await crossLinks.EnqueueAsync(snapshot.OwnerUserId, source.Id, correlationId, cancellationToken);
        return new(
            true,
            State: decision.State.ToString().ToLowerInvariant(),
            Confidence: decision.Confidence,
            CandidateCount: decision.Candidates.Count,
            DecisionVersion: record.DecisionVersion);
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
            "The local library is temporarily unavailable. The existing local match was kept; retry after the library refresh succeeds.");
    }

    private async Task<bool> LocalLibraryAvailableAsync(
        AllstarrDbContext db,
        ExternalMetadataSnapshotRecord snapshot,
        Guid existingLocalId,
        BackendLibraryAccessContext access,
        IReadOnlyList<LibraryTrackRecord> candidates,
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
        var existing = candidates.FirstOrDefault(item => item.Id == existingLocalId) ??
            await db.LibraryTracks.AsNoTracking().FirstOrDefaultAsync(item => item.Id == existingLocalId &&
                item.IndexedAt == LibraryTrackRecord.Gone && item.Protocol == protocol &&
                item.BackendInstanceId == snapshot.BackendInstanceId, cancellationToken);
        if (existing == null) return false;
        var library = candidates.Where(item => item.BackendLibraryId == existing.BackendLibraryId).ToArray();
        // A removed library has no songs left to tell, so the listener's others do.
        var lastIndexedAt = (library.Length == 0 && LibraryTrackRecord.IsGone(existing.IndexedAt) ? candidates : library)
            .Max(item => (DateTimeOffset?)item.IndexedAt);
        if (lastIndexedAt == null || clock.UtcNow - lastIndexedAt >= LocalLibraryAvailability.MaximumIndexAge) return false;
        var failures = await db.Jobs.AsNoTracking()
            .Where(item => item.Type == "library.index" && item.OwnerUserId == snapshot.OwnerUserId &&
                item.LastErrorCode != null && item.LastAttemptCompletedAt >= lastIndexedAt)
            .Select(item => item.PayloadJson)
            .ToArrayAsync(cancellationToken);
        foreach (var json in failures)
        {
            LibraryIndexJobPayload? payload;
            try { payload = JsonSerializer.Deserialize<LibraryIndexJobPayload>(json); }
            catch (JsonException) { continue; }
            if (payload?.BackendInstanceId == snapshot.BackendInstanceId &&
                payload.BackendPrincipalId == snapshot.BackendPrincipalId &&
                (payload.BackendLibraryId == null || payload.BackendLibraryId == existing.BackendLibraryId))
                return false;
        }
        return true;
    }

    private static async Task<bool> HasManualAuthorityAsync(
        AllstarrDbContext db,
        ExternalMetadataSnapshotRecord snapshot,
        Guid? canonicalRecordingId,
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
        var providerId = allstarr.Core.Providers.AppleMusicKit.AppleMusicClient.NormalizeProviderId(
            song.ExternalProvider!);
        var externalId = song.ExternalId!.Trim();
        var externalHash = Hash(externalId);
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
