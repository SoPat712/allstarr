using System.Text;
using allstarr.Core.Capabilities;
using allstarr.Core.Downloads;
using allstarr.Core.Operations;
using allstarr.Core.Routing;
using allstarr.Core.Storage;
using allstarr.Core.Settings;
using allstarr.Core.Matching;
using System.Collections.Immutable;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ManagedTrackDownloadBindingTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task CleanOnlyDownloadKeepsVerifiedCleanTracksEligible(int rating)
    {
        await using var fixture = await ProviderDownloadArtifactBindingTests.BindingFixture.CreateAsync(accountBound: true);
        var capability = new RecordingDownloadCapability(fixture.Resolver);
        var track = Track(fixture.ProviderId, "track");
        var plan = Plan(fixture, capability, track, track, Account(fixture, 0));
        var policies = new Mock<IEffectiveProviderPolicyResolver>();
        policies.Setup(item => item.ResolveForUserAsync(fixture.UserId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EffectiveProviderPolicySnapshot(ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty,
                ImmutableHashSet<string>.Empty, AudioQualityPolicy.DefaultStep, .07)
            { Preferences = new("CleanOnly") });
        var identities = new Mock<ITrackIdentityService>();
        identities.Setup(item => item.GetStoredSongsAsync(It.IsAny<ProviderActorContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new allstarr.Models.Domain.Song { ExternalProvider = fixture.ProviderId, ExternalId = "track", ExplicitContentLyrics = rating }]);
        var service = Service(fixture, capability, plan, policies.Object, identities.Object);
        Assert.True((await service.ExecuteAsync(Command(fixture, "recording-keep", "track"))).Succeeded);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(null)]
    public async Task CleanOnlyDownloadWithholdsExplicitAndUnknownTracksBeforePlanning(int? rating)
    {
        await using var fixture = await ProviderDownloadArtifactBindingTests.BindingFixture.CreateAsync(accountBound: true);
        var policies = new Mock<IEffectiveProviderPolicyResolver>();
        policies.Setup(item => item.ResolveForUserAsync(fixture.UserId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EffectiveProviderPolicySnapshot(ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty,
                ImmutableHashSet<string>.Empty, AudioQualityPolicy.DefaultStep, .07)
            { Preferences = new("CleanOnly") });
        var identities = new Mock<ITrackIdentityService>();
        identities.Setup(item => item.GetStoredSongsAsync(It.IsAny<ProviderActorContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new allstarr.Models.Domain.Song { ExternalProvider = fixture.ProviderId, ExternalId = "track", ExplicitContentLyrics = rating }]);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        var providers = new Mock<IProviderRegistry>(MockBehavior.Strict);
        providers.Setup(item => item.ResolveProviderId(It.IsAny<string>())).Returns<string>(id => id);
        var service = new ManagedTrackDownloadService(router.Object, providers.Object, fixture.Resolver,
            TestClock.Instance, NullLogger<ManagedTrackDownloadService>.Instance, policies.Object, identities: identities.Object);
        var result = await service.ExecuteAsync(Command(fixture, "recording-keep", "track"));
        Assert.False(result.Succeeded);
        Assert.Equal("managed_download_clean_required", result.ErrorCode);
        router.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(3, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(null, false)]
    public async Task CleanOnlyRecordingRouteDownloadsTheServicesStoredSongOnlyWhenItIsVerifiedClean(int? rating, bool downloads)
    {
        await using var fixture = await ProviderDownloadArtifactBindingTests.BindingFixture.CreateAsync(accountBound: true);
        var capability = new RecordingDownloadCapability(fixture.Resolver);
        var song = Track(fixture.ProviderId, "service-song");
        var identities = new Mock<ITrackIdentityService>(MockBehavior.Strict);
        identities.Setup(item => item.GetStoredSongsAsync(It.IsAny<ProviderActorContext>(), $"ext-{fixture.ProviderId}-song-service-song",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new allstarr.Models.Domain.Song { ExternalProvider = fixture.ProviderId, ExternalId = "service-song", ExplicitContentLyrics = rating }]);
        var catalogReads = 0;
        var service = Service(fixture, capability, Plan(fixture, capability, song, song, Account(fixture, 0)), CleanOnly(fixture),
            identities.Object, request =>
            {
                catalogReads++;
                return Catalog(fixture, request, null);
            });

        var result = await service.ExecuteAsync(RecordingCommand(fixture));

        Assert.Equal(downloads, result.Succeeded);
        Assert.Equal(0, catalogReads);
        Assert.Equal(downloads ? 1 : 0, capability.DownloadCalls);
        if (!downloads)
        {
            Assert.Equal("managed_download_clean_required", result.ErrorCode);
            Assert.Equal(0, capability.CheckAvailabilityCalls);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ASongNamedByAnOlderSpellingOfItsServiceDownloadsUnderTheRegisteredName(bool storedUnderAlias, bool cleanOnly)
    {
        const string alias = "older-service-name";
        await using var fixture = await ProviderDownloadArtifactBindingTests.BindingFixture.CreateAsync(accountBound: true);
        var capability = new RecordingDownloadCapability(fixture.Resolver);
        var song = Track(fixture.ProviderId, "track");
        var identities = new Mock<ITrackIdentityService>(MockBehavior.Strict);
        identities.Setup(item => item.GetStoredSongsAsync(It.IsAny<ProviderActorContext>(), $"ext-{fixture.ProviderId}-song-track",
            It.IsAny<CancellationToken>())).ReturnsAsync([new allstarr.Models.Domain.Song
            {
                ExternalProvider = storedUnderAlias ? alias : fixture.ProviderId,
                ExternalId = "track",
                ExplicitContentLyrics = 0
            }]);
        var service = Service(fixture, capability, Plan(fixture, capability, song, song, Account(fixture, 0)),
            cleanOnly ? CleanOnly(fixture) : null, identities.Object, alias: alias);

        var result = await service.ExecuteAsync(Command(fixture, "recording-keep", "track") with
        {
            ProviderId = alias,
            ProviderPriority = [alias, fixture.ProviderId]
        });

        Assert.True(result.Succeeded, result.ErrorCode);
        Assert.Equal(1, capability.DownloadCalls);
    }

    [Theory]
    [InlineData(false, null, true)]
    [InlineData(null, 0, true)]
    [InlineData(null, 3, true)]
    [InlineData(true, null, false)]
    [InlineData(false, 1, false)]
    [InlineData(null, 2, false)]
    [InlineData(null, null, false)]
    public async Task CleanOnlyRecordingRouteReadsTheServicesCatalogRatingBeforeDownloading(bool? isExplicit, int? rating, bool downloads)
    {
        await using var fixture = await ProviderDownloadArtifactBindingTests.BindingFixture.CreateAsync(accountBound: true);
        var capability = new RecordingDownloadCapability(fixture.Resolver);
        var song = Track(fixture.ProviderId, "service-song");
        var identities = new Mock<ITrackIdentityService>(MockBehavior.Strict);
        identities.Setup(item => item.GetStoredSongsAsync(It.IsAny<ProviderActorContext>(), $"ext-{fixture.ProviderId}-song-service-song",
            It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var metadata = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
        metadata.Setup(item => item.GetTrackAsync(It.IsAny<ProviderExecutionContext>(), It.Is<ProviderTrackLookupRequest>(request => request.Id == song)))
            .ReturnsAsync(ProviderOutcome<ProviderTrackMetadata>.Success(new ProviderTrackMetadata(song, "Song", [new("Artist")],
                isExplicit: isExplicit, explicitContentLyrics: rating)));
        var service = Service(fixture, capability, Plan(fixture, capability, song, song, Account(fixture, 0)), CleanOnly(fixture),
            identities.Object, request => Catalog(fixture, request, metadata.Object));

        var result = await service.ExecuteAsync(RecordingCommand(fixture));

        Assert.Equal(downloads, result.Succeeded);
        metadata.Verify(item => item.GetTrackAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderTrackLookupRequest>()), Times.Once);
        Assert.Equal(downloads ? 1 : 0, capability.DownloadCalls);
        if (!downloads)
        {
            Assert.Equal("managed_download_clean_required", result.ErrorCode);
            Assert.Equal(0, capability.CheckAvailabilityCalls);
        }
    }

    [Fact]
    public async Task CleanOnlyRecordingRouteSkipsAServiceWhoseCatalogCannotRateTheSong()
    {
        await using var fixture = await ProviderDownloadArtifactBindingTests.BindingFixture.CreateAsync(accountBound: true);
        var capability = new RecordingDownloadCapability(fixture.Resolver);
        var song = Track(fixture.ProviderId, "service-song");
        var identities = new Mock<ITrackIdentityService>();
        identities.Setup(item => item.GetStoredSongsAsync(It.IsAny<ProviderActorContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var service = Service(fixture, capability, Plan(fixture, capability, song, song, Account(fixture, 0)), CleanOnly(fixture),
            identities.Object, request => Catalog(fixture, request, null));

        var result = await service.ExecuteAsync(RecordingCommand(fixture));

        Assert.False(result.Succeeded);
        Assert.Equal("managed_download_clean_required", result.ErrorCode);
        Assert.Equal(0, capability.CheckAvailabilityCalls);
        Assert.Equal(0, capability.DownloadCalls);
    }

    [Fact]
    public async Task RecordingRouteForAListenerWithoutCleanOnlyDownloadsWithoutReadingARating()
    {
        await using var fixture = await ProviderDownloadArtifactBindingTests.BindingFixture.CreateAsync(accountBound: true);
        var capability = new RecordingDownloadCapability(fixture.Resolver);
        var song = Track(fixture.ProviderId, "service-song");
        var identities = new Mock<ITrackIdentityService>(MockBehavior.Strict);
        var service = Service(fixture, capability, Plan(fixture, capability, song, song, Account(fixture, 0)), identities: identities.Object);

        var result = await service.ExecuteAsync(RecordingCommand(fixture));

        Assert.True(result.Succeeded);
        Assert.Equal(1, capability.DownloadCalls);
        identities.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Promotion_RejectsVerifiedArtifactBelowItsRequestedFloor()
    {
        await using var fixture = await ProviderDownloadArtifactBindingTests.BindingFixture.CreateAsync(accountBound: true);
        var capability = new RecordingDownloadCapability(fixture.Resolver);
        var track = Track(fixture.ProviderId, "promotion-track");
        var plan = Plan(fixture, capability, track, track, Account(fixture, 0));
        var service = Service(fixture, capability, plan);
        var result = await service.ExecuteAsync(Command(fixture, "library-promotion", track.Value) with
        {
            RequestedQuality = ProviderAudioQuality.HighResolution,
            ProviderPriority = [fixture.ProviderId],
            AcceptArtifact = _ => false
        });
        Assert.False(result.Succeeded);
        Assert.Null(result.Artifact);
        Assert.Equal("managed_download_route_exhausted", result.ErrorCode);
    }

    [Theory]
    [InlineData("circuit-open", true)]
    [InlineData("verified-identity-required", false)]
    public async Task Promotion_WaitsForAServicePausedAfterRecentFailures(string reason, bool retry)
    {
        await using var fixture = await ProviderDownloadArtifactBindingTests.BindingFixture.CreateAsync(accountBound: true);
        var track = Track(fixture.ProviderId, "paused-track");
        var full = Plan(fixture, new RecordingDownloadCapability(fixture.Resolver), track, track, Account(fixture, 0));
        var empty = new ProviderRoutePlan<IProviderDownloadCapability>(full.Request, [], full.Decision with
        {
            SelectedProviderId = null,
            SelectedProviderAccountId = null,
            Candidates = [new(fixture.ProviderId, fixture.AccountId, ProviderRouteDecisionStatus.Rejected, reason, 0)]
        });
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderDownloadCapability>(It.IsAny<ProviderRouteRequest>())).ReturnsAsync(empty);
        var providers = new Mock<IProviderRegistry>(MockBehavior.Strict);
        providers.Setup(item => item.ResolveProviderId(It.IsAny<string>())).Returns<string>(id => id);
        providers.Setup(item => item.FindByCapability(ProviderCapabilityKind.Download, true)).Returns([Descriptor(fixture.ProviderId, true)]);
        var service = new ManagedTrackDownloadService(router.Object, providers.Object, fixture.Resolver, TestClock.Instance,
            NullLogger<ManagedTrackDownloadService>.Instance);
        var result = await service.ExecuteAsync(Command(fixture, "library-promotion", track.Value) with { ProviderPriority = [fixture.ProviderId] });
        Assert.False(result.Succeeded);
        Assert.Equal(retry, result.Retryable);
        Assert.Equal(retry ? "managed_download_provider_paused" : "managed_download_route_unavailable", result.ErrorCode);
    }

    [Fact]
    public async Task Execute_PersistsTheTranslatedCandidateTrackAndAccountRevision()
    {
        await using var fixture = await ProviderDownloadArtifactBindingTests.BindingFixture.CreateAsync(accountBound: true);
        var capability = new RecordingDownloadCapability(fixture.Resolver);
        var initialTrack = Track(fixture.ProviderId, "command-track");
        var candidateTrack = Track(fixture.ProviderId, "translated-track");
        var account = Account(fixture, revision: 0);
        var plan = Plan(fixture, capability, initialTrack, candidateTrack, account);
        var service = Service(fixture, capability, plan);

        var result = await service.ExecuteAsync(Command(fixture, "recording-keep", initialTrack.Value));

        Assert.True(result.Succeeded);
        Assert.NotNull(result.Artifact);
        Assert.Equal(candidateTrack.Value, result.Artifact!.SourceExternalTrackId);
        Assert.Equal(0L, result.Artifact.SourceAccountRevision);
        Assert.Equal([candidateTrack.Value, candidateTrack.Value], capability.RequestedTrackIds);

        var persisted = await fixture.FreshResolver().FindByJobAsync(fixture.JobId, fixture.ProviderId);
        Assert.NotNull(persisted);
        Assert.Equal(candidateTrack.Value, persisted!.SourceExternalTrackId);
        Assert.Equal(0L, persisted.SourceAccountRevision);
    }

    [Theory]
    [InlineData("account")]
    [InlineData("track")]
    [InlineData("revision")]
    public async Task Execute_RejectsPriorBindingMismatchWithoutDownloading(string mismatch)
    {
        await using var fixture = await ProviderDownloadArtifactBindingTests.BindingFixture.CreateAsync(accountBound: true);
        var (workspace, output) = await fixture.WriteArtifactAsync();
        var originalTrack = Track(fixture.ProviderId, "original-track");
        var prior = await fixture.Resolver.ResolveAsync(
            workspace.Reference,
            output,
            sourceTrack: originalTrack,
            sourceAccountRevision: 0);

        var capability = new RecordingDownloadCapability(fixture.Resolver);
        var candidateTrack = mismatch == "track"
            ? Track(fixture.ProviderId, "different-track")
            : originalTrack;
        var candidateAccount = mismatch == "account"
            ? new ProviderAccountContext(
                Guid.CreateVersion7(),
                fixture.ProviderId,
                ProviderAccountScope.Personal,
                0,
                ownerUserId: fixture.UserId)
            : Account(fixture, mismatch == "revision" ? 1 : 0);
        var plan = Plan(fixture, capability, originalTrack, candidateTrack, candidateAccount);
        var service = Service(fixture, capability, plan);

        var result = await service.ExecuteAsync(Command(fixture, "recording-keep", originalTrack.Value));

        Assert.False(result.Succeeded);
        Assert.Equal(mismatch == "revision" ? "managed_download_account_changed" : "managed_download_artifact_invalid", result.ErrorCode);
        Assert.Equal(mismatch == "revision", result.Retryable);
        Assert.Equal(0, capability.CheckAvailabilityCalls);
        Assert.Equal(0, capability.DownloadCalls);
        var persisted = await fixture.FreshResolver().FindByJobAsync(fixture.JobId, fixture.ProviderId);
        Assert.NotNull(persisted);
        Assert.Equal(prior.Id, persisted!.Id);
        Assert.Equal(prior.ContentSha256, persisted.ContentSha256);
        Assert.Equal(prior.Length, persisted.Length);
        Assert.Equal(originalTrack.Value, persisted.SourceExternalTrackId);
        Assert.Equal(0L, persisted.SourceAccountRevision);
    }

    [Fact]
    public async Task Execute_DeniesLegacyUnboundArtifactForKeptRouteButReusesItForFavoriteRoute()
    {
        await using var fixture = await ProviderDownloadArtifactBindingTests.BindingFixture.CreateAsync(accountBound: false);
        var (workspace, output) = await fixture.WriteArtifactAsync();
        var legacy = await fixture.Resolver.ResolveAsync(workspace.Reference, output);
        var capability = new RecordingDownloadCapability(fixture.Resolver);
        var track = Track(fixture.ProviderId, "legacy-track");
        var plan = Plan(fixture, capability, track, track, account: null);
        var service = Service(fixture, capability, plan);

        var denied = await service.ExecuteAsync(Command(fixture, "recording-keep", track.Value));
        var reused = await service.ExecuteAsync(Command(fixture, "favorite-download", track.Value));

        Assert.False(denied.Succeeded);
        Assert.Equal("managed_download_artifact_invalid", denied.ErrorCode);
        Assert.True(reused.Succeeded);
        Assert.NotNull(reused.Artifact);
        Assert.Equal(legacy.Id, reused.Artifact!.Id);
        Assert.Equal(0, capability.CheckAvailabilityCalls);
        Assert.Equal(0, capability.DownloadCalls);
    }

    private static ManagedTrackDownloadCommand Command(
        ProviderDownloadArtifactBindingTests.BindingFixture fixture,
        string routePurpose,
        string externalTrackId) =>
        new(
            fixture.UserId,
            fixture.JobId,
            fixture.ProviderId,
            externalTrackId,
            $"binding-correlation-{routePurpose}",
            $"binding-idempotency-{routePurpose}",
            0,
            routePurpose);

    private static ProviderAccountContext Account(
        ProviderDownloadArtifactBindingTests.BindingFixture fixture,
        long revision) =>
        new(
            fixture.AccountId!.Value,
            fixture.ProviderId,
            ProviderAccountScope.Personal,
            revision,
            ownerUserId: fixture.UserId);

    private static ProviderRoutePlan<IProviderDownloadCapability> Plan(
        ProviderDownloadArtifactBindingTests.BindingFixture fixture,
        RecordingDownloadCapability capability,
        ProviderExternalResourceId initialTrack,
        ProviderExternalResourceId candidateTrack,
        ProviderAccountContext? account)
    {
        var clock = TestClock.Instance;
        var actor = new ProviderActorContext(
            ProviderActorKind.SystemJob,
            null,
            durableJobId: fixture.JobId,
            actingForUserId: fixture.UserId);
        var policy = Policy();
        var request = new ProviderRouteRequest(
            ProviderCapabilityKind.Download,
            actor,
            policy,
            "managed-download-binding",
            "binding-plan-correlation",
            clock.UtcNow.AddHours(1),
            [fixture.ProviderId],
            [new ProviderRouteProviderState(
                fixture.ProviderId,
                availableQualities: Enum.GetValues<ProviderAudioQuality>())],
            initialTrack,
            "binding-plan-idempotency");
        var descriptor = Descriptor(fixture.ProviderId, account != null);
        var context = new ProviderExecutionContext(
            actor,
            fixture.ProviderId,
            account,
            policy,
            "managed-download-binding",
            "binding-plan-correlation",
            clock.UtcNow.AddHours(1),
            CancellationToken.None,
            "binding-plan-idempotency");
        var candidate = new ProviderRouteCandidate<IProviderDownloadCapability>(
            0,
            descriptor,
            descriptor.Capabilities.Single(item => item.Capability == ProviderCapabilityKind.Download),
            capability,
            context,
            candidateTrack);
        return new(
            request,
            [candidate],
            new ProviderRouteDecisionRecord(
                request.CorrelationId,
                request.Capability,
                fixture.ProviderId,
                account?.AccountId,
                [new ProviderRouteCandidateDecision(
                    fixture.ProviderId,
                    account?.AccountId,
                    ProviderRouteDecisionStatus.Accepted,
                    "selected",
                    0)]));
    }

    private static ManagedTrackDownloadService Service(
        ProviderDownloadArtifactBindingTests.BindingFixture fixture,
        RecordingDownloadCapability capability,
        ProviderRoutePlan<IProviderDownloadCapability> plan, IEffectiveProviderPolicyResolver? policies = null, ITrackIdentityService? identities = null,
        Func<ProviderRouteRequest, ProviderRoutePlan<IProviderMetadataCapability>>? catalog = null, IDownloadPacing? pacing = null, IProviderDownloadGuards? guards = null,
        string? alias = null)
    {
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.EvaluateFallback(It.IsAny<ProviderRoutePlan<IProviderDownloadCapability>>(), It.IsAny<int>(),
                It.IsAny<ProviderError>()))
            .Returns(new ProviderFallbackDecision<IProviderDownloadCapability>(ProviderFallbackDisposition.Exhausted, "exhausted", null));
        if (catalog != null)
            router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(It.IsAny<ProviderRouteRequest>()))
                .ReturnsAsync((ProviderRouteRequest request) => catalog(request));
        router.Setup(item => item.PlanAsync<IProviderDownloadCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) =>
            {
                Assert.True(request.Policy.AllowSharedAccount);
                if (policies != null)
                {
                    Assert.Equal(ProviderExplicitContentPolicy.CleanOnly, request.Policy.ExplicitContent);
                    Assert.False(request.ProviderStates[fixture.ProviderId].IsExplicit);
                }
                return plan;
            });
        var providers = new Mock<IProviderRegistry>(MockBehavior.Strict);
        providers.Setup(item => item.FindByCapability(ProviderCapabilityKind.Download, true))
            .Returns([Descriptor(fixture.ProviderId, plan.Candidates[0].Context.Account != null)]);
        providers.Setup(item => item.ResolveProviderId(It.IsAny<string>())).Returns<string>(id => id == alias ? fixture.ProviderId : id);
        return new ManagedTrackDownloadService(
            router.Object,
            providers.Object,
            fixture.Resolver,
            TestClock.Instance,
            NullLogger<ManagedTrackDownloadService>.Instance, policies, identities: identities, pacing: pacing, guards: guards);
    }

    private static IEffectiveProviderPolicyResolver CleanOnly(ProviderDownloadArtifactBindingTests.BindingFixture fixture)
    {
        var policies = new Mock<IEffectiveProviderPolicyResolver>();
        policies.Setup(item => item.ResolveForUserAsync(fixture.UserId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EffectiveProviderPolicySnapshot(ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty,
                ImmutableHashSet<string>.Empty, AudioQualityPolicy.DefaultStep, .07)
            { Preferences = new("CleanOnly") });
        return policies.Object;
    }

    // An add asks the router for the recording's own song on one service.
    private static ManagedTrackDownloadCommand RecordingCommand(ProviderDownloadArtifactBindingTests.BindingFixture fixture) =>
        Command(fixture, "library-promotion", Guid.NewGuid().ToString("D")) with
        {
            ProviderId = "allstarr",
            ProviderPriority = [fixture.ProviderId]
        };

    private static ProviderRoutePlan<IProviderMetadataCapability> Catalog(ProviderDownloadArtifactBindingTests.BindingFixture fixture,
        ProviderRouteRequest request, IProviderMetadataCapability? metadata)
    {
        Assert.Equal(ProviderCapabilityKind.Metadata, request.Capability);
        Assert.Equal(new[] { fixture.ProviderId }, request.ProviderPriority);
        var descriptor = new ProviderDescriptor(fixture.ProviderId, "Binding test provider", "Provider used to verify clean download ratings.",
            ProviderOrigin.BuiltIn, "1", "1.0",
            [new ProviderCapabilityDescriptor(ProviderCapabilityKind.Metadata, ProviderCapabilitySupportState.Supported,
                ProviderAccountRequirement.None, "1.0", ["getTrack"])],
            new ProviderPermissionDescriptor());
        var context = new ProviderExecutionContext(request.Actor, fixture.ProviderId, null, request.Policy, request.OperationId,
            request.CorrelationId, request.Deadline, CancellationToken.None);
        ProviderRouteCandidate<IProviderMetadataCapability>[] candidates = metadata == null ? [] :
            [new(0, descriptor, descriptor.Capabilities.Single(), metadata, context, request.SourceTrackId)];
        return new(request, candidates, new ProviderRouteDecisionRecord(request.CorrelationId, request.Capability,
            metadata == null ? null : fixture.ProviderId, null, []));
    }

    private static ProviderExecutionPolicy Policy() => new(
        new ProviderQualityPolicy(
            ProviderAudioQuality.Any,
            ProviderAudioQuality.HighResolution,
            allowTranscode: false),
        ProviderExplicitContentPolicy.Allow,
        allowFallback: true,
        allowSharedAccount: false,
        allowManagedDownloads: true);

    private static ProviderDescriptor Descriptor(string providerId, bool accountBound) => new(
        providerId,
        "Binding test provider",
        "Provider used to verify managed download source binding.",
        ProviderOrigin.BuiltIn,
        "1",
        "1.0",
        [new ProviderCapabilityDescriptor(
            ProviderCapabilityKind.Download,
            ProviderCapabilitySupportState.Supported,
            accountBound ? ProviderAccountRequirement.Optional : ProviderAccountRequirement.None,
            "1.0",
            ["checkAvailability", "download"],
            accountBound ? [ProviderAccountScope.Personal] : null)],
        new ProviderPermissionDescriptor());

    private static ProviderExternalResourceId Track(string provider, string value) =>
        new(provider, ProviderResourceKind.Track, value);

    private sealed class RecordingDownloadCapability(ProviderDownloadArtifactResolver resolver)
        : IProviderDownloadCapability
    {
        private static readonly byte[] Content = Encoding.UTF8.GetBytes("managed download binding fixture");

        public string ProviderId => "spotify";

        public ProviderCapabilityKind Capability => ProviderCapabilityKind.Download;

        public int CheckAvailabilityCalls { get; private set; }

        public int DownloadCalls { get; private set; }

        public List<string> RequestedTrackIds { get; } = [];

        public ProviderError? DownloadFailure { get; set; }

        public byte[]? Payload { get; set; }

        public ProviderError? AvailabilityFailure { get; set; }

        public Task<ProviderOutcome<ProviderDownloadAvailability>> CheckAvailabilityAsync(
            ProviderExecutionContext context,
            ProviderDownloadAvailabilityRequest request)
        {
            CheckAvailabilityCalls++;
            RequestedTrackIds.Add(request.TrackId.Value);
            if (AvailabilityFailure != null)
                return Task.FromResult(ProviderOutcome<ProviderDownloadAvailability>.Failure(AvailabilityFailure));
            return Task.FromResult(ProviderOutcome<ProviderDownloadAvailability>.Success(
                new ProviderDownloadAvailability(ProviderDownloadAvailabilityState.Available)));
        }

        public async Task<ProviderOutcome<ProviderDownloadedArtifact>> DownloadAsync(
            ProviderExecutionContext context,
            ProviderDownloadRequest request,
            IProgress<ProviderDownloadProgress>? progress = null)
        {
            DownloadCalls++;
            RequestedTrackIds.Add(request.TrackId.Value);
            if (DownloadFailure != null) return ProviderOutcome<ProviderDownloadedArtifact>.Failure(DownloadFailure);
            await using var content = new MemoryStream(Payload ?? Content, writable: false);
            var write = await resolver.WriteAsync(new ProviderDownloadArtifactWriteRequest(
                request.Workspace,
                request.DurableJobId,
                ProviderId,
                "track.flac",
                content,
                1024),
                context.CancellationToken);
            return ProviderOutcome<ProviderDownloadedArtifact>.Success(new ProviderDownloadedArtifact(
                write.ArtifactId,
                write.Sha256,
                write.SizeBytes,
                new ProviderMediaFormat(
                    "audio/flac",
                    "flac",
                    "flac",
                    1_411_000,
                    44_100,
                    16,
                    2),
                verified: true));
        }
    }

    private sealed class TestClock : IPlatformClock
    {
        public static TestClock Instance { get; } = new();

        public DateTimeOffset UtcNow { get; } = new(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);
    }
}
