using allstarr.Core.Capabilities;
using allstarr.Core.Operations;
using allstarr.Core.Routing;
using allstarr.Core.Settings;

namespace allstarr.Core.Downloads;

public sealed class ManagedTrackPlacementOptions
{
    public static readonly Guid DefaultRootId = new("2eb55833-0e65-5d36-8ee9-684587b0657d");
    public Guid RootId { get; set; }
    public string RootPath { get; set; } = string.Empty;
    public string PathTemplate { get; set; } = "{albumArtist}/{album}/{track} - {title}{extension}";
}

public sealed record ManagedTrackDownloadCommand(
    Guid OwnerUserId,
    Guid DurableJobId,
    string ProviderId,
    string ExternalTrackId,
    string CorrelationId,
    string IdempotencyKey,
    int Attempt,
    string RoutePurpose)
{
    public ProviderAudioQuality? RequestedQuality { get; init; }
    public IReadOnlyList<string>? ProviderPriority { get; init; }
    public Func<VerifiedProviderDownloadArtifact, bool>? AcceptArtifact { get; init; }
}

public sealed record ManagedTrackDownloadResult(
    bool Succeeded,
    bool Retryable = false,
    string? ErrorCode = null,
    string? SafeMessage = null,
    VerifiedProviderDownloadArtifact? Artifact = null)
{
    public static ManagedTrackDownloadResult Success(VerifiedProviderDownloadArtifact? artifact = null) =>
        new(true, Artifact: artifact);

    public static ManagedTrackDownloadResult Retry(string code, string message) =>
        new(false, true, code, message);

    public static ManagedTrackDownloadResult Failure(string code, string message) =>
        new(false, false, code, message);
}

public sealed class ManagedTrackDownloadService(
    IProviderRouter router,
    IProviderRegistry providers,
    ProviderDownloadArtifactResolver artifacts,
    IPlatformClock clock,
    ILogger<ManagedTrackDownloadService> logger,
    IEffectiveProviderPolicyResolver? effectivePolicies = null,
    allstarr.Core.Jobs.DurableJobQueue? jobs = null,
    allstarr.Core.Matching.ITrackIdentityService? identities = null)
{
    public async Task<ManagedTrackDownloadResult> ExecuteAsync(
        ManagedTrackDownloadCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ValidateScope(command);

        if (string.IsNullOrWhiteSpace(command.ExternalTrackId) ||
            string.IsNullOrWhiteSpace(command.ProviderId))
        {
            return ManagedTrackDownloadResult.Failure(
                "managed_download_external_id_required",
                "The managed download command has no provider track identity.");
        }

        var track = new ProviderExternalResourceId(
            command.ProviderId,
            ProviderResourceKind.Track,
            command.ExternalTrackId);
        var effectivePolicy = effectivePolicies == null
            ? null
            : await effectivePolicies.ResolveForUserAsync(command.OwnerUserId, cancellationToken);
        var cleanOnly = effectivePolicy?.Preferences.ExplicitFilter == "CleanOnly";
        // A recording names no service song, so its rating is checked on each service's own song once the router finds it.
        var recordingRoute = command.ProviderId == "allstarr";
        var actor = new ProviderActorContext(ProviderActorKind.SystemJob, null,
            durableJobId: command.DurableJobId, actingForUserId: command.OwnerUserId);
        if (cleanOnly && !recordingRoute)
        {
            var stored = identities == null ? [] : await identities.GetStoredSongsAsync(actor,
                $"ext-{command.ProviderId}-song-{command.ExternalTrackId}", cancellationToken);
            var evidence = stored.Where(song => song.ExternalProvider == command.ProviderId && song.ExternalId == command.ExternalTrackId).ToArray();
            if (evidence.Length == 0 || evidence.Any(song => !Core.Music.CleanRecordingPolicy.IsVerifiedClean(song)))
                return ManagedTrackDownloadResult.Failure("managed_download_clean_required", "Only verified clean recordings can be downloaded for this listener.");
        }
        var availableProviders = providers.FindByCapability(
                ProviderCapabilityKind.Download,
                includeNonOperational: true)
            .Select(item => item.Id)
            .ToArray();
        var priority = effectivePolicy?.ApplyProviderAvailability(
                           ProviderCapabilityKind.Download,
                           availableProviders)
                       ?? availableProviders;
        if (command.ProviderPriority != null) priority = command.ProviderPriority.Where(priority.Contains).ToArray();
        if (priority.Count == 0)
        {
            return ManagedTrackDownloadResult.Failure(
                "managed_download_provider_unavailable",
                "No managed download provider is available.");
        }

        var quality = Enum.GetValues<ProviderAudioQuality>();
        var requestedQuality = command.RequestedQuality ?? (effectivePolicy == null
            ? ProviderAudioQuality.Any
            : AudioQualityPolicy.RequestedQuality(effectivePolicy.AudioQuality));
        ProviderRoutePlan<IProviderDownloadCapability> plan;
        try
        {
            plan = await router.PlanAsync<IProviderDownloadCapability>(new ProviderRouteRequest(
                ProviderCapabilityKind.Download,
                actor,
                new ProviderExecutionPolicy(
                    new ProviderQualityPolicy(
                        ProviderAudioQuality.Any,
                        requestedQuality == ProviderAudioQuality.Any
                            ? ProviderAudioQuality.HighResolution
                            : requestedQuality,
                        allowTranscode: false),
                    cleanOnly ? ProviderExplicitContentPolicy.CleanOnly : ProviderExplicitContentPolicy.Allow,
                    allowFallback: true,
                    allowSharedAccount: true,
                    allowManagedDownloads: true),
                command.RoutePurpose,
                command.CorrelationId,
                clock.UtcNow.AddMinutes(30),
                priority,
                priority.Select(id => new ProviderRouteProviderState(id, availableQualities: quality,
                    isExplicit: cleanOnly && (recordingRoute || id == command.ProviderId) ? false : null)),
                track,
                command.IdempotencyKey,
                cancellationToken));
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or TimeoutException)
        {
            return ManagedTrackDownloadResult.Failure(
                "managed_download_route_denied",
                "No authorized managed download route is available.");
        }

        logger.LogInformation(
            "Route {Capability} {ProviderId} {AccountScope} {Outcome}",
            ProviderCapabilityKind.Download,
            plan.Decision.SelectedProviderId ?? "none",
            plan.Decision.SelectedProviderAccountId.HasValue ? "account-scoped" : "none",
            "planned");
        if (plan.Candidates.Count == 0)
        {
            LogOutcome(
                sequence: 0,
                stage: "planning",
                providerId: null,
                providerAccountId: null,
                ProviderRouteOutcomeStatus.Stopped,
                "no-authorized-candidate",
                nextProviderId: null);
            // A service paused after recent failures answers again once its pause ends, so the job waits for it.
            if (plan.Decision.Candidates.Any(item => item.ReasonCode == "circuit-open"))
                return ManagedTrackDownloadResult.Retry(
                    "managed_download_provider_paused",
                    "The download service is paused after recent failures. The download will retry.");
            return ManagedTrackDownloadResult.Failure(
                "managed_download_route_unavailable",
                "No authorized managed download route is available.");
        }

        var withheld = 0;
        for (var index = 0; index < plan.Candidates.Count; index++)
        {
            var candidate = plan.Candidates[index];
            var candidateTrack = candidate.TrackId ?? new ProviderExternalResourceId(
                candidate.Provider.Id,
                ProviderResourceKind.Track,
                command.ExternalTrackId);
            var candidateAccountId = candidate.Context.Account?.AccountId;
            var candidateAccountRevision = candidate.Context.Account?.Revision;
            // Nothing is reused or downloaded from a service whose song is not verified clean for this listener.
            if (cleanOnly && recordingRoute &&
                !await IsVerifiedCleanAsync(actor, candidateTrack, command.CorrelationId, cancellationToken))
            {
                withheld++;
                LogOutcome(
                    index,
                    "clean-evidence",
                    candidate.Provider.Id,
                    candidateAccountId,
                    ProviderRouteOutcomeStatus.FallbackAdvanced,
                    "clean-evidence-missing",
                    index + 1 < plan.Candidates.Count ? plan.Candidates[index + 1].Provider.Id : null);
                continue;
            }
            await artifacts.DiscardSupersededWorkspacesAsync(command.OwnerUserId, command.DurableJobId,
                candidate.Provider.Id, cancellationToken,
                new(command.OwnerUserId, command.DurableJobId, candidate.Provider.Id, candidateAccountId, command.IdempotencyKey));
            var prior = await artifacts.ReadBindingAsync(
                command.DurableJobId,
                candidate.Provider.Id,
                cancellationToken);
            if (prior != null)
            {
                if (prior.OwnerUserId == command.OwnerUserId && prior.ProviderAccountId == candidateAccountId &&
                    prior.SourceExternalTrackId == candidateTrack.Value &&
                    prior.SourceAccountRevision is { } priorRevision && candidateAccountRevision is { } nextRevision &&
                    nextRevision != priorRevision)
                {
                    if (nextRevision < priorRevision ||
                        !await artifacts.SupersedeAsync(prior, nextRevision, command.Attempt, clock.UtcNow, cancellationToken))
                        return ManagedTrackDownloadResult.Retry("managed_download_account_changed",
                            "The download account changed. The download will retry with its current settings.");
                    await artifacts.DiscardSupersededWorkspacesAsync(command.OwnerUserId, command.DurableJobId,
                        candidate.Provider.Id, cancellationToken);
                    prior = null;
                }
            }
            if (prior != null)
            {
                if (prior.OwnerUserId != command.OwnerUserId || !CanReusePriorArtifact(
                        prior,
                        candidateAccountId,
                        candidateTrack,
                        candidateAccountRevision,
                        command.RoutePurpose))
                {
                    LogOutcome(
                        index,
                        "existing-artifact",
                        candidate.Provider.Id,
                        candidateAccountId,
                        ProviderRouteOutcomeStatus.Stopped,
                        "artifact-binding-mismatch",
                        nextProviderId: null);
                    return ManagedTrackDownloadResult.Failure(
                        "managed_download_artifact_invalid",
                        "The existing managed artifact belongs to a different provider source.");
                }

                var verified = await artifacts.FindByJobAsync(command.DurableJobId, candidate.Provider.Id, cancellationToken);
                if (verified?.Id != prior.Id)
                    return ManagedTrackDownloadResult.Retry("managed_download_account_changed",
                        "The download source changed. The download will retry.");
                LogOutcome(
                    index,
                    "existing-artifact",
                    candidate.Provider.Id,
                    candidateAccountId,
                    ProviderRouteOutcomeStatus.Succeeded,
                    "verified-artifact-reused",
                    nextProviderId: null);
                if (command.AcceptArtifact != null && !command.AcceptArtifact(verified!)) continue;
                if (jobs != null) await jobs.EnqueueAsync(AudioQualityCheckJobHandler.Request(verified!.Id, command.OwnerUserId), cancellationToken);
                return ManagedTrackDownloadResult.Success(verified);
            }

            var workspace = await artifacts.CreateWorkspaceAsync(new ProviderDownloadWorkspaceRequest(
                command.OwnerUserId,
                command.DurableJobId,
                candidate.Provider.Id,
                candidateAccountId,
                Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        command.IdempotencyKey,
                        Provider = candidate.Provider.Id,
                        Track = candidateTrack.Value,
                        Account = candidateAccountId,
                        Revision = candidateAccountRevision
                    })))), cancellationToken);
            ProviderOutcome<ProviderDownloadedArtifact> outcome;
            try
            {
                var availability = await candidate.Implementation.CheckAvailabilityAsync(
                    candidate.Context,
                    new ProviderDownloadAvailabilityRequest(candidateTrack));
                if (!availability.IsSuccess ||
                    availability.RequireValue().State != ProviderDownloadAvailabilityState.Available)
                {
                    var error = availability.Error ?? new ProviderError(ProviderErrorKind.IncompatibleMedia);
                    var fallback = router.EvaluateFallback(plan, index, error);
                    LogFallback(index, "availability", candidate, fallback);
                    if (fallback.NextCandidate != null)
                        continue;
                    return ManagedTrackDownloadResult.Failure(
                        "managed_download_unavailable",
                        "The track is unavailable from authorized download providers.");
                }

                outcome = await candidate.Implementation.DownloadAsync(
                    candidate.Context,
                    new ProviderDownloadRequest(
                        candidateTrack,
                        command.DurableJobId,
                        workspace.Reference,
                        requestedQuality));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                outcome = ProviderOutcome<ProviderDownloadedArtifact>.Failure(
                    new ProviderError(ProviderErrorKind.TransientFailure));
            }

            if (!outcome.IsSuccess)
            {
                var fallback = router.EvaluateFallback(plan, index, outcome.Error!);
                LogFallback(index, "download", candidate, fallback);
                if (fallback.NextCandidate != null)
                    continue;
                return outcome.Error!.Kind is ProviderErrorKind.TransientFailure or ProviderErrorKind.RateLimited
                    ? ManagedTrackDownloadResult.Retry(
                        "managed_download_temporary_failure",
                        "The managed download temporarily failed.")
                    : ManagedTrackDownloadResult.Failure(
                        "managed_download_failed",
                        "The managed download failed.");
            }

            try
            {
                var artifact = await artifacts.ResolveAsync(
                    workspace.Reference,
                    outcome.RequireValue(),
                    cancellationToken,
                    candidateTrack,
                    candidateAccountRevision);
                LogOutcome(
                    index,
                    "artifact-verification",
                    candidate.Provider.Id,
                    candidateAccountId,
                    ProviderRouteOutcomeStatus.Succeeded,
                    "download-verified",
                    nextProviderId: null);
                if (command.AcceptArtifact != null && !command.AcceptArtifact(artifact)) continue;
                if (jobs != null) await jobs.EnqueueAsync(AudioQualityCheckJobHandler.Request(artifact.Id, command.OwnerUserId), cancellationToken);
                return ManagedTrackDownloadResult.Success(artifact);
            }
            catch (IOException)
            {
                LogOutcome(
                    index,
                    "artifact-verification",
                    candidate.Provider.Id,
                    candidateAccountId,
                    ProviderRouteOutcomeStatus.Stopped,
                    "artifact-io-failed",
                    nextProviderId: null);
                return ManagedTrackDownloadResult.Retry(
                    "managed_download_artifact_io_failed",
                    "The downloaded artifact could not be verified.");
            }
            catch (InvalidOperationException)
            {
                LogOutcome(
                    index,
                    "artifact-verification",
                    candidate.Provider.Id,
                    candidateAccountId,
                    ProviderRouteOutcomeStatus.Stopped,
                    "artifact-invalid",
                    nextProviderId: null);
                return ManagedTrackDownloadResult.Failure(
                    "managed_download_artifact_invalid",
                    "The downloaded artifact failed verification.");
            }
        }

        if (withheld == plan.Candidates.Count)
            return ManagedTrackDownloadResult.Failure("managed_download_clean_required",
                "Only verified clean recordings can be downloaded for this listener.");
        return ManagedTrackDownloadResult.Failure(
            "managed_download_route_exhausted",
            "Authorized download providers were exhausted.");
    }

    // The rating comes from what is stored for that exact service song, or else from the service's own catalog entry,
    // read before anything is fetched. A song the service does not rate counts as not clean.
    private async Task<bool> IsVerifiedCleanAsync(ProviderActorContext actor, ProviderExternalResourceId track,
        string correlationId, CancellationToken cancellationToken)
    {
        var stored = identities == null ? [] : (await identities.GetStoredSongsAsync(actor,
                $"ext-{track.ProviderId}-song-{track.Value}", cancellationToken))
            .Where(song => song.ExternalProvider == track.ProviderId && song.ExternalId == track.Value).ToArray();
        if (stored.Length > 0) return stored.All(Core.Music.CleanRecordingPolicy.IsVerifiedClean);
        try
        {
            var plan = await router.PlanAsync<IProviderMetadataCapability>(new ProviderRouteRequest(
                ProviderCapabilityKind.Metadata,
                actor,
                new ProviderExecutionPolicy(
                    new ProviderQualityPolicy(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, allowTranscode: false),
                    ProviderExplicitContentPolicy.Allow,
                    allowFallback: false,
                    allowSharedAccount: true,
                    allowManagedDownloads: false),
                "clean-download-evidence",
                correlationId,
                clock.UtcNow.AddMinutes(5),
                [track.ProviderId],
                [new ProviderRouteProviderState(track.ProviderId)],
                track,
                cancellationToken: cancellationToken));
            var candidate = plan.Candidates.FirstOrDefault(item => item.Provider.Id == track.ProviderId);
            if (candidate == null) return false;
            var outcome = await candidate.Implementation.GetTrackAsync(candidate.Context, new ProviderTrackLookupRequest(track));
            if (!outcome.IsSuccess || outcome.RequireValue().Id != track) return false;
            var song = outcome.RequireValue();
            return (song.ExplicitContentLyrics ?? song.IsExplicit switch { true => 1, false => 0, null => (int?)null }) is 0 or 3;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("The catalog rating for a {ProviderId} song could not be read; it is not downloaded for a clean-only listener.",
                track.ProviderId);
            return false;
        }
    }

    private static bool CanReusePriorArtifact(
        VerifiedProviderDownloadArtifact prior,
        Guid? candidateAccountId,
        ProviderExternalResourceId candidateTrack,
        long? candidateAccountRevision,
        string routePurpose)
    {
        if (prior.ProviderAccountId != candidateAccountId)
            return false;

        if (prior.SourceExternalTrackId is null)
        {
            return prior.SourceAccountRevision is null &&
                   !routePurpose.Equals("recording-keep", StringComparison.Ordinal);
        }

        return string.Equals(prior.SourceExternalTrackId, candidateTrack.Value, StringComparison.Ordinal) &&
               prior.SourceAccountRevision == candidateAccountRevision;
    }

    private static void ValidateScope(ManagedTrackDownloadCommand command)
    {
        if (command.OwnerUserId == Guid.Empty)
            throw new ArgumentException("An owner user ID is required.", nameof(command));
        if (command.DurableJobId == Guid.Empty)
            throw new ArgumentException("A durable job ID is required.", nameof(command));
        if (command.Attempt < 0)
            throw new ArgumentOutOfRangeException(nameof(command), "Attempt cannot be negative.");
        if (string.IsNullOrWhiteSpace(command.CorrelationId))
            throw new ArgumentException("A correlation ID is required.", nameof(command));
        if (string.IsNullOrWhiteSpace(command.IdempotencyKey))
            throw new ArgumentException("An idempotency key is required.", nameof(command));
        if (string.IsNullOrWhiteSpace(command.RoutePurpose))
            throw new ArgumentException("A route purpose is required.", nameof(command));
    }

    private void LogFallback(
        int sequence,
        string stage,
        ProviderRouteCandidate<IProviderDownloadCapability> candidate,
        ProviderFallbackDecision<IProviderDownloadCapability> fallback) =>
        LogOutcome(
            sequence,
            stage,
            candidate.Provider.Id,
            candidate.Context.Account?.AccountId,
            fallback.Disposition == ProviderFallbackDisposition.Advance
                ? ProviderRouteOutcomeStatus.FallbackAdvanced
                : ProviderRouteOutcomeStatus.Stopped,
            fallback.ReasonCode,
            fallback.NextCandidate?.Provider.Id);

    private void LogOutcome(
        int sequence,
        string stage,
        string? providerId,
        Guid? providerAccountId,
        ProviderRouteOutcomeStatus status,
        string reasonCode,
        string? nextProviderId) =>
        logger.LogInformation(
            "Route {Capability} {ProviderId} {AccountScope} {Outcome} at {Stage} candidate {Sequence}: {ReasonCode}; next {NextProviderId}",
            ProviderCapabilityKind.Download,
            providerId ?? "none",
            providerAccountId.HasValue ? "account-scoped" : "none",
            status,
            stage,
            sequence,
            SafeOperationalText.Sanitize(reasonCode, 100),
            nextProviderId ?? "none");
}
