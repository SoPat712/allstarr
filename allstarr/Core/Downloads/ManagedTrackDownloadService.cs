using allstarr.Providers.Contracts;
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

    /// <summary>The download has not started and should run again at a known moment.</summary>
    public static ManagedTrackDownloadResult Waiting(string code, string message, DateTimeOffset until, bool planned) =>
        new(false, true, code, message) { WaitUntil = until, PlannedWait = planned };

    public DateTimeOffset? WaitUntil { get; init; }
    /// <summary>A planned wait, such as an account's pacing turn, costs the job nothing; a wait for a paused service is counted.</summary>
    public bool PlannedWait { get; init; }

    /// <summary>The job completion for a waiting download, or null when the download is not waiting.</summary>
    public allstarr.Core.Jobs.DurableJobCompletion? WaitCompletion(string code) => WaitUntil is { } until
        ? allstarr.Core.Jobs.DurableJobCompletion.WaitUntil(code, SafeMessage, until, countsDeferral: !PlannedWait)
        : null;
}

public sealed class ManagedTrackDownloadService(
    IProviderRouter router,
    IProviderRegistry providers,
    ProviderDownloadArtifactResolver artifacts,
    IPlatformClock clock,
    ILogger<ManagedTrackDownloadService> logger,
    IEffectiveProviderPolicyResolver? effectivePolicies = null,
    allstarr.Core.Jobs.DurableJobQueue? jobs = null,
    allstarr.Core.Matching.ITrackIdentityService? identities = null,
    IDownloadPacing? pacing = null,
    IProviderDownloadGuards? guards = null,
    allstarr.Core.Health.ProviderRuntimeHealth? health = null)
{
    public const string ProviderPausedCode = "managed_download_provider_paused";
    public const string TemporaryFailureCode = "managed_download_temporary_failure";
    internal const string TemporaryFailureMessage = "The service didn't send the song this time. Allstarr tries again soon.";
    public const string WaitingTurnCode = "managed_download_waiting_turn";
    public const string AccountStoppedCode = "managed_download_account_stopped";
    // A stopped account is looked at again this often, so a download resumes on its own once the account is back.
    internal static readonly TimeSpan StoppedAccountRecheck = TimeSpan.FromHours(1);

    /// <summary>A download that has not started and runs again by itself, with its reason for the listener.</summary>
    public static bool IsWaitCode(string? code) => code is WaitingTurnCode or AccountStoppedCode or ProviderPausedCode or TemporaryFailureCode;

    public async Task<ManagedTrackDownloadResult> ExecuteAsync(
        ManagedTrackDownloadCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ValidateScope(command);
        // Song ids and stored rows may name a service by an older or catalog spelling ("apple-download"); its account,
        // its place in the order and its songs' ratings are kept under the registered name.
        command = command with
        {
            ProviderId = providers.ResolveProviderId(command.ProviderId ?? string.Empty),
            ProviderPriority = command.ProviderPriority?.Select(providers.ResolveProviderId).Distinct(StringComparer.Ordinal).ToArray()
        };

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
            var evidence = stored.Where(song => IsFrom(song, command.ProviderId) && song.ExternalId == command.ExternalTrackId).ToArray();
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

        var requestedQuality = command.RequestedQuality ?? (effectivePolicy == null
            ? ProviderAudioQuality.Any
            : AudioQualityPolicy.RequestedQuality(effectivePolicy.AudioQuality));
        ProviderRoutePlan<IProviderDownloadCapability> plan;
        try
        {
            plan = await router.PlanAsync<IProviderDownloadCapability>(
                RouteRequest(command, actor, track, priority, requestedQuality, cleanOnly, cancellationToken));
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
        if (plan.Candidates.Count == 0) return NoCandidate(plan);

        var run = new DownloadRun(command, actor, cleanOnly, recordingRoute, requestedQuality, plan, cancellationToken);
        for (var index = 0; index < plan.Candidates.Count; index++)
        {
            var candidate = plan.Candidates[index];
            var source = new DownloadSource(index, candidate, candidate.TrackId ?? new ProviderExternalResourceId(
                candidate.Provider.Id, ProviderResourceKind.Track, command.ExternalTrackId));
            if (await TrySourceAsync(run, source) is { } result) return result;
        }

        if (run.Withheld == plan.Candidates.Count)
            return ManagedTrackDownloadResult.Failure("managed_download_clean_required",
                "Only verified clean recordings can be downloaded for this listener.");
        if (run.StoppedReason != null)
            return ManagedTrackDownloadResult.Waiting(AccountStoppedCode, run.StoppedReason, clock.UtcNow.Add(StoppedAccountRecheck), planned: false);
        return ManagedTrackDownloadResult.Failure(
            "managed_download_route_exhausted",
            "Authorized download providers were exhausted.");
    }

    private ProviderRouteRequest RouteRequest(ManagedTrackDownloadCommand command, ProviderActorContext actor, ProviderExternalResourceId track,
        IReadOnlyList<string> priority, ProviderAudioQuality requestedQuality, bool cleanOnly, CancellationToken cancellationToken)
    {
        var quality = Enum.GetValues<ProviderAudioQuality>();
        return new(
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
                isExplicit: cleanOnly && (command.ProviderId == "allstarr" || id == command.ProviderId) ? false : null)),
            track,
            command.IdempotencyKey,
            cancellationToken);
    }

    private ManagedTrackDownloadResult NoCandidate(ProviderRoutePlan<IProviderDownloadCapability> plan)
    {
        LogOutcome(
            sequence: 0,
            stage: "planning",
            providerId: null,
            providerAccountId: null,
            ProviderRouteOutcomeStatus.Stopped,
            "no-authorized-candidate",
            nextProviderId: null);
        // A service paused after recent failures answers again once its pause ends, so the job waits for it. The wait
        // spends the job's waiting budget, not its attempts, so a long outage never marks a song as unavailable.
        var paused = plan.Decision.Candidates.Where(item => item.ReasonCode == "circuit-open").ToArray();
        if (paused.Length > 0)
            return ManagedTrackDownloadResult.Waiting(ProviderPausedCode,
                "The download service is paused after recent failures. The download will retry.",
                paused.Select(item => ReopensAt(item.ProviderId, item.ProviderAccountId, null)).Min(), planned: false);
        return ManagedTrackDownloadResult.Failure(
            "managed_download_route_unavailable",
            "No authorized managed download route is available.");
    }

    private sealed record DownloadRun(ManagedTrackDownloadCommand Command, ProviderActorContext Actor, bool CleanOnly, bool RecordingRoute,
        ProviderAudioQuality RequestedQuality, ProviderRoutePlan<IProviderDownloadCapability> Plan, CancellationToken Token)
    {
        /// <summary>Services passed over because their song isn't verified clean.</summary>
        public int Withheld { get; set; }
        /// <summary>Why the last account whose downloads are stopped was passed over.</summary>
        public string? StoppedReason { get; set; }

        public string? ProviderAfter(DownloadSource source) =>
            source.Index + 1 < Plan.Candidates.Count ? Plan.Candidates[source.Index + 1].Provider.Id : null;
    }

    private sealed record DownloadSource(int Index, ProviderRouteCandidate<IProviderDownloadCapability> Candidate, ProviderExternalResourceId Track)
    {
        public string ProviderId => Candidate.Provider.Id;
        public Guid? AccountId => Candidate.Context.Account?.AccountId;
        public long? AccountRevision => Candidate.Context.Account?.Revision;
    }

    // Each step of a source answers with the download's result, or null when the next source is to be tried.
    private async Task<ManagedTrackDownloadResult?> TrySourceAsync(DownloadRun run, DownloadSource source)
    {
        // Nothing is reused or downloaded from a service whose song is not verified clean for this listener.
        if (run.CleanOnly && run.RecordingRoute &&
            !await IsVerifiedCleanAsync(run.Actor, source.Track, run.Command.CorrelationId, run.Token))
        {
            run.Withheld++;
            LogOutcome(source, "clean-evidence", ProviderRouteOutcomeStatus.FallbackAdvanced, "clean-evidence-missing", run.ProviderAfter(source));
            return null;
        }
        if (guards != null && await guards.FindAsync(source.ProviderId, source.AccountId, source.AccountRevision,
                run.Token) is { } stopped)
        {
            run.StoppedReason = stopped.Reason;
            LogOutcome(source, "account-guard", ProviderRouteOutcomeStatus.FallbackAdvanced, "downloads-stopped", run.ProviderAfter(source));
            return null;
        }
        await artifacts.DiscardSupersededWorkspacesAsync(run.Command.OwnerUserId, run.Command.DurableJobId,
            source.ProviderId, run.Token,
            new(run.Command.OwnerUserId, run.Command.DurableJobId, source.ProviderId, source.AccountId, run.Command.IdempotencyKey));
        var prior = await artifacts.ReadBindingAsync(
            run.Command.DurableJobId,
            source.ProviderId,
            run.Token);
        if (prior != null && prior.OwnerUserId == run.Command.OwnerUserId && prior.ProviderAccountId == source.AccountId &&
            prior.SourceExternalTrackId == source.Track.Value &&
            prior.SourceAccountRevision is { } priorRevision && source.AccountRevision is { } nextRevision &&
            nextRevision != priorRevision)
        {
            if (nextRevision < priorRevision ||
                !await artifacts.SupersedeAsync(prior, nextRevision, run.Command.Attempt, clock.UtcNow, run.Token))
                return ManagedTrackDownloadResult.Retry("managed_download_account_changed",
                    "The download account changed. The download will retry with its current settings.");
            await artifacts.DiscardSupersededWorkspacesAsync(run.Command.OwnerUserId, run.Command.DurableJobId,
                source.ProviderId, run.Token);
            prior = null;
        }
        return prior != null ? await ReusePriorAsync(run, source, prior) : await DownloadFromAsync(run, source);
    }

    private async Task<ManagedTrackDownloadResult?> ReusePriorAsync(DownloadRun run, DownloadSource source, VerifiedProviderDownloadArtifact prior)
    {
        if (prior.OwnerUserId != run.Command.OwnerUserId || !CanReusePriorArtifact(
                prior,
                source.AccountId,
                source.Track,
                source.AccountRevision,
                run.Command.RoutePurpose))
        {
            LogOutcome(source, "existing-artifact", ProviderRouteOutcomeStatus.Stopped, "artifact-binding-mismatch");
            return ManagedTrackDownloadResult.Failure(
                "managed_download_artifact_invalid",
                "The existing managed artifact belongs to a different provider source.");
        }

        var verified = await artifacts.FindByJobAsync(run.Command.DurableJobId, source.ProviderId, run.Token);
        if (verified?.Id != prior.Id)
            return ManagedTrackDownloadResult.Retry("managed_download_account_changed",
                "The download source changed. The download will retry.");
        LogOutcome(source, "existing-artifact", ProviderRouteOutcomeStatus.Succeeded, "verified-artifact-reused");
        if (run.Command.AcceptArtifact != null && !run.Command.AcceptArtifact(verified!)) return null;
        if (jobs != null) await jobs.EnqueueAsync(AudioQualityCheckJobHandler.Request(verified!.Id, run.Command.OwnerUserId), run.Token);
        return ManagedTrackDownloadResult.Success(verified);
    }

    private async Task<ManagedTrackDownloadResult?> DownloadFromAsync(DownloadRun run, DownloadSource source)
    {
        var workspace = await artifacts.CreateWorkspaceAsync(new ProviderDownloadWorkspaceRequest(
            run.Command.OwnerUserId,
            run.Command.DurableJobId,
            source.ProviderId,
            source.AccountId,
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
                {
                    run.Command.IdempotencyKey,
                    Provider = source.ProviderId,
                    Track = source.Track.Value,
                    Account = source.AccountId,
                    Revision = source.AccountRevision
                })))), run.Token);
        ProviderOutcome<ProviderDownloadedArtifact> outcome;
        DownloadPacingTicket? ticket = null;
        try
        {
            var availability = await source.Candidate.Implementation.CheckAvailabilityAsync(
                source.Candidate.Context,
                new ProviderDownloadAvailabilityRequest(source.Track));
            if (!availability.IsSuccess ||
                availability.RequireValue().State != ProviderDownloadAvailabilityState.Available)
            {
                var error = availability.Error ?? new ProviderError(ProviderErrorKind.IncompatibleMedia);
                var fallback = router.EvaluateFallback(run.Plan, source.Index, error);
                LogFallback(source, "availability", fallback);
                if (fallback.NextCandidate != null)
                    return null;
                // A service that could not be asked has not said the song is missing.
                if (Outage(error))
                    return ManagedTrackDownloadResult.Waiting(TemporaryFailureCode, TemporaryFailureMessage,
                        ReopensAt(source.ProviderId, source.AccountId, error.RetryAfter), planned: false);
                return ManagedTrackDownloadResult.Failure(
                    "managed_download_unavailable",
                    "This source can't download the song.");
            }

            // Only downloads that are kept or added reach this service, never playback, so each start takes a
            // turn on its account. The turn is taken just before the service is asked for the file.
            if (pacing != null)
            {
                ticket = await pacing.ClaimAsync(source.ProviderId, source.AccountId, run.Command.DurableJobId, run.Token);
                if (!ticket.Admitted)
                {
                    LogOutcome(source, "pacing", ProviderRouteOutcomeStatus.Stopped, "waiting-turn");
                    return ManagedTrackDownloadResult.Waiting(WaitingTurnCode,
                        $"Waiting its turn on {source.Candidate.Provider.DisplayName}.", ticket.WaitUntil!.Value, planned: true);
                }
            }
            outcome = await source.Candidate.Implementation.DownloadAsync(
                source.Candidate.Context,
                new ProviderDownloadRequest(
                    source.Track,
                    run.Command.DurableJobId,
                    workspace.Reference,
                    run.RequestedQuality));
        }
        catch (OperationCanceledException) when (run.Token.IsCancellationRequested)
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
            // A service that refused before sending anything did not spend the account's turn.
            if (ticket != null && pacing != null && NothingFetched(outcome.Error!))
                await pacing.ReleaseAsync(ticket, CancellationToken.None);
            if (outcome.Error!.IsAccountDowngrade)
            {
                run.StoppedReason = await StopAccountAsync(source.Candidate, outcome.Error.SafeMessage, run.Token);
                LogOutcome(source, "account-guard", ProviderRouteOutcomeStatus.FallbackAdvanced, outcome.Error.Code, run.ProviderAfter(source));
                return null;
            }
            var fallback = router.EvaluateFallback(run.Plan, source.Index, outcome.Error!);
            LogFallback(source, "download", fallback);
            if (fallback.NextCandidate != null)
                return null;
            return Outage(outcome.Error!)
                ? ManagedTrackDownloadResult.Waiting(TemporaryFailureCode, TemporaryFailureMessage,
                    ReopensAt(source.ProviderId, source.AccountId, outcome.Error!.RetryAfter), planned: false)
                : ManagedTrackDownloadResult.Failure(
                    "managed_download_failed",
                    "The managed download failed.");
        }

        return await VerifyDownloadAsync(run, source, workspace, outcome);
    }

    private async Task<ManagedTrackDownloadResult?> VerifyDownloadAsync(DownloadRun run, DownloadSource source,
        ProviderDownloadWorkspace workspace, ProviderOutcome<ProviderDownloadedArtifact> outcome)
    {
        try
        {
            var artifact = await artifacts.ResolveAsync(
                workspace.Reference,
                outcome.RequireValue(),
                run.Token,
                source.Track,
                source.AccountRevision);
            // A service that hands over a lossy file where it promised lossless audio has dropped the account to
            // a lower plan, whatever it reports; the file is not used and the account's downloads stop.
            if (Lossless(outcome.RequireValue().Media.Codec) && Lossy(artifact.Codec))
            {
                run.StoppedReason = await StopAccountAsync(source.Candidate,
                    "The service sent a lossy file where it promised lossless audio; its subscription may have changed.", run.Token);
                LogOutcome(source, "account-guard", ProviderRouteOutcomeStatus.FallbackAdvanced, "lossy-instead-of-lossless", run.ProviderAfter(source));
                return null;
            }
            LogOutcome(source, "artifact-verification", ProviderRouteOutcomeStatus.Succeeded, "download-verified");
            if (run.Command.AcceptArtifact != null && !run.Command.AcceptArtifact(artifact)) return null;
            if (jobs != null) await jobs.EnqueueAsync(AudioQualityCheckJobHandler.Request(artifact.Id, run.Command.OwnerUserId), run.Token);
            return ManagedTrackDownloadResult.Success(artifact);
        }
        catch (IOException)
        {
            LogOutcome(source, "artifact-verification", ProviderRouteOutcomeStatus.Stopped, "artifact-io-failed");
            return ManagedTrackDownloadResult.Retry(
                "managed_download_artifact_io_failed",
                "The downloaded artifact could not be verified.");
        }
        catch (InvalidOperationException)
        {
            LogOutcome(source, "artifact-verification", ProviderRouteOutcomeStatus.Stopped, "artifact-invalid");
            return ManagedTrackDownloadResult.Failure(
                "managed_download_artifact_invalid",
                "The downloaded artifact failed verification.");
        }
    }

    private bool IsFrom(allstarr.Models.Domain.Song song, string providerId) =>
        song.ExternalProvider is { } stored && providers.ResolveProviderId(stored) == providerId;

    // The rating comes from what is stored for that exact service song, or else from the service's own catalog entry,
    // read before anything is fetched. A song the service does not rate counts as not clean.
    private async Task<bool> IsVerifiedCleanAsync(ProviderActorContext actor, ProviderExternalResourceId track,
        string correlationId, CancellationToken cancellationToken)
    {
        var stored = identities == null ? [] : (await identities.GetStoredSongsAsync(actor,
                $"ext-{track.ProviderId}-song-{track.Value}", cancellationToken))
            .Where(song => IsFrom(song, track.ProviderId) && song.ExternalId == track.Value).ToArray();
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

    private async Task<string> StopAccountAsync(ProviderRouteCandidate<IProviderDownloadCapability> candidate, string why,
        CancellationToken cancellationToken)
    {
        var reason = $"Downloads from {candidate.Provider.DisplayName} are stopped: {why} Sign in again, or choose Resume under Settings, Library.";
        if (guards == null) return reason;
        logger.LogWarning("Downloads from {ProviderId} are stopped because the account now delivers less than it is set to",
            candidate.Provider.Id);
        return (await guards.StopAsync(candidate.Provider.Id, candidate.Context.Account?.AccountId, candidate.Context.Account?.Revision,
            reason, cancellationToken)).Reason;
    }

    private static bool Lossless(string? codec) => codec?.ToLowerInvariant() is "flac" or "alac" or "wav" or "aiff" ||
        codec?.StartsWith("pcm_", StringComparison.OrdinalIgnoreCase) == true;

    private static bool Lossy(string? codec) => codec?.ToLowerInvariant() is "mp3" or "aac" or "opus" or "vorbis";

    private static bool Outage(ProviderError error) => !error.IsTrackScoped &&
        error.Kind is ProviderErrorKind.TransientFailure or ProviderErrorKind.RateLimited;

    // A download waiting for a failing service tries again once the service's pause ends, or after the service's own
    // wait, and never sooner than a minute.
    private DateTimeOffset ReopensAt(string providerId, Guid? accountId, TimeSpan? retryAfter)
    {
        var now = clock.UtcNow;
        var at = now + (retryAfter is { } wait && wait > OutageRetry ? wait : OutageRetry);
        var key = accountId is { } account
            ? allstarr.Core.Providers.ProviderRuntimeStatusKey.CreateManaged(providerId, ProviderCapabilityKind.Download.ToString(), account)
            : allstarr.Core.Providers.ProviderRuntimeStatusKey.CreateAccountFree(providerId, ProviderCapabilityKind.Download.ToString());
        return health?.GetForDisplay(key)?.RetryAfter is { } reopens && reopens > at ? reopens : at;
    }

    private static readonly TimeSpan OutageRetry = TimeSpan.FromMinutes(1);

    private static bool NothingFetched(ProviderError error) => error.Kind is ProviderErrorKind.NotFound or
        ProviderErrorKind.NotSupported or ProviderErrorKind.CapabilityUnavailable or ProviderErrorKind.AccountNeedsConfiguration or
        ProviderErrorKind.AccountNeedsReauthentication or ProviderErrorKind.Unauthorized or ProviderErrorKind.Forbidden or
        ProviderErrorKind.Canceled;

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

    private void LogFallback(DownloadSource source, string stage, ProviderFallbackDecision<IProviderDownloadCapability> fallback) =>
        LogOutcome(
            source,
            stage,
            fallback.Disposition == ProviderFallbackDisposition.Advance
                ? ProviderRouteOutcomeStatus.FallbackAdvanced
                : ProviderRouteOutcomeStatus.Stopped,
            fallback.ReasonCode,
            fallback.NextCandidate?.Provider.Id);

    private void LogOutcome(DownloadSource source, string stage, ProviderRouteOutcomeStatus status, string reasonCode, string? nextProviderId = null) =>
        LogOutcome(source.Index, stage, source.ProviderId, source.AccountId, status, reasonCode, nextProviderId);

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
