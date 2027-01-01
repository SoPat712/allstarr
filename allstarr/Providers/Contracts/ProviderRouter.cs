using allstarr.Core.Providers.Lyrics;
using allstarr.Core.Health;
using allstarr.Core.Matching;
using allstarr.Core.Playback;
using allstarr.Core.Storage;
using allstarr.Core.Settings;

namespace allstarr.Providers.Contracts;

public interface IProviderRouter
{
    Task<ProviderRoutePlan<TCapability>> PlanAsync<TCapability>(ProviderRouteRequest request)
        where TCapability : class, IProviderCapability;

    ProviderFallbackDecision<TCapability> EvaluateFallback<TCapability>(
        ProviderRoutePlan<TCapability> plan,
        int failedCandidateIndex,
        ProviderError error)
        where TCapability : class, IProviderCapability;
}

public sealed class ProviderRouter(
    IProviderRegistry registry,
    IProviderRouteAccountResolver accounts,
    IProviderRouteHealthSource health,
    IProviderRouteSidecarSource sidecars,
    ITrackIdentityService identities,
    IProviderOutcomeObserver? observer = null,
    IEffectiveProviderPolicyResolver? effectivePolicies = null) : IProviderRouter, IHouseholdLyricsRoutePlanner
{
    private readonly IProviderRegistry registry = registry;
    private readonly IProviderRouteAccountResolver accounts = accounts;
    private readonly IProviderRouteHealthSource health = health;
    private readonly IProviderRouteSidecarSource sidecars = sidecars;
    private readonly ITrackIdentityService identities = identities;
    private readonly IProviderOutcomeObserver? observer = observer;

    private static readonly IReadOnlySet<ProviderErrorKind> AllowedFallbackFailures =
        new HashSet<ProviderErrorKind>
        {
            ProviderErrorKind.NotFound,
            ProviderErrorKind.NotSupported,
            ProviderErrorKind.CapabilityUnavailable,
            ProviderErrorKind.RateLimited,
            ProviderErrorKind.IncompatibleMedia,
            ProviderErrorKind.TransientFailure
        };

    public Task<ProviderRoutePlan<TCapability>> PlanAsync<TCapability>(ProviderRouteRequest request)
        where TCapability : class, IProviderCapability => PlanCoreAsync<TCapability>(request, false);

    Task<ProviderRoutePlan<IProviderLyricsCapability>> IHouseholdLyricsRoutePlanner.PlanHouseholdLyricsAsync(ProviderRouteRequest request)
    {
        if (request.Capability != ProviderCapabilityKind.Lyrics || request.Purpose != ProviderRoutePurpose.Automatic ||
            request.ProviderStates.Count == 0 || request.ProviderStates.Values.Any(state =>
                state.AllowedAccountScopes is not { Count: 1 } scopes || scopes[0] != ProviderAccountScope.Shared))
            throw new ArgumentException("Household lyrics require an automatic shared-only route.", nameof(request));
        return PlanCoreAsync<IProviderLyricsCapability>(request, true);
    }

    private async Task<ProviderRoutePlan<TCapability>> PlanCoreAsync<TCapability>(ProviderRouteRequest request, bool householdLyrics)
        where TCapability : class, IProviderCapability
    {
        ArgumentNullException.ThrowIfNull(request);
        request = ResolveAliases(request);
        RequireTypedContract<TCapability>(request.Capability);
        request.CancellationToken.ThrowIfCancellationRequested();
        if (request.Deadline <= DateTimeOffset.UtcNow)
        {
            throw new TimeoutException("The provider route deadline has expired.");
        }

        var usePolicy = effectivePolicies == null ? null : !householdLyrics && request.Actor.EffectiveUserId is { } userId
            ? await effectivePolicies.ResolveForUserAsync(userId, request.CancellationToken)
            : await effectivePolicies.ResolveAsync(request.CancellationToken);
        return await new Planner<TCapability>(this, request, usePolicy).PlanAsync();
    }

    /// <summary>
    /// Whether a song may play from its id at another source of the same service. A link somebody set by hand holds; an
    /// automatic one to another recording doesn't count, since two sources often index one song as two recordings.
    /// </summary>
    private async Task<bool> MayStandInAsync(ProviderExecutionContext context, ProviderExternalResourceId track, Guid? recording,
        CancellationToken cancellationToken)
    {
        TrackIdentityResolution? link;
        try { link = await identities.ResolveAsync(context, track, cancellationToken); }
        // More than one accepted link: nothing says which song the id is.
        catch (InvalidOperationException) { return false; }
        if (link == null) return true;
        if (link.VerificationMethod is ManualTrackAuthorityPolicy.ReleasedProviderVerificationMethod or
            ManualTrackAuthorityPolicy.ReplacedProviderVerificationMethod) return false;
        return link.Verification != ProviderIdentityVerification.Pinned || link.CanonicalRecordingId == recording;
    }

    public ProviderFallbackDecision<TCapability> EvaluateFallback<TCapability>(
        ProviderRoutePlan<TCapability> plan,
        int failedCandidateIndex,
        ProviderError error)
        where TCapability : class, IProviderCapability
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(error);
        if (failedCandidateIndex < 0 || failedCandidateIndex >= plan.Candidates.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(failedCandidateIndex));
        }

        if (!plan.Request.Policy.AllowFallback)
        {
            return new ProviderFallbackDecision<TCapability>(
                ProviderFallbackDisposition.StopPolicy,
                "fallback-policy-denied",
                null);
        }

        // A song one source can't stream says nothing about the next source that has it: its account, or a lasting
        // failure of its own, moves the play on.
        var streamAccountFailure = plan.Request.Capability == ProviderCapabilityKind.Streaming && error.Kind is
            ProviderErrorKind.Unauthorized or ProviderErrorKind.Forbidden or
            ProviderErrorKind.AccountNeedsConfiguration or ProviderErrorKind.AccountNeedsReauthentication or
            ProviderErrorKind.PermanentFailure;
        if (error.Code == "local-capacity-unavailable" ||
            !error.IsTrackScoped && !streamAccountFailure && !AllowedFallbackFailures.Contains(error.Kind))
        {
            return new ProviderFallbackDecision<TCapability>(
                ProviderFallbackDisposition.StopFailure,
                $"failure-{error.Code}",
                null);
        }

        var nextIndex = failedCandidateIndex + 1;
        if (nextIndex >= plan.Candidates.Count)
        {
            return new ProviderFallbackDecision<TCapability>(
                ProviderFallbackDisposition.Exhausted,
                "fallback-exhausted",
                null);
        }

        return new ProviderFallbackDecision<TCapability>(
            ProviderFallbackDisposition.Advance,
            $"fallback-{error.Code}",
            plan.Candidates[nextIndex]);
    }

    private ProviderRouteRequest ResolveAliases(ProviderRouteRequest request)
    {
        string Resolve(string value) => registry.ResolveProviderId(value);
        if (!request.ProviderPriority.Concat(request.Policy.AllowedProviderIds).Concat(request.ProviderStates.Keys)
                .Concat(request.SourceTrackId == null ? [] : [request.SourceTrackId.ProviderId]).Any(value => Resolve(value) != value))
            return request;
        var policy = request.Policy;
        return new(request.Capability, request.Actor,
            new(policy.Quality, policy.ExplicitContent, policy.AllowFallback, policy.AllowSharedAccount,
                policy.AllowManagedDownloads, policy.AllowedProviderIds.Select(Resolve).Distinct(StringComparer.Ordinal)),
            request.OperationId, request.CorrelationId, request.Deadline,
            request.ProviderPriority.Select(Resolve).Distinct(StringComparer.Ordinal),
            request.ProviderStates.Values.Select(state => new ProviderRouteProviderState(Resolve(state.ProviderId),
                state.CapabilityEnabled, state.RequestedAccountId, state.ExpectedAccountRevision, state.AvailableQualities,
                state.TrackCatalog, state.IsExplicit, state.RateLimitBudgetAvailable, state.StorageCapacityAvailable,
                state.ProviderTermsAllowed, state.AllowedAccountScopes)),
            request.SourceTrackId is { } source ? new(Resolve(source.ProviderId), source.ResourceKind, source.Value) : null,
            request.IdempotencyKey, request.CancellationToken, request.Purpose)
        { CacheOnly = request.CacheOnly, AccountOnly = request.AccountOnly, Batch = request.Batch };
    }

    private async Task<ProviderExecutionContext?> CreateSourceContextAsync(ProviderRouteRequest request)
    {
        var source = request.SourceTrackId!;
        var state = request.ProviderStates.GetValueOrDefault(source.ProviderId) ??
                    new ProviderRouteProviderState(source.ProviderId);
        ProviderRouteAccountResolution? resolution;
        try
        {
            resolution = await accounts.ResolveAsync(
                new ProviderRouteAccountRequest(
                    request.Actor,
                    source.ProviderId,
                    request.Capability,
                    state.RequestedAccountId,
                    AllowedScopes: state.AllowedAccountScopes,
                    AllowSharedAccount: request.Policy.AllowSharedAccount,
                    EvenSignedOut: true),
                request.CancellationToken);
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }

        if (resolution != null &&
            (!resolution.Account.Enabled ||
             resolution.Account.Revision != resolution.CurrentRevision ||
             state.ExpectedAccountRevision.HasValue &&
             state.ExpectedAccountRevision != resolution.CurrentRevision ||
             state.AllowedAccountScopes != null && !state.AllowedAccountScopes.Contains(resolution.Account.Scope)))
        {
            return null;
        }

        try
        {
            return CreateContext(request, source.ProviderId, resolution?.Account);
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static ProviderExecutionContext CreateContext(
        ProviderRouteRequest request,
        string providerId,
        ProviderAccountContext? account) => new(
        request.Actor,
        providerId,
        account,
        request.Policy,
        request.OperationId,
        request.CorrelationId,
        request.Deadline,
        request.CancellationToken,
        request.IdempotencyKey);

    private static bool HasPolicyQuality(
        IReadOnlyList<ProviderAudioQuality> available,
        ProviderQualityPolicy policy) =>
        available.Any(item => item >= policy.Minimum && item <= policy.Maximum);

    private static int Priority(ProviderRouteRequest request, string providerId)
    {
        for (var index = 0; index < request.ProviderPriority.Count; index++)
        {
            if (request.ProviderPriority[index].Equals(providerId, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return int.MaxValue;
    }

    private static int ExplicitPriority(ProviderRouteRequest request, string providerId)
    {
        if (request.Policy.ExplicitContent != ProviderExplicitContentPolicy.PreferClean) return 0;
        var state = request.ProviderStates.GetValueOrDefault(providerId);
        return state?.IsExplicit switch { false => 0, null => 1, true => 2 };
    }

    private static void RequireTypedContract<TCapability>(ProviderCapabilityKind capability)
        where TCapability : class, IProviderCapability
    {
        if (typeof(TCapability) != ProviderRegistrationValidator.CapabilityInterfaces[capability])
        {
            throw new ArgumentException(
                $"Capability '{capability}' must be planned through '{ProviderRegistrationValidator.CapabilityInterfaces[capability].Name}'.");
        }
    }

    /// <summary>Asks each source with the capability, in order, whether it may serve one request, and notes why not.</summary>
    private sealed class Planner<TCapability>(ProviderRouter router, ProviderRouteRequest request, EffectiveProviderPolicySnapshot? usePolicy)
        where TCapability : class, IProviderCapability
    {
        private readonly bool cacheOnly = request.AccountOnly ||
            request.CacheOnly && request.Capability is ProviderCapabilityKind.Streaming or ProviderCapabilityKind.Lyrics;
        // One for each source, in the order they are asked.
        private readonly List<ProviderRouteCandidateDecision> decisions = [];
        private readonly List<(int Position, ProviderRouteCandidate<TCapability> Candidate)> candidates = [];
        private readonly HashSet<string> degradedProviders = new(StringComparer.Ordinal);
        // Streaming sources that know no link for the song but read the same service's catalogue as a source that does:
        // the song's own id there proves it (ServiceCatalog), so they are filled in once the linked ids are known.
        private readonly List<(int Position, ProviderRouteCandidate<TCapability> Candidate)> sameService = [];
        private bool sourceManual;
        private ProviderExecutionContext? sourceContext;
        // The recording the requested song belongs to, once a link has named it.
        private Guid? sourceRecording;

        public async Task<ProviderRoutePlan<TCapability>> PlanAsync()
        {
            if (request.SourceTrackId is { ProviderId: "allstarr" } own && Guid.TryParse(own.Value, out var recording))
                sourceRecording = recording;
            sourceManual = request.SourceTrackId is { ProviderId: not "allstarr" } source &&
                router.registry.TryGet(source.ProviderId, out var sourceDescriptor) && UseMode(sourceDescriptor!) != ProviderUseMode.Automatic;
            var providers = router.registry
                .FindByCapability(request.Capability, includeNonOperational: true)
                .OrderBy(provider => ExplicitPriority(request, provider.Id))
                .ThenBy(provider => Priority(request, provider.Id))
                .ThenBy(provider => provider.Id == "monochrome")
                .ThenBy(provider => provider.Id, StringComparer.Ordinal)
                .ToArray();
            for (var position = 0; position < providers.Length; position++)
            {
                request.CancellationToken.ThrowIfCancellationRequested();
                decisions.Add(await DecideAsync(providers[position], position));
            }
            if (sameService.Count > 0) await AddSameServiceAsync();

            var ordered = candidates.OrderBy(item => degradedProviders.Contains(item.Candidate.Provider.Id)).ThenBy(item => item.Position)
                .Select(item => item.Candidate).ToList();
            var selected = ordered.FirstOrDefault();
            return new ProviderRoutePlan<TCapability>(request, ordered.AsReadOnly(), new ProviderRouteDecisionRecord(
                request.CorrelationId,
                request.Capability,
                selected?.Provider.Id,
                selected?.Context.Account?.AccountId,
                decisions.Select(item => item.Status == ProviderRouteDecisionStatus.Accepted
                    ? item with { ReasonCode = item.ProviderId == selected?.Provider.Id ? "selected" : "eligible-fallback" }
                    : item).ToList().AsReadOnly()));
        }

        private ProviderUseMode UseMode(ProviderDescriptor provider) =>
            usePolicy?.GetProviderMode(provider.Id) ?? ProviderUsePolicy.DefaultMode(provider);

        private async Task<ProviderRouteCandidateDecision> DecideAsync(ProviderDescriptor provider, int position)
        {
            var priority = Priority(request, provider.Id);
            var descriptor = provider.Capabilities.Single(item => item.Capability == request.Capability);
            var state = request.ProviderStates.GetValueOrDefault(provider.Id) ?? new ProviderRouteProviderState(provider.Id);
            ProviderAccountContext? account = null;
            ProviderRouteCandidateDecision Reject(string reason) =>
                new(provider.Id, account?.AccountId, ProviderRouteDecisionStatus.Rejected, reason, priority);

            if (PolicyRejection(provider, descriptor, state) is { } denied) return Reject(denied);
            if (!descriptor.HasUsableImplementation ||
                !router.registry.TryGetCapability<TCapability>(provider.Id, request.Capability, out var implementation))
                return Reject("capability-unavailable");

            (account, var accountRejection) = await ResolveAccountAsync(provider, descriptor, state);
            if (accountRejection != null) return Reject(accountRejection);
            if ((HealthRejection(provider, descriptor, account) ?? MediaRejection(state)) is { } unfit) return Reject(unfit);

            ProviderExecutionContext context;
            try
            {
                context = CreateContext(request, provider.Id, account);
            }
            catch (UnauthorizedAccessException)
            {
                return Reject("execution-policy-denied");
            }

            var candidate = new ProviderRouteCandidate<TCapability>(priority, provider, descriptor,
                router.observer == null ? implementation! : ObservedProviderCapabilities.Wrap(implementation!, router.observer), context, null);
            if (request.SourceTrackId != null)
            {
                var (track, trackRejection, unlinked) = await ResolveTrackAsync(provider, state, context);
                if (trackRejection != null)
                {
                    if (unlinked && request.Capability == ProviderCapabilityKind.Streaming) sameService.Add((position, candidate));
                    return Reject(trackRejection);
                }
                candidate = candidate with { TrackId = track };
            }
            candidates.Add((position, candidate));
            return new(provider.Id, account?.AccountId, ProviderRouteDecisionStatus.Accepted, "eligible-fallback", priority);
        }

        private string? PolicyRejection(ProviderDescriptor provider, ProviderCapabilityDescriptor descriptor, ProviderRouteProviderState state)
        {
            if (!request.Policy.AllowsProvider(provider.Id)) return "provider-not-allowed";
            var useMode = UseMode(provider);
            if (useMode == ProviderUseMode.Off) return "provider-disabled";
            var exactSource = request.SourceTrackId?.ProviderId == provider.Id;
            if (sourceManual && !exactSource || useMode == ProviderUseMode.ManualOnly &&
                !exactSource && (request.Purpose != ProviderRoutePurpose.ManualSelection || request.SourceTrackId != null))
                return "manual-selection-required";
            if (request.Actor.Kind == ProviderActorKind.PublicRead &&
                (!(request.Capability == ProviderCapabilityKind.Metadata && descriptor.AccountRequirement == ProviderAccountRequirement.None ||
                   descriptor.SupportsPublicRead) ||
                 state.RequestedAccountId.HasValue || state.ExpectedAccountRevision.HasValue))
                return "public-read-not-allowed";
            if (!state.CapabilityEnabled) return "capability-disabled";
            if (!state.ProviderTermsAllowed) return "provider-terms-denied";
            if (!cacheOnly && !state.RateLimitBudgetAvailable) return "rate-limit-budget-exhausted";
            if (request.Policy.ExplicitContent == ProviderExplicitContentPolicy.CleanOnly && state.IsExplicit != false)
                return state.IsExplicit == true ? "explicit-content-denied" : "explicit-state-unknown";
            return null;
        }

        private async Task<(ProviderAccountContext? Account, string? Rejection)> ResolveAccountAsync(
            ProviderDescriptor provider, ProviderCapabilityDescriptor descriptor, ProviderRouteProviderState state)
        {
            ProviderRouteAccountResolution? resolved = null;
            try
            {
                if (request.Actor.Kind != ProviderActorKind.PublicRead && descriptor.AccountRequirement != ProviderAccountRequirement.None)
                {
                    var accountRequest = new ProviderRouteAccountRequest(
                        request.Actor,
                        provider.Id,
                        request.Capability,
                        state.RequestedAccountId,
                        state.AllowedAccountScopes == null ? descriptor.AllowedAccountScopes :
                            descriptor.AllowedAccountScopes.Intersect(state.AllowedAccountScopes).ToArray(),
                        request.Policy.AllowSharedAccount,
                        EvenSignedOut: cacheOnly);
                    resolved = await (request.Batch?.AccountAsync(accountRequest, () => router.accounts.ResolveAsync(accountRequest, request.CancellationToken)) ??
                        router.accounts.ResolveAsync(accountRequest, request.CancellationToken));
                }
            }
            catch (ProviderAccountAudienceDeniedException)
            {
                if (descriptor.AccountRequirement == ProviderAccountRequirement.Required || state.RequestedAccountId.HasValue)
                    return (null, "account-personal-to-another-listener");
            }
            catch (UnauthorizedAccessException)
            {
                return (null, "account-not-authorized");
            }

            if (resolved == null)
                return (null, descriptor.AccountRequirement == ProviderAccountRequirement.Required
                    ? router.health.Get(provider.Id, null, request.Capability).ReasonCode ?? "account-required" : null);
            var account = resolved.Account;
            if (!account.Enabled) return (account, "account-disabled");
            if (resolved.CurrentRevision != account.Revision ||
                state.ExpectedAccountRevision.HasValue && state.ExpectedAccountRevision != resolved.CurrentRevision)
                return (account, "account-stale");
            if (!descriptor.AllowedAccountScopes.Contains(account.Scope) ||
                state.AllowedAccountScopes != null && !state.AllowedAccountScopes.Contains(account.Scope))
                return (account, "account-scope-denied");
            return (account, null);
        }

        private string? HealthRejection(ProviderDescriptor provider, ProviderCapabilityDescriptor descriptor, ProviderAccountContext? account)
        {
            if (cacheOnly) return null;
            var snapshot = router.health.Get(provider.Id, account?.AccountId, request.Capability);
            if (snapshot.AccountRevision.HasValue && snapshot.AccountRevision != account?.Revision)
                snapshot = new(ProviderRouteHealthState.Unknown, false);
            if (snapshot.CircuitOpen) return "circuit-open";
            var rejection = snapshot.State switch
            {
                ProviderRouteHealthState.Degraded when request.Capability != ProviderCapabilityKind.Streaming => "health-degraded",
                ProviderRouteHealthState.Unavailable => "health-unavailable",
                ProviderRouteHealthState.Unauthorized => "health-unauthorized",
                _ => null
            };
            if (rejection != null) return snapshot.ReasonCode ?? rejection;
            if (snapshot.State == ProviderRouteHealthState.Degraded) degradedProviders.Add(provider.Id);
            return descriptor.SidecarDependency != null && !router.sidecars.IsReady(descriptor.SidecarDependency) ? "sidecar-not-ready" : null;
        }

        private string? MediaRejection(ProviderRouteProviderState state)
        {
            if (request.Capability == ProviderCapabilityKind.Download)
            {
                if (!request.Policy.AllowManagedDownloads) return "managed-download-denied";
                if (!state.StorageCapacityAvailable) return "storage-capacity-unavailable";
                if (request.IdempotencyKey == null) return "idempotency-key-required";
            }
            return request.Capability is ProviderCapabilityKind.Streaming or ProviderCapabilityKind.Download &&
                !HasPolicyQuality(state.AvailableQualities, request.Policy.Quality) ? "quality-policy-denied" : null;
        }

        /// <summary>
        /// The requested song's id at this source, or why there is none. Unlinked when nothing links the two yet: only then may
        /// a same-service copy stand in, since a released or replaced link is the listener's decision and stays refused.
        /// </summary>
        private async Task<(ProviderExternalResourceId? Track, string? Rejection, bool Unlinked)> ResolveTrackAsync(
            ProviderDescriptor provider, ProviderRouteProviderState state, ProviderExecutionContext context)
        {
            var source = request.SourceTrackId!;
            var wanted = new ProviderTrackIdentityTarget(provider.Id, ProviderResourceKind.Track, state.TrackCatalog);
            if (source.ProviderId == "allstarr")
            {
                using var recordingTiming = PlaybackStartTimings.Current?.Measure(PlaybackStartPhase.Match);
                var target = Guid.TryParse(source.Value, out var recordingId) && (request.Batch == null ||
                        !await request.Batch.HasNoLinkAsync(recordingId, provider.Id,
                            ids => router.identities.FindLinkedProvidersAsync(ids, request.CancellationToken)))
                    ? await router.identities.ResolveTargetAsync(context, recordingId, wanted, request.CancellationToken)
                    : null;
                return IsConfirmed(target) ? (target!.ExternalId, null, false) : (null, "verified-identity-required", target == null);
            }
            if (source.ProviderId.Equals(provider.Id, StringComparison.Ordinal))
            {
                sourceContext = context;
                return (source, null, false);
            }

            using var matchTiming = PlaybackStartTimings.Current?.Measure(PlaybackStartPhase.Match);
            sourceContext ??= await router.CreateSourceContextAsync(request);
            // Links are read through the source's account; a same-service copy needs none.
            if (sourceContext == null) return (null, "source-account-unresolved", true);
            var translation = await router.identities.TranslateAsync(sourceContext, source, context, wanted, request.CancellationToken);
            sourceRecording ??= translation.Source?.CanonicalRecordingId;
            if (request.Capability is ProviderCapabilityKind.Streaming or ProviderCapabilityKind.Download &&
                translation.Source?.Verification == ProviderIdentityVerification.Pinned)
                return (null, "manual-source-pinned", false);
            return translation.Status == TrackIdentityTranslationStatus.Translated && IsConfirmed(translation.Target)
                ? (translation.Target!.ExternalId, null, false)
                : (null, "verified-identity-required",
                    translation.Status is TrackIdentityTranslationStatus.SourceNotLinked or TrackIdentityTranslationStatus.TargetNotLinked);
        }

        private static bool IsConfirmed(TrackIdentityResolution? link) =>
            link?.Verification is ProviderIdentityVerification.Verified or ProviderIdentityVerification.Pinned &&
            link.VerificationMethod is not ("automatic-suggestion" or ManualTrackAuthorityPolicy.ReleasedProviderVerificationMethod or
                ManualTrackAuthorityPolicy.ReplacedProviderVerificationMethod);

        private async Task AddSameServiceAsync()
        {
            // The ids the song is known by: the request's own (even when its source is paused or refused) and each
            // accepted source's.
            var known = candidates.Select(item => item.Candidate.TrackId)
                .Prepend(request.SourceTrackId is { ProviderId: not "allstarr" } requested ? requested : null)
                .OfType<ProviderExternalResourceId>().ToArray();
            foreach (var (position, waiting) in sameService)
            {
                var id = known.Select(track => ServiceCatalog.SongIdFor(track.ProviderId, track.Value, waiting.Provider.Id))
                    .FirstOrDefault(value => value != null);
                if (id == null) continue;
                var filled = waiting with { TrackId = new(waiting.Provider.Id, ProviderResourceKind.Track, id) };
                if (!await router.MayStandInAsync(filled.Context, filled.TrackId!, sourceRecording, request.CancellationToken)) continue;
                candidates.Add((position, filled));
                decisions[position] = decisions[position] with { Status = ProviderRouteDecisionStatus.Accepted, ReasonCode = "eligible-fallback" };
            }
        }
    }
}
