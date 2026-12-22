using allstarr.Core.Providers.Lyrics;
using allstarr.Core.Capabilities;
using allstarr.Core.Health;
using allstarr.Core.Matching;
using allstarr.Core.Playback;
using allstarr.Core.Storage;
using allstarr.Core.Settings;

namespace allstarr.Core.Routing;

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
    private static readonly IReadOnlyDictionary<ProviderCapabilityKind, Type> CapabilityContracts =
        new Dictionary<ProviderCapabilityKind, Type>
        {
            [ProviderCapabilityKind.Metadata] = typeof(IProviderMetadataCapability),
            [ProviderCapabilityKind.Streaming] = typeof(IProviderStreamingCapability),
            [ProviderCapabilityKind.Download] = typeof(IProviderDownloadCapability),
            [ProviderCapabilityKind.Playlist] = typeof(IProviderPlaylistCapability),
            [ProviderCapabilityKind.Lyrics] = typeof(IProviderLyricsCapability),
            [ProviderCapabilityKind.Intelligence] = typeof(IProviderIntelligenceCapability),
            [ProviderCapabilityKind.Health] = typeof(IProviderHealthProbeCapability)
        };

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
        var cacheOnly = request.AccountOnly || request.CacheOnly && request.Capability is ProviderCapabilityKind.Streaming or ProviderCapabilityKind.Lyrics;
        request.CancellationToken.ThrowIfCancellationRequested();
        if (request.Deadline <= DateTimeOffset.UtcNow)
        {
            throw new TimeoutException("The provider route deadline has expired.");
        }

        var usePolicy = effectivePolicies == null ? null : !householdLyrics && request.Actor.EffectiveUserId is { } userId
            ? await effectivePolicies.ResolveForUserAsync(userId, request.CancellationToken)
            : await effectivePolicies.ResolveAsync(request.CancellationToken);
        ProviderUseMode UseMode(ProviderDescriptor provider) => usePolicy?.GetProviderMode(provider.Id) ?? ProviderUsePolicy.DefaultMode(provider);
        var sourceManual = request.SourceTrackId is { ProviderId: not "allstarr" } source &&
            registry.TryGet(source.ProviderId, out var sourceDescriptor) && UseMode(sourceDescriptor!) != ProviderUseMode.Automatic;

        var orderedProviders = registry
            .FindByCapability(request.Capability, includeNonOperational: true)
            .OrderBy(provider => ExplicitPriority(request, provider.Id))
            .ThenBy(provider => Priority(request, provider.Id))
            .ThenBy(provider => provider.Id == "monochrome")
            .ThenBy(provider => provider.Id, StringComparer.Ordinal)
            .ToArray();
        var decisions = new List<ProviderRouteCandidateDecision>(orderedProviders.Length);
        var candidates = new List<ProviderRouteCandidate<TCapability>>(orderedProviders.Length);
        var degradedProviders = new HashSet<string>(StringComparer.Ordinal);
        ProviderExecutionContext? sourceContext = null;
        // Streaming sources that know no link for the song but read the same service's catalogue as a source that does:
        // the song's own id there proves it (ServiceCatalog), so they are filled in once the linked ids are known.
        var sameService = new List<(int Position, int Decision, ProviderRouteCandidate<TCapability> Candidate)>();
        // The recording the requested song belongs to, once a link has named it.
        Guid? sourceRecording = request.SourceTrackId is { ProviderId: "allstarr" } own && Guid.TryParse(own.Value, out var ownRecording)
            ? ownRecording : null;
        var positions = new Dictionary<ProviderRouteCandidate<TCapability>, int>(ReferenceEqualityComparer.Instance);
        var position = -1;

        foreach (var provider in orderedProviders)
        {
            position++;
            request.CancellationToken.ThrowIfCancellationRequested();
            var priority = Priority(request, provider.Id);
            var descriptor = provider.Capabilities.Single(item => item.Capability == request.Capability);
            var state = request.ProviderStates.GetValueOrDefault(provider.Id) ??
                        new ProviderRouteProviderState(provider.Id);
            ProviderAccountContext? account = null;

            void Reject(string reason) => decisions.Add(new ProviderRouteCandidateDecision(
                provider.Id,
                account?.AccountId,
                ProviderRouteDecisionStatus.Rejected,
                reason,
                priority));

            if (!request.Policy.AllowsProvider(provider.Id))
            {
                Reject("provider-not-allowed");
                continue;
            }

            var useMode = UseMode(provider);
            var exactSource = request.SourceTrackId?.ProviderId == provider.Id;
            if (useMode == ProviderUseMode.Off)
            {
                Reject("provider-disabled");
                continue;
            }
            if (sourceManual && !exactSource || useMode == ProviderUseMode.ManualOnly &&
                !exactSource && (request.Purpose != ProviderRoutePurpose.ManualSelection || request.SourceTrackId != null))
            {
                Reject("manual-selection-required");
                continue;
            }

            if (request.Actor.Kind == ProviderActorKind.PublicRead &&
                (!(request.Capability == ProviderCapabilityKind.Metadata && descriptor.AccountRequirement == ProviderAccountRequirement.None ||
                   descriptor.SupportsPublicRead) ||
                 state.RequestedAccountId.HasValue || state.ExpectedAccountRevision.HasValue))
            {
                Reject("public-read-not-allowed");
                continue;
            }

            if (!state.CapabilityEnabled)
            {
                Reject("capability-disabled");
                continue;
            }

            if (!state.ProviderTermsAllowed)
            {
                Reject("provider-terms-denied");
                continue;
            }

            if (!cacheOnly && !state.RateLimitBudgetAvailable)
            {
                Reject("rate-limit-budget-exhausted");
                continue;
            }

            if (request.Policy.ExplicitContent == ProviderExplicitContentPolicy.CleanOnly &&
                state.IsExplicit != false)
            {
                Reject(state.IsExplicit == true ? "explicit-content-denied" : "explicit-state-unknown");
                continue;
            }

            if (!descriptor.HasUsableImplementation ||
                !registry.TryGetCapability<TCapability>(provider.Id, request.Capability, out var implementation))
            {
                Reject("capability-unavailable");
                continue;
            }

            ProviderRouteAccountResolution? resolvedAccount;
            try
            {
                var accountRequest = new ProviderRouteAccountRequest(
                    request.Actor,
                    provider.Id,
                    request.Capability,
                    state.RequestedAccountId,
                    state.AllowedAccountScopes == null ? descriptor.AllowedAccountScopes :
                        descriptor.AllowedAccountScopes.Intersect(state.AllowedAccountScopes).ToArray(),
                    request.Policy.AllowSharedAccount);
                resolvedAccount = request.Actor.Kind == ProviderActorKind.PublicRead || descriptor.AccountRequirement == ProviderAccountRequirement.None
                    ? null
                    : await (request.Batch?.AccountAsync(accountRequest, () => accounts.ResolveAsync(accountRequest, request.CancellationToken)) ??
                        accounts.ResolveAsync(accountRequest, request.CancellationToken));
            }
            catch (ProviderAccountAudienceDeniedException)
            {
                if (descriptor.AccountRequirement == ProviderAccountRequirement.Required || state.RequestedAccountId.HasValue)
                {
                    Reject("account-personal-to-another-listener");
                    continue;
                }
                resolvedAccount = null;
            }
            catch (UnauthorizedAccessException)
            {
                Reject("account-not-authorized");
                continue;
            }

            account = resolvedAccount?.Account;
            if (descriptor.AccountRequirement == ProviderAccountRequirement.Required && account == null)
            {
                Reject(health.Get(provider.Id, null, request.Capability).ReasonCode ?? "account-required");
                continue;
            }

            if (account != null &&
                (!account.Enabled ||
                 resolvedAccount!.CurrentRevision != account.Revision ||
                 state.ExpectedAccountRevision.HasValue &&
                 state.ExpectedAccountRevision != resolvedAccount.CurrentRevision))
            {
                Reject(!account.Enabled ? "account-disabled" : "account-stale");
                continue;
            }

            if (account != null && (!descriptor.AllowedAccountScopes.Contains(account.Scope) ||
                    state.AllowedAccountScopes != null && !state.AllowedAccountScopes.Contains(account.Scope)))
            {
                Reject("account-scope-denied");
                continue;
            }

            if (!cacheOnly)
            {
                var snapshot = health.Get(provider.Id, account?.AccountId, request.Capability);
                if (snapshot.AccountRevision.HasValue && snapshot.AccountRevision != account?.Revision)
                    snapshot = new(ProviderRouteHealthState.Unknown, false);
                if (snapshot.CircuitOpen)
                {
                    Reject("circuit-open");
                    continue;
                }

                var healthRejection = snapshot.State switch
                {
                    ProviderRouteHealthState.Degraded when request.Capability != ProviderCapabilityKind.Streaming => "health-degraded",
                    ProviderRouteHealthState.Unavailable => "health-unavailable",
                    ProviderRouteHealthState.Unauthorized => "health-unauthorized",
                    _ => null
                };
                if (healthRejection != null)
                {
                    Reject(snapshot.ReasonCode ?? healthRejection);
                    continue;
                }
                if (snapshot.State == ProviderRouteHealthState.Degraded) degradedProviders.Add(provider.Id);

                if (descriptor.SidecarDependency != null && !sidecars.IsReady(descriptor.SidecarDependency))
                {
                    Reject("sidecar-not-ready");
                    continue;
                }
            }

            if (request.Capability == ProviderCapabilityKind.Download &&
                !request.Policy.AllowManagedDownloads)
            {
                Reject("managed-download-denied");
                continue;
            }

            if (request.Capability == ProviderCapabilityKind.Download &&
                !state.StorageCapacityAvailable)
            {
                Reject("storage-capacity-unavailable");
                continue;
            }

            if (request.Capability == ProviderCapabilityKind.Download &&
                request.IdempotencyKey == null)
            {
                Reject("idempotency-key-required");
                continue;
            }

            if (request.Capability is ProviderCapabilityKind.Streaming or ProviderCapabilityKind.Download &&
                !HasPolicyQuality(state.AvailableQualities, request.Policy.Quality))
            {
                Reject("quality-policy-denied");
                continue;
            }

            ProviderExecutionContext context;
            try
            {
                context = CreateContext(request, provider.Id, account);
            }
            catch (UnauthorizedAccessException)
            {
                Reject("execution-policy-denied");
                continue;
            }

            ProviderExternalResourceId? targetTrack = null;
            if (request.SourceTrackId != null)
            {
                if (request.SourceTrackId.ProviderId == "allstarr")
                {
                    using var matchTiming = PlaybackStartTimings.Current?.Measure(PlaybackStartPhase.Match);
                    var target = Guid.TryParse(request.SourceTrackId.Value, out var recordingId) && (request.Batch == null ||
                            !await request.Batch.HasNoLinkAsync(recordingId, provider.Id,
                                ids => identities.FindLinkedProvidersAsync(ids, request.CancellationToken)))
                        ? await identities.ResolveTargetAsync(context, recordingId,
                            new ProviderTrackIdentityTarget(provider.Id, ProviderResourceKind.Track, state.TrackCatalog),
                            request.CancellationToken)
                        : null;
                    if (target?.Verification is not (ProviderIdentityVerification.Verified or ProviderIdentityVerification.Pinned) ||
                        target.VerificationMethod is "automatic-suggestion" or
                            ManualTrackAuthorityPolicy.ReleasedProviderVerificationMethod or ManualTrackAuthorityPolicy.ReplacedProviderVerificationMethod)
                    {
                        // Only a source with no link at all may take a same-service copy; a released or replaced link
                        // is the listener's decision and stays refused.
                        if (target == null && request.Capability == ProviderCapabilityKind.Streaming)
                            sameService.Add((position, decisions.Count, new(priority, provider, descriptor,
                                observer == null ? implementation! : ObservedProviderCapabilities.Wrap(implementation!, observer), context, null)));
                        Reject("verified-identity-required");
                        continue;
                    }
                    targetTrack = target.ExternalId;
                }
                else if (request.SourceTrackId.ProviderId.Equals(provider.Id, StringComparison.Ordinal))
                {
                    targetTrack = request.SourceTrackId;
                    sourceContext = context;
                }
                else
                {
                    using var matchTiming = PlaybackStartTimings.Current?.Measure(PlaybackStartPhase.Match);
                    sourceContext ??= await CreateSourceContextAsync(request);
                    if (sourceContext == null)
                    {
                        // Links are read through the source's account; a same-service copy needs none.
                        if (request.Capability == ProviderCapabilityKind.Streaming)
                            sameService.Add((position, decisions.Count, new(priority, provider, descriptor,
                                observer == null ? implementation! : ObservedProviderCapabilities.Wrap(implementation!, observer), context, null)));
                        Reject("source-account-unresolved");
                        continue;
                    }

                    var translation = await identities.TranslateAsync(
                        sourceContext,
                        request.SourceTrackId,
                        context,
                        new ProviderTrackIdentityTarget(
                            provider.Id,
                            ProviderResourceKind.Track,
                            state.TrackCatalog),
                        request.CancellationToken);
                    sourceRecording ??= translation.Source?.CanonicalRecordingId;
                    if (request.Capability is ProviderCapabilityKind.Streaming or ProviderCapabilityKind.Download &&
                        translation.Source?.Verification == ProviderIdentityVerification.Pinned)
                    {
                        Reject("manual-source-pinned");
                        continue;
                    }
                    if (translation.Status != TrackIdentityTranslationStatus.Translated ||
                        translation.Target?.Verification is not (
                            ProviderIdentityVerification.Verified or ProviderIdentityVerification.Pinned) ||
                        translation.Target.VerificationMethod is "automatic-suggestion" or
                            ManualTrackAuthorityPolicy.ReleasedProviderVerificationMethod or
                            ManualTrackAuthorityPolicy.ReplacedProviderVerificationMethod)
                    {
                        if (translation.Status is TrackIdentityTranslationStatus.SourceNotLinked or TrackIdentityTranslationStatus.TargetNotLinked &&
                            request.Capability == ProviderCapabilityKind.Streaming)
                            sameService.Add((position, decisions.Count, new(priority, provider, descriptor,
                                observer == null ? implementation! : ObservedProviderCapabilities.Wrap(implementation!, observer), context, null)));
                        Reject("verified-identity-required");
                        continue;
                    }

                    targetTrack = translation.Target.ExternalId;
                }
            }

            decisions.Add(new ProviderRouteCandidateDecision(
                provider.Id,
                account?.AccountId,
                ProviderRouteDecisionStatus.Accepted,
                candidates.Count == 0 ? "selected" : "eligible-fallback",
                priority));
            var accepted = new ProviderRouteCandidate<TCapability>(
                priority,
                provider,
                descriptor,
                observer == null ? implementation! : ObservedProviderCapabilities.Wrap(implementation!, observer),
                context,
                targetTrack);
            positions[accepted] = position;
            candidates.Add(accepted);
        }

        if (sameService.Count > 0)
        {
            // The ids the song is known by: the request's own (even when its source is paused or refused) and each
            // accepted source's.
            var known = candidates.Select(candidate => candidate.TrackId)
                .Prepend(request.SourceTrackId is { ProviderId: not "allstarr" } requested ? requested : null)
                .OfType<ProviderExternalResourceId>().ToArray();
            foreach (var (at, decisionIndex, waiting) in sameService)
            {
                var id = known.Select(track => ServiceCatalog.SongIdFor(track.ProviderId, track.Value, waiting.Provider.Id))
                    .FirstOrDefault(value => value != null);
                if (id == null) continue;
                var filled = waiting with { TrackId = new(waiting.Provider.Id, ProviderResourceKind.Track, id) };
                if (!await MayStandInAsync(filled.Context, filled.TrackId!, sourceRecording, request.CancellationToken)) continue;
                positions[filled] = at;
                candidates.Add(filled);
                decisions[decisionIndex] = decisions[decisionIndex] with
                {
                    Status = ProviderRouteDecisionStatus.Accepted,
                    ReasonCode = "eligible-fallback"
                };
            }
            candidates = candidates.OrderBy(candidate => positions[candidate]).ToList();
        }

        candidates = candidates.OrderBy(candidate => degradedProviders.Contains(candidate.Provider.Id)).ToList();
        var selected = candidates.FirstOrDefault();
        decisions = decisions.Select(item => item.Status == ProviderRouteDecisionStatus.Accepted
            ? item with { ReasonCode = item.ProviderId == selected?.Provider.Id ? "selected" : "eligible-fallback" }
            : item).ToList();
        var decision = new ProviderRouteDecisionRecord(
            request.CorrelationId,
            request.Capability,
            selected?.Provider.Id,
            selected?.Context.Account?.AccountId,
            decisions.AsReadOnly());
        return new ProviderRoutePlan<TCapability>(request, candidates.AsReadOnly(), decision);
    }

    /// <summary>
    /// Whether a song may play from the id it has at another source of the same service. That id may have a link of its
    /// own: when it was released, replaced or given to another recording by hand, that decision holds and the id is not
    /// used. An automatic link to another recording does not refuse it: a service's two sources often index one song as
    /// two recordings before these are merged.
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
                    AllowSharedAccount: request.Policy.AllowSharedAccount),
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
        if (typeof(TCapability) != CapabilityContracts[capability])
        {
            throw new ArgumentException(
                $"Capability '{capability}' must be planned through '{CapabilityContracts[capability].Name}'.");
        }
    }
}
