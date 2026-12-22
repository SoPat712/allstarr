using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Routing;
using allstarr.Core.Storage;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProviderRouterTests
{
    [Theory]
    [InlineData(ProviderAccountScope.Personal, false)]
    [InlineData(ProviderAccountScope.Shared, true)]
    public async Task PerOperationAccountScopeNarrowsTheDescriptorAndRechecksResolvedAccounts(
        ProviderAccountScope returnedScope, bool allowed)
    {
        var actor = Actor(Guid.CreateVersion7());
        var account = new ProviderAccountContext(Guid.CreateVersion7(), "scoped", returnedScope, 1,
            ownerUserId: returnedScope == ProviderAccountScope.Personal ? actor.EffectiveUserId : null);
        ProviderRouteAccountRequest? captured = null;
        var accounts = new Mock<IProviderRouteAccountResolver>(MockBehavior.Strict);
        accounts.Setup(item => item.ResolveAsync(It.IsAny<ProviderRouteAccountRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ProviderRouteAccountRequest, CancellationToken>((request, _) => captured = request)
            .ReturnsAsync(new ProviderRouteAccountResolution(account, 1));
        var router = Router([Metadata("scoped", ProviderAccountRequirement.Required,
            [ProviderAccountScope.Personal, ProviderAccountScope.Shared])], accounts.Object);
        var plan = await router.PlanAsync<IProviderMetadataCapability>(Request(ProviderCapabilityKind.Metadata,
            ["scoped"], actor: actor, states: [new ProviderRouteProviderState("scoped", allowedAccountScopes: [ProviderAccountScope.Shared])]));
        Assert.NotNull(captured);
        Assert.Equal([ProviderAccountScope.Shared], captured.AllowedScopes);
        Assert.Equal(allowed ? 1 : 0, plan.Candidates.Count);
        if (!allowed) Assert.Equal("account-scope-denied", Assert.Single(plan.Decision.Candidates).ReasonCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OptionalPublicCatalogDoesNotBorrowAnotherListenersAccount(bool explicitAccount)
    {
        var accounts = new Mock<IProviderRouteAccountResolver>(MockBehavior.Strict);
        accounts.Setup(item => item.ResolveAsync(It.IsAny<ProviderRouteAccountRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ProviderAccountAudienceDeniedException());
        var router = Router([Metadata("apple-musickit", ProviderAccountRequirement.Optional,
            [ProviderAccountScope.Personal, ProviderAccountScope.Shared])], accounts.Object);
        var plan = await router.PlanAsync<IProviderMetadataCapability>(Request(ProviderCapabilityKind.Metadata,
            ["apple-musickit"], states: [new ProviderRouteProviderState("apple-musickit",
                requestedAccountId: explicitAccount ? Guid.CreateVersion7() : null)]));
        if (explicitAccount) Assert.Empty(plan.Candidates);
        else Assert.Null(Assert.Single(plan.Candidates).Context.Account);
    }

    [Fact]
    public async Task PerOperationScopeCannotExpandAProvidersDeclaredScopes()
    {
        var accounts = new Mock<IProviderRouteAccountResolver>(MockBehavior.Strict);
        accounts.Setup(item => item.ResolveAsync(It.IsAny<ProviderRouteAccountRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderRouteAccountRequest request, CancellationToken _) =>
            {
                Assert.Empty(request.AllowedScopes!);
                return null;
            });
        var plan = await Router([Metadata("scoped", ProviderAccountRequirement.Required, [ProviderAccountScope.Personal])], accounts.Object)
            .PlanAsync<IProviderMetadataCapability>(Request(ProviderCapabilityKind.Metadata, ["scoped"],
                states: [new ProviderRouteProviderState("scoped", allowedAccountScopes: [ProviderAccountScope.Shared])]));
        Assert.Empty(plan.Candidates);
    }

    [Fact]
    public void PerOperationScopesAreValidatedAndImmutable()
    {
        var scopes = new[] { ProviderAccountScope.Shared };
        var state = new ProviderRouteProviderState("scoped", allowedAccountScopes: scopes);
        scopes[0] = ProviderAccountScope.Personal;
        Assert.Equal([ProviderAccountScope.Shared], state.AllowedAccountScopes);
        Assert.Throws<ArgumentException>(() => new ProviderRouteProviderState("scoped", allowedAccountScopes:
            [ProviderAccountScope.Shared, ProviderAccountScope.Shared]));
        Assert.Throws<ArgumentException>(() => new ProviderRouteProviderState("scoped", allowedAccountScopes:
            [(ProviderAccountScope)999]));
    }

    [Theory]
    [InlineData(ProviderIdentityVerification.Verified, "exact", true)]
    [InlineData(ProviderIdentityVerification.Unknown, "exact", false)]
    [InlineData(ProviderIdentityVerification.Verified, "automatic-suggestion", false)]
    public async Task CanonicalSource_UsesOnlyAuthorizedVerifiedTargets(
        ProviderIdentityVerification verification, string method, bool allowed)
    {
        var recordingId = Guid.CreateVersion7();
        var actor = Actor(Guid.CreateVersion7());
        var account = Account("private", actor.EffectiveUserId!.Value);
        var identities = new Mock<ITrackIdentityService>(MockBehavior.Strict);
        identities.Setup(item => item.ResolveTargetAsync(
                It.Is<ProviderExecutionContext>(context => context.ProviderId == "private" && context.Account!.AccountId == account.AccountId),
                recordingId, It.IsAny<ProviderTrackIdentityTarget>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TrackIdentityResolution(recordingId, Guid.CreateVersion7(), Track("private", "actual"),
                ProviderIdentityScope.Account, account.AccountId, verification, method, 1));
        var accounts = new FakeAccountResolver(new Dictionary<string, ProviderRouteAccountResolution>
        {
            ["private"] = new(account, account.Revision)
        });
        var router = Router([Metadata("private", ProviderAccountRequirement.Required, [ProviderAccountScope.Personal])],
            accounts: accounts, identity: identities.Object);
        var source = Track("allstarr", recordingId.ToString("D"));
        var plan = await router.PlanAsync<IProviderMetadataCapability>(Request(
            ProviderCapabilityKind.Metadata, ["private"], actor: actor, source: source));
        Assert.Equal(allowed ? 1 : 0, plan.Candidates.Count);
        if (allowed) Assert.Equal("actual", Assert.Single(plan.Candidates).TrackId!.Value);
        var denied = await router.PlanAsync<IProviderMetadataCapability>(Request(
            ProviderCapabilityKind.Metadata, ["private"], actor: Actor(Guid.CreateVersion7()), source: source));
        Assert.Empty(denied.Candidates);
        identities.Verify(item => item.ResolveTargetAsync(It.IsAny<ProviderExecutionContext>(), recordingId,
            It.IsAny<ProviderTrackIdentityTarget>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PublicRead_AllowsOnlyAccountFreeMetadataWithoutAccountResolution()
    {
        var accounts = new FakeAccountResolver();
        var router = Router([
            Metadata("public"),
            Metadata("optional", ProviderAccountRequirement.Optional, [ProviderAccountScope.Shared]),
            Metadata("private", ProviderAccountRequirement.Required, [ProviderAccountScope.Personal]),
            Streaming("stream")
        ], accounts);
        var actor = new ProviderActorContext(ProviderActorKind.PublicRead, null);

        var metadata = await router.PlanAsync<IProviderMetadataCapability>(Request(
            ProviderCapabilityKind.Metadata, ["public", "optional", "private"], actor: actor));
        var candidate = Assert.Single(metadata.Candidates);
        Assert.Equal("public", candidate.Provider.Id);
        Assert.Null(candidate.Context.Account);
        Assert.All(metadata.Decision.Candidates.Where(item => item.ProviderId != "public"),
            item => Assert.Equal("public-read-not-allowed", item.ReasonCode));
        var streaming = await router.PlanAsync<IProviderStreamingCapability>(Request(
            ProviderCapabilityKind.Streaming, ["stream"], actor: actor));
        Assert.Empty(streaming.Candidates);
        Assert.Equal("public-read-not-allowed", Assert.Single(streaming.Decision.Candidates).ReasonCode);
        Assert.Equal(0, accounts.CallCount);
    }

    [Fact]
    public async Task Explicit_public_read_opt_in_skips_all_account_resolution()
    {
        var accounts = new FakeAccountResolver();
        var http = new HttpClient();
        var client = AppleProviderTestFactory.Client();
        var router = Router([allstarr.Core.Providers.AppleMusicKit.AppleMusicKitPlaylistCapabilityAdapter.CreateRegistration(
            new(client, http), new(client))], accounts);
        var actor = new ProviderActorContext(ProviderActorKind.PublicRead, null);
        var metadata = await router.PlanAsync<IProviderMetadataCapability>(Request(ProviderCapabilityKind.Metadata, ["apple-musickit"], actor: actor));
        var playlist = await router.PlanAsync<IProviderPlaylistCapability>(Request(ProviderCapabilityKind.Playlist, ["apple-musickit"], actor: actor));
        Assert.Null(Assert.Single(metadata.Candidates).Context.Account);
        Assert.Null(Assert.Single(playlist.Candidates).Context.Account);
        Assert.Equal(0, accounts.CallCount);
    }

    [Theory]
    [InlineData("apple-download")]
    [InlineData("applemusic")]
    public async Task AppleAliases_PreserveResourceIdentityAndApplyRouteRestrictions(string alias)
    {
        var identity = new FakeIdentityService(ProviderIdentityVerification.Verified);
        var client = AppleProviderTestFactory.Client();
        var router = Router([allstarr.Core.Providers.AppleMusicKit.AppleMusicKitPlaylistCapabilityAdapter.CreateRegistration(
            new(client, new HttpClient()), new(client))], identity: identity);
        var allowed = await router.PlanAsync<IProviderMetadataCapability>(Request(ProviderCapabilityKind.Metadata,
            [alias, "apple-musickit"], source: Track(alias, "123"), policy: Policy(allowedProviders: [alias])));
        var candidate = Assert.Single(allowed.Candidates);
        Assert.Equal("apple-musickit", candidate.Provider.Id);
        Assert.Equal("123", candidate.TrackId!.Value);
        Assert.Empty(identity.Translations);
        var denied = await router.PlanAsync<IProviderMetadataCapability>(Request(ProviderCapabilityKind.Metadata,
            [alias], source: Track(alias, "123"), states: [new(alias, capabilityEnabled: false)]));
        Assert.Empty(denied.Candidates);
        Assert.Equal("capability-disabled", Assert.Single(denied.Decision.Candidates).ReasonCode);
    }

    [Fact]
    public async Task PublicRead_RejectsRequestedAccountAndRevisionHints()
    {
        var accounts = new FakeAccountResolver();
        var router = Router([Metadata("public")], accounts);
        foreach (var state in new[]
        {
            new ProviderRouteProviderState("public", requestedAccountId: Guid.CreateVersion7()),
            new ProviderRouteProviderState("public", expectedAccountRevision: 1)
        })
        {
            var plan = await router.PlanAsync<IProviderMetadataCapability>(Request(
                ProviderCapabilityKind.Metadata, ["public"],
                actor: new(ProviderActorKind.PublicRead, null), states: [state]));
            Assert.Empty(plan.Candidates);
            Assert.Equal("public-read-not-allowed", Assert.Single(plan.Decision.Candidates).ReasonCode);
        }
        Assert.Equal(0, accounts.CallCount);
    }

    [Fact]
    public async Task Plan_OrdersEligibleProvidersAndAllowedTypedFailureAdvancesToVerifiedIdentity()
    {
        var identity = new FakeIdentityService(ProviderIdentityVerification.Verified);
        var router = Router(
            [Metadata("spotify"), Metadata("deezer")],
            identity: identity);
        var request = Request(
            ProviderCapabilityKind.Metadata,
            ["spotify", "deezer"],
            source: Track("spotify", "source-secret-id"));

        var plan = await router.PlanAsync<IProviderMetadataCapability>(request);
        var fallback = router.EvaluateFallback(
            plan,
            0,
            new ProviderError(ProviderErrorKind.TransientFailure));

        Assert.Equal(["spotify", "deezer"], plan.Candidates.Select(item => item.Provider.Id));
        Assert.Equal("deezer-verified-target", plan.Candidates[1].TrackId!.Value);
        Assert.Equal(ProviderFallbackDisposition.Advance, fallback.Disposition);
        Assert.Equal("deezer", fallback.NextCandidate!.Provider.Id);
        Assert.Equal("fallback-transient-failure", fallback.ReasonCode);
        Assert.Single(identity.Translations);
    }

    [Fact]
    public async Task Fallback_TrackRefusalAdvancesWithoutBypassingAccountFailures()
    {
        var router = Router([Metadata("spotify"), Metadata("deezer")],
            identity: new FakeIdentityService(ProviderIdentityVerification.Verified));
        var plan = await router.PlanAsync<IProviderMetadataCapability>(Request(ProviderCapabilityKind.Metadata,
            ["spotify", "deezer"], source: Track("spotify", "source")));
        Assert.Equal(ProviderFallbackDisposition.Advance,
            router.EvaluateFallback(plan, 0, ProviderError.TrackUnavailable(ProviderErrorKind.Forbidden)).Disposition);
        Assert.Equal(ProviderFallbackDisposition.Exhausted,
            router.EvaluateFallback(plan, 1, ProviderError.TrackUnavailable(ProviderErrorKind.Forbidden)).Disposition);
    }

    [Theory]
    [InlineData(ProviderErrorKind.AccountNeedsConfiguration)]
    [InlineData(ProviderErrorKind.Unauthorized)]
    [InlineData(ProviderErrorKind.Forbidden)]
    [InlineData(ProviderErrorKind.PermanentFailure)]
    [InlineData(ProviderErrorKind.Canceled)]
    public async Task Fallback_DoesNotCrossProvidersForNonFallbackFailures(ProviderErrorKind kind)
    {
        var router = Router(
            [Metadata("spotify"), Metadata("deezer")],
            identity: new FakeIdentityService(ProviderIdentityVerification.Verified));
        var plan = await router.PlanAsync<IProviderMetadataCapability>(Request(
            ProviderCapabilityKind.Metadata,
            ["spotify", "deezer"],
            source: Track("spotify", "source")));

        var fallback = router.EvaluateFallback(plan, 0, new ProviderError(kind));

        Assert.Equal(ProviderFallbackDisposition.StopFailure, fallback.Disposition);
        Assert.Null(fallback.NextCandidate);
    }

    [Theory]
    [InlineData(ProviderErrorKind.Unauthorized)]
    [InlineData(ProviderErrorKind.Forbidden)]
    [InlineData(ProviderErrorKind.AccountNeedsConfiguration)]
    [InlineData(ProviderErrorKind.AccountNeedsReauthentication)]
    public async Task StreamingFallback_AccountFailureAdvancesAndPreservesExhaustion(ProviderErrorKind kind)
    {
        var router = Router([Streaming("deezer"), Streaming("spotiflac-deezer")]);
        var plan = await router.PlanAsync<IProviderStreamingCapability>(Request(ProviderCapabilityKind.Streaming,
            ["deezer", "spotiflac-deezer"],
            states: [new ProviderRouteProviderState("deezer", availableQualities: [ProviderAudioQuality.Lossless]),
                new ProviderRouteProviderState("spotiflac-deezer", availableQualities: [ProviderAudioQuality.Lossless])]));
        Assert.Equal(2, plan.Candidates.Count);
        Assert.Equal(ProviderFallbackDisposition.Advance, router.EvaluateFallback(plan, 0, new(kind)).Disposition);
        Assert.Equal(ProviderFallbackDisposition.Exhausted, router.EvaluateFallback(plan, 1, new(kind)).Disposition);
    }

    [Fact]
    public async Task Plan_RejectsCrossProviderFallbackWithoutVerifiedExactIdentity()
    {
        var router = Router(
            [Metadata("spotify"), Metadata("deezer")],
            identity: new FakeIdentityService(ProviderIdentityVerification.Unknown));

        var plan = await router.PlanAsync<IProviderMetadataCapability>(Request(
            ProviderCapabilityKind.Metadata,
            ["spotify", "deezer"],
            source: Track("spotify", "source")));

        Assert.Single(plan.Candidates);
        Assert.Equal("spotify", plan.Candidates[0].Provider.Id);
        Assert.Contains(plan.Decision.Candidates, item =>
            item.ProviderId == "deezer" && item.ReasonCode == "verified-identity-required");
    }

    [Fact]
    public async Task Plan_EnforcesAccountScopeEnabledAndRevisionBeforePriority()
    {
        var user = Guid.CreateVersion7();
        var actor = Actor(user);
        var validAccount = Account("valid", user, revision: 3);
        var wrongScope = new ProviderAccountContext(
            Guid.CreateVersion7(),
            "wrong-scope",
            ProviderAccountScope.Shared,
            1,
            resolutionReason: "global-account");
        var disabled = new ProviderAccountContext(
            Guid.CreateVersion7(),
            "disabled",
            ProviderAccountScope.Personal,
            1,
            enabled: false,
            ownerUserId: user);
        var accounts = new FakeAccountResolver(new Dictionary<string, ProviderRouteAccountResolution>
        {
            ["valid"] = new(validAccount, 3),
            ["wrong-scope"] = new(wrongScope, 1),
            ["disabled"] = new(disabled, 1),
            ["stale"] = new(Account("stale", user, revision: 1), 2)
        });
        var router = Router(
            [
                Metadata("wrong-scope", ProviderAccountRequirement.Required, [ProviderAccountScope.Personal]),
                Metadata("disabled", ProviderAccountRequirement.Required, [ProviderAccountScope.Personal]),
                Metadata("stale", ProviderAccountRequirement.Required, [ProviderAccountScope.Personal]),
                Metadata("valid", ProviderAccountRequirement.Required, [ProviderAccountScope.Personal])
            ],
            accounts: accounts);

        var plan = await router.PlanAsync<IProviderMetadataCapability>(Request(
            ProviderCapabilityKind.Metadata,
            ["wrong-scope", "disabled", "stale", "valid"],
            actor: actor,
            states:
            [
                new ProviderRouteProviderState(
                    "valid",
                    requestedAccountId: validAccount.AccountId,
                    expectedAccountRevision: 3)
            ]));

        Assert.Single(plan.Candidates);
        Assert.Equal("valid", plan.Candidates[0].Provider.Id);
        Assert.Contains(plan.Decision.Candidates, item => item.ReasonCode == "account-scope-denied");
        Assert.Contains(plan.Decision.Candidates, item => item.ReasonCode == "account-disabled");
        Assert.Contains(plan.Decision.Candidates, item => item.ReasonCode == "account-stale");
        Assert.Contains(accounts.Requests, item =>
            item.ProviderId == "valid" &&
            item.RequestedAccountId == validAccount.AccountId &&
            item.Actor.UserId == user);
    }

    [Fact]
    public async Task Plan_RemovesDisabledCapabilityWithoutRemovingAnotherProvider()
    {
        var router = Router([Metadata("spotify"), Metadata("deezer")]);

        var plan = await router.PlanAsync<IProviderMetadataCapability>(Request(
            ProviderCapabilityKind.Metadata,
            ["spotify", "deezer"],
            states: [new ProviderRouteProviderState("spotify", capabilityEnabled: false)]));

        Assert.Equal("deezer", Assert.Single(plan.Candidates).Provider.Id);
        Assert.Contains(plan.Decision.Candidates, item =>
            item.ProviderId == "spotify" && item.ReasonCode == "capability-disabled");
    }

    [Fact]
    public async Task Plan_UsesCapabilityPriorityOnlyAfterQualityPolicyFiltering()
    {
        var router = Router([Streaming("lossy"), Streaming("lossless")]);
        var policy = Policy(minimum: ProviderAudioQuality.Lossless);

        var plan = await router.PlanAsync<IProviderStreamingCapability>(Request(
            ProviderCapabilityKind.Streaming,
            ["lossy", "lossless"],
            policy: policy,
            states:
            [
                new ProviderRouteProviderState("lossy", availableQualities: [ProviderAudioQuality.Lossy]),
                new ProviderRouteProviderState("lossless", availableQualities: [ProviderAudioQuality.Lossless])
            ]));

        Assert.Equal("lossless", Assert.Single(plan.Candidates).Provider.Id);
        Assert.Contains(plan.Decision.Candidates, item =>
            item.ProviderId == "lossy" && item.ReasonCode == "quality-policy-denied");
    }

    [Fact]
    public async Task Plan_RejectsOpenCircuitAndUnreadyDeclaredSidecar()
    {
        var user = Guid.CreateVersion7();
        var account = Account("circuit", user);
        var accounts = new FakeAccountResolver(new Dictionary<string, ProviderRouteAccountResolution>
        {
            ["circuit"] = new(account, account.Revision)
        });
        var health = new FakeHealthSource(new Dictionary<string, ProviderRouteHealthSnapshot>
        {
            ["circuit"] = new(ProviderRouteHealthState.Healthy, CircuitOpen: true)
        });
        var router = Router(
            [
                Metadata("circuit", ProviderAccountRequirement.Required, [ProviderAccountScope.Personal]),
                Metadata("sidecar", sidecar: "sidecar-runtime"),
                Metadata("ready", sidecar: "ready-runtime")
            ],
            accounts,
            health,
            new FakeSidecarSource(["ready-runtime"]));

        var plan = await router.PlanAsync<IProviderMetadataCapability>(Request(
            ProviderCapabilityKind.Metadata,
            ["circuit", "sidecar", "ready"],
            actor: Actor(user)));

        Assert.Equal("ready", Assert.Single(plan.Candidates).Provider.Id);
        Assert.Contains(plan.Decision.Candidates, item => item.ReasonCode == "circuit-open");
        Assert.Contains(plan.Decision.Candidates, item => item.ReasonCode == "sidecar-not-ready");
    }

    [Theory]
    [InlineData(ProviderRouteHealthState.Degraded, "health-degraded")]
    [InlineData(ProviderRouteHealthState.Unavailable, "health-unavailable")]
    [InlineData(ProviderRouteHealthState.Unauthorized, "health-unauthorized")]
    public async Task Plan_RejectsUnhealthyAccountFreeCapability(
        ProviderRouteHealthState state,
        string reason)
    {
        var health = new FakeHealthSource(new Dictionary<string, ProviderRouteHealthSnapshot>
        {
            ["unhealthy"] = new(state, CircuitOpen: false)
        });
        var router = Router([Metadata("unhealthy"), Metadata("ready")], health: health);

        var plan = await router.PlanAsync<IProviderMetadataCapability>(Request(
            ProviderCapabilityKind.Metadata,
            ["unhealthy", "ready"]));

        Assert.Equal("ready", Assert.Single(plan.Candidates).Provider.Id);
        Assert.Contains(plan.Decision.Candidates, item =>
            item.ProviderId == "unhealthy" &&
            item.ProviderAccountId == null &&
            item.ReasonCode == reason);
    }

    [Fact]
    public async Task DecisionRecord_IsExplainableAndDoesNotContainOpaqueIdsOrAccountDetails()
    {
        const string rawTrack = "track-token=https://secret.invalid/audio?token=very-secret";
        var router = Router(
            [Metadata("spotify"), Metadata("deezer")],
            identity: new FakeIdentityService(ProviderIdentityVerification.Verified));
        var plan = await router.PlanAsync<IProviderMetadataCapability>(Request(
            ProviderCapabilityKind.Metadata,
            ["spotify", "deezer"],
            source: Track("spotify", rawTrack)));

        var serialized = JsonSerializer.Serialize(plan.Decision);

        Assert.Contains("spotify", serialized, StringComparison.Ordinal);
        Assert.Contains("deezer", serialized, StringComparison.Ordinal);
        Assert.Contains("selected", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain(rawTrack, serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("very-secret", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("https://", serialized, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Plan_RejectsUntypedPlanningAndProviderOutsideAllowlist()
    {
        var router = Router([Metadata("spotify"), Metadata("deezer")]);
        var request = Request(
            ProviderCapabilityKind.Metadata,
            ["spotify", "deezer"],
            policy: Policy(allowedProviders: ["deezer"]));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            router.PlanAsync<IProviderCapability>(request));
        var plan = await router.PlanAsync<IProviderMetadataCapability>(request);

        Assert.Equal("deezer", Assert.Single(plan.Candidates).Provider.Id);
        Assert.Contains(plan.Decision.Candidates, item => item.ReasonCode == "provider-not-allowed");
    }

    [Fact]
    public async Task Plan_RejectsDownloadWithoutDurableIdempotencyKey()
    {
        var router = Router([Download("download-provider")]);

        var plan = await router.PlanAsync<IProviderDownloadCapability>(Request(
            ProviderCapabilityKind.Download,
            ["download-provider"],
            states:
            [
                new ProviderRouteProviderState(
                    "download-provider",
                    availableQualities: [ProviderAudioQuality.Lossless])
            ]));

        Assert.Empty(plan.Candidates);
        Assert.Equal("idempotency-key-required", Assert.Single(plan.Decision.Candidates).ReasonCode);
    }

    [Fact]
    public async Task Plan_EnforcesExplicitTermsRateLimitAndStoragePolicyInputs()
    {
        var metadataRouter = Router([
            Metadata("clean"), Metadata("explicit"), Metadata("unknown"),
            Metadata("terms"), Metadata("rate")
        ]);
        var metadata = await metadataRouter.PlanAsync<IProviderMetadataCapability>(Request(
            ProviderCapabilityKind.Metadata,
            ["explicit", "unknown", "clean", "terms", "rate"],
            policy: Policy(explicitContent: ProviderExplicitContentPolicy.CleanOnly),
            states:
            [
                new ProviderRouteProviderState("clean", isExplicit: false),
                new ProviderRouteProviderState("explicit", isExplicit: true),
                new ProviderRouteProviderState("terms", isExplicit: false, providerTermsAllowed: false),
                new ProviderRouteProviderState("rate", isExplicit: false, rateLimitBudgetAvailable: false)
            ]));

        Assert.Equal("clean", Assert.Single(metadata.Candidates).Provider.Id);
        Assert.Contains(metadata.Decision.Candidates, item => item.ProviderId == "explicit" && item.ReasonCode == "explicit-content-denied");
        Assert.Contains(metadata.Decision.Candidates, item => item.ProviderId == "unknown" && item.ReasonCode == "explicit-state-unknown");
        Assert.Contains(metadata.Decision.Candidates, item => item.ProviderId == "terms" && item.ReasonCode == "provider-terms-denied");
        Assert.Contains(metadata.Decision.Candidates, item => item.ProviderId == "rate" && item.ReasonCode == "rate-limit-budget-exhausted");

        var download = await Router([Download("full")]).PlanAsync<IProviderDownloadCapability>(Request(
            ProviderCapabilityKind.Download,
            ["full"],
            idempotencyKey: "download-1",
            states:
            [
                new ProviderRouteProviderState("full",
                    availableQualities: [ProviderAudioQuality.Lossless],
                    storageCapacityAvailable: false)
            ]));
        Assert.Empty(download.Candidates);
        Assert.Equal("storage-capacity-unavailable", Assert.Single(download.Decision.Candidates).ReasonCode);
    }

    [Fact]
    public async Task PreferClean_ReordersEligibleCandidatesWithoutDiscardingExplicitFallback()
    {
        var plan = await Router([Metadata("explicit"), Metadata("clean")])
            .PlanAsync<IProviderMetadataCapability>(Request(
                ProviderCapabilityKind.Metadata,
                ["explicit", "clean"],
                policy: Policy(explicitContent: ProviderExplicitContentPolicy.PreferClean),
                states:
                [
                    new ProviderRouteProviderState("explicit", isExplicit: true),
                    new ProviderRouteProviderState("clean", isExplicit: false)
                ]));

        Assert.Equal(["clean", "explicit"], plan.Candidates.Select(item => item.Provider.Id));
    }

    [Fact]
    public async Task Plan_RejectsAnExpiredRequestBeforeAccountOrProviderRouting()
    {
        var accounts = new FakeAccountResolver();
        var router = Router([Metadata("spotify")], accounts);
        var request = Request(
            ProviderCapabilityKind.Metadata,
            ["spotify"],
            deadline: DateTimeOffset.UtcNow.AddMinutes(-1));

        await Assert.ThrowsAsync<TimeoutException>(() =>
            router.PlanAsync<IProviderMetadataCapability>(request));
        Assert.Equal(0, accounts.CallCount);
    }

    [Fact]
    public async Task Plan_ManualSourcePinPreventsAutomaticProviderSwitching()
    {
        var router = Router([Streaming("deezer"), Streaming("qobuz")],
            identity: new FakeIdentityService(ProviderIdentityVerification.Verified, ProviderIdentityVerification.Pinned));
        var plan = await router.PlanAsync<IProviderStreamingCapability>(Request(ProviderCapabilityKind.Streaming,
            ["qobuz", "deezer"], source: Track("deezer", "pinned-track"),
            states: [new ProviderRouteProviderState("deezer", availableQualities: [ProviderAudioQuality.Lossless]),
                new ProviderRouteProviderState("qobuz", availableQualities: [ProviderAudioQuality.Lossless])]));
        Assert.Equal("deezer", Assert.Single(plan.Candidates).Provider.Id);
        Assert.Contains(plan.Decision.Candidates, candidate => candidate.ProviderId == "qobuz" &&
            candidate.ReasonCode == "manual-source-pinned");
    }

    [Theory]
    [InlineData("automatic-suggestion")]
    [InlineData("manual-released")]
    [InlineData("manual-replaced")]
    public async Task Plan_DoesNotReviveTentativeOrReleasedAlternatives(string method)
    {
        var router = Router([Metadata("deezer"), Metadata("qobuz")],
            identity: new FakeIdentityService(ProviderIdentityVerification.Verified, targetMethod: method));
        var plan = await router.PlanAsync<IProviderMetadataCapability>(Request(ProviderCapabilityKind.Metadata,
            ["deezer", "qobuz"], source: Track("deezer", "track")));
        Assert.Equal("deezer", Assert.Single(plan.Candidates).Provider.Id);
        Assert.Contains(plan.Decision.Candidates, candidate => candidate.ProviderId == "qobuz" &&
            candidate.ReasonCode == "verified-identity-required");
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task AccountRevision_OnlyCurrentObservationsCanBlockRouting(long observedRevision, bool expectedCandidate)
    {
        var user = Guid.CreateVersion7();
        var account = Account("fixture", user, revision: 2);
        var router = Router([Metadata("fixture", ProviderAccountRequirement.Required, [ProviderAccountScope.Personal])],
            new FakeAccountResolver(new Dictionary<string, ProviderRouteAccountResolution> { ["fixture"] = new(account, 2) }),
            new FakeHealthSource(new Dictionary<string, ProviderRouteHealthSnapshot>
            { ["fixture"] = new(ProviderRouteHealthState.Unauthorized, true, observedRevision) }));
        var plan = await router.PlanAsync<IProviderMetadataCapability>(Request(ProviderCapabilityKind.Metadata, ["fixture"], actor: Actor(user)));
        Assert.Equal(expectedCandidate ? 1 : 0, plan.Candidates.Count);
        if (!expectedCandidate) Assert.Equal("circuit-open", Assert.Single(plan.Decision.Candidates).ReasonCode);
    }

    private static ProviderRouter Router(
        IEnumerable<ProviderRegistration> registrations,
        IProviderRouteAccountResolver? accounts = null,
        IProviderRouteHealthSource? health = null,
        IProviderRouteSidecarSource? sidecars = null,
        ITrackIdentityService? identity = null) => new(
        new ProviderRegistry(registrations),
        accounts ?? new FakeAccountResolver(),
        health ?? new FakeHealthSource(),
        sidecars ?? new FakeSidecarSource(),
        identity ?? new FakeIdentityService(ProviderIdentityVerification.Verified));

    private static ProviderRegistration Metadata(
        string providerId,
        ProviderAccountRequirement requirement = ProviderAccountRequirement.None,
        IEnumerable<ProviderAccountScope>? scopes = null,
        string? sidecar = null)
    {
        var capability = new ProviderCapabilityDescriptor(
            ProviderCapabilityKind.Metadata,
            ProviderCapabilitySupportState.Supported,
            requirement,
            "1.0",
            ["searchTracks", "getTrack"],
            scopes,
            sidecar);
        return Registration(providerId, capability, new FakeMetadataCapability(providerId));
    }

    private static ProviderRegistration Streaming(string providerId)
    {
        var capability = new ProviderCapabilityDescriptor(
            ProviderCapabilityKind.Streaming,
            ProviderCapabilitySupportState.Supported,
            ProviderAccountRequirement.None,
            "1.0",
            ["getStreamLease"]);
        return Registration(providerId, capability, new FakeStreamingCapability(providerId));
    }

    private static ProviderRegistration Download(string providerId)
    {
        var capability = new ProviderCapabilityDescriptor(
            ProviderCapabilityKind.Download,
            ProviderCapabilitySupportState.Supported,
            ProviderAccountRequirement.None,
            "1.0",
            ["checkAvailability", "download"]);
        return Registration(providerId, capability, new FakeDownloadCapability(providerId));
    }

    private static ProviderRegistration Registration(
        string providerId,
        ProviderCapabilityDescriptor capability,
        IProviderCapability implementation) => new(
        new ProviderDescriptor(
            providerId,
            providerId,
            $"{providerId} fake provider",
            ProviderOrigin.BuiltIn,
            "1",
            "1.0",
            [capability],
            new ProviderPermissionDescriptor()),
        [implementation]);

    private static ProviderRouteRequest Request(
        ProviderCapabilityKind capability,
        IEnumerable<string> priority,
        ProviderActorContext? actor = null,
        ProviderExecutionPolicy? policy = null,
        IEnumerable<ProviderRouteProviderState>? states = null,
        ProviderExternalResourceId? source = null,
        DateTimeOffset? deadline = null,
        string? idempotencyKey = null) => new(
        capability,
        actor ?? Actor(Guid.CreateVersion7()),
        policy ?? Policy(),
        "router-test",
        "router-correlation",
        deadline ?? DateTimeOffset.UtcNow.AddMinutes(1),
        priority,
        states,
        sourceTrackId: source,
        idempotencyKey: idempotencyKey);

    private static ProviderExecutionPolicy Policy(
        ProviderAudioQuality minimum = ProviderAudioQuality.Any,
        IEnumerable<string>? allowedProviders = null,
        ProviderExplicitContentPolicy explicitContent = ProviderExplicitContentPolicy.Allow) => new(
        new ProviderQualityPolicy(minimum, ProviderAudioQuality.HighResolution, allowTranscode: false),
        explicitContent,
        allowFallback: true,
        allowSharedAccount: true,
        allowManagedDownloads: true,
        allowedProviders);

    private static ProviderActorContext Actor(Guid userId) => new(
        ProviderActorKind.User,
        userId,
        new ProviderBackendPrincipal("jellyfin", "main", userId.ToString("N")));

    private static ProviderAccountContext Account(
        string providerId,
        Guid userId,
        long revision = 1) => new(
        Guid.CreateVersion7(),
        providerId,
        ProviderAccountScope.Personal,
        revision,
        ownerUserId: userId);

    private static ProviderExternalResourceId Track(string providerId, string value) =>
        new(providerId, ProviderResourceKind.Track, value);

    private sealed class FakeAccountResolver(
        IReadOnlyDictionary<string, ProviderRouteAccountResolution>? resolutions = null)
        : IProviderRouteAccountResolver
    {
        private readonly IReadOnlyDictionary<string, ProviderRouteAccountResolution> _resolutions =
            resolutions ?? new Dictionary<string, ProviderRouteAccountResolution>();

        public int CallCount { get; private set; }

        public List<ProviderRouteAccountRequest> Requests { get; } = [];

        public Task<ProviderRouteAccountResolution?> ResolveAsync(
            ProviderRouteAccountRequest request,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            Requests.Add(request);
            return Task.FromResult(_resolutions.GetValueOrDefault(request.ProviderId));
        }
    }

    private sealed class FakeHealthSource(
        IReadOnlyDictionary<string, ProviderRouteHealthSnapshot>? snapshots = null)
        : IProviderRouteHealthSource
    {
        private readonly IReadOnlyDictionary<string, ProviderRouteHealthSnapshot> _snapshots =
            snapshots ?? new Dictionary<string, ProviderRouteHealthSnapshot>();

        public ProviderRouteHealthSnapshot Get(
            string providerId,
            Guid? providerAccountId,
            ProviderCapabilityKind capability) =>
            _snapshots.GetValueOrDefault(providerId) ??
            new ProviderRouteHealthSnapshot(ProviderRouteHealthState.Unknown, CircuitOpen: false);
    }

    private sealed class FakeSidecarSource(IEnumerable<string>? ready = null) : IProviderRouteSidecarSource
    {
        private readonly HashSet<string> _ready = new(ready ?? [], StringComparer.Ordinal);

        public bool IsReady(string dependencyId) => _ready.Contains(dependencyId);
    }

    private sealed class FakeIdentityService(ProviderIdentityVerification verification,
        ProviderIdentityVerification? sourceVerification = null, string targetMethod = "test-fixture",
        IReadOnlySet<string>? unlinkedTargets = null, Func<ProviderExternalResourceId, TrackIdentityResolution?>? links = null,
        Guid? sourceRecording = null) : ITrackIdentityService
    {
        public List<(string Source, string Target)> Translations { get; } = [];

        public Task<CanonicalRecordingCreationResult> CreateRecordingAsync(
            ProviderActorContext actor,
            string correlationId,
            string? isrc = null,
            string? musicBrainzRecordingId = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<CanonicalRecordingCreationResult> CreateRecordingAsync(
            ProviderActorContext actor, string correlationId, string? isrc, string? musicBrainzRecordingId,
            string publicId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<CanonicalRecordingIdentity?> ResolveRecordingAsync(
            ProviderActorContext actor, string publicId, CancellationToken cancellationToken = default) =>
            Task.FromResult<CanonicalRecordingIdentity?>(null);

        public Task<IReadOnlyDictionary<string, CanonicalRecordingIdentity?>> ResolveRecordingsAsync(
            ProviderActorContext actor, IReadOnlyCollection<string> publicIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, CanonicalRecordingIdentity?>>(publicIds
                .Distinct(StringComparer.Ordinal).ToDictionary(item => item, _ => (CanonicalRecordingIdentity?)null));

        public Task<TrackIdentityResolution?> ResolveTargetAsync(
            ProviderExecutionContext executionContext, Guid recordingId, ProviderTrackIdentityTarget target,
            CancellationToken cancellationToken = default) => Task.FromResult<TrackIdentityResolution?>(null);

        public Task<CanonicalRecordingIdentity> MergeRecordingsAsync(
            ProviderActorContext actor, Guid firstId, Guid secondId, string correlationId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<Guid> RememberSourceAsync(ProviderExecutionContext context, ProviderExternalResourceId externalId,
            string publicId, ProviderIdentityScope scope, string? isrc = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CanonicalRecordingIdentity> EnrichRecordingAsync(ProviderActorContext actor, Guid recordingId,
            string expectedIsrc, string musicBrainzId, IReadOnlyCollection<string> isrcs, string correlationId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<int> AddExactAliasesAsync(ProviderExecutionContext context, ProviderExternalResourceId source,
            IReadOnlyList<ProviderExternalResourceId> aliases, string verificationMethod = "odesli-link",
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<TrackIdentityLinkResult> LinkAsync(
            ProviderExecutionContext executionContext,
            TrackIdentityLinkRequest request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<TrackIdentityResolution?> ResolveAsync(
            ProviderExecutionContext executionContext,
            ProviderExternalResourceId externalId,
            CancellationToken cancellationToken = default) => Task.FromResult(links?.Invoke(externalId));

        public Task<IReadOnlyList<TrackIdentityResolution?>> ResolveManyAsync(
            IReadOnlyList<TrackIdentityLookup> lookups,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<TrackIdentityTranslationResult> TranslateAsync(
            ProviderExecutionContext sourceContext,
            ProviderExternalResourceId sourceId,
            ProviderExecutionContext targetContext,
            ProviderTrackIdentityTarget target,
            CancellationToken cancellationToken = default)
        {
            Translations.Add((sourceContext.ProviderId, targetContext.ProviderId));
            if (unlinkedTargets?.Contains(target.ProviderId) == true)
                return Task.FromResult(new TrackIdentityTranslationResult(TrackIdentityTranslationStatus.TargetNotLinked, sourceRecording,
                    sourceRecording is { } recording ? Link(recording, sourceId, ProviderIdentityVerification.Verified, "test-fixture") : null, null));
            var targetId = Track(target.ProviderId, $"{target.ProviderId}-verified-target");
            var resolution = new TrackIdentityResolution(
                Guid.CreateVersion7(),
                Guid.CreateVersion7(),
                targetId,
                ProviderIdentityScope.Catalog,
                null,
                verification,
                targetMethod,
                1);
            return Task.FromResult(new TrackIdentityTranslationResult(
                TrackIdentityTranslationStatus.Translated,
                resolution.CanonicalRecordingId,
                sourceVerification == null ? null : resolution with { ExternalId = sourceId, Verification = sourceVerification.Value },
                resolution));
        }
    }

    private sealed class FakeMetadataCapability(string providerId) : IProviderMetadataCapability
    {
        public string ProviderId { get; } = providerId;
        public ProviderCapabilityKind Capability => ProviderCapabilityKind.Metadata;

        public Task<ProviderOutcome<ProviderPage<ProviderTrackMetadata>>> SearchTracksAsync(
            ProviderExecutionContext context, ProviderMetadataSearchRequest request) => throw new NotSupportedException();
        public Task<ProviderOutcome<ProviderTrackMetadata>> GetTrackAsync(
            ProviderExecutionContext context, ProviderTrackLookupRequest request) => throw new NotSupportedException();
        public Task<ProviderOutcome<ProviderTrackMetadata>> LookupByIsrcAsync(
            ProviderExecutionContext context, ProviderIsrcLookupRequest request) => throw new NotSupportedException();
        public Task<ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>> SearchAlbumsAsync(
            ProviderExecutionContext context, ProviderMetadataSearchRequest request) => throw new NotSupportedException();
        public Task<ProviderOutcome<ProviderAlbumMetadata>> GetAlbumAsync(
            ProviderExecutionContext context, ProviderAlbumLookupRequest request) => throw new NotSupportedException();
        public Task<ProviderOutcome<ProviderPage<ProviderArtistMetadata>>> SearchArtistsAsync(
            ProviderExecutionContext context, ProviderMetadataSearchRequest request) => throw new NotSupportedException();
        public Task<ProviderOutcome<ProviderArtistMetadata>> GetArtistAsync(
            ProviderExecutionContext context, ProviderArtistLookupRequest request) => throw new NotSupportedException();
    }

    private sealed class FakeStreamingCapability(string providerId) : IProviderStreamingCapability
    {
        public string ProviderId { get; } = providerId;
        public ProviderCapabilityKind Capability => ProviderCapabilityKind.Streaming;

        public Task<ProviderOutcome<ProviderStreamLease>> GetStreamLeaseAsync(
            ProviderExecutionContext context, ProviderStreamLeaseRequest request) => throw new NotSupportedException();
        public Task<ProviderOutcome<ProviderStreamProbeResult>> ProbeStreamAsync(
            ProviderExecutionContext context, ProviderStreamLeaseRequest request) => throw new NotSupportedException();
    }

    private sealed class FakeDownloadCapability(string providerId) : IProviderDownloadCapability
    {
        public string ProviderId { get; } = providerId;
        public ProviderCapabilityKind Capability => ProviderCapabilityKind.Download;

        public Task<ProviderOutcome<ProviderDownloadAvailability>> CheckAvailabilityAsync(
            ProviderExecutionContext context,
            ProviderDownloadAvailabilityRequest request) => throw new NotSupportedException();

        public Task<ProviderOutcome<ProviderDownloadedArtifact>> DownloadAsync(
            ProviderExecutionContext context,
            ProviderDownloadRequest request,
            IProgress<ProviderDownloadProgress>? progress = null) => throw new NotSupportedException();
    }
}
