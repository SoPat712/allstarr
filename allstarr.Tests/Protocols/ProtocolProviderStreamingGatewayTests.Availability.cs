using allstarr.Core.Caching;
using System.Collections.Immutable;
using System.Text.Json;
using allstarr.Core.Downloads;
using allstarr.Core.Extensions;
using allstarr.Services.Common;
using Microsoft.Extensions.Logging.Abstractions;
using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Routing;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.Extensions.Configuration;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolProviderStreamingGatewayTests
{
    [Fact]
    public async Task PlaybackSourceInspection_DoesNotDiscoverOrPersistNewRoutes()
    {
        var fixture = new AvailabilityFixture("pandora");
        Assert.Null(await fixture.Open(headOnly: true));
        fixture.VerifyLookups(0);
        Assert.Empty(fixture.Links);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlaybackSourceInspection_UsesKnownDownloadMediaWithoutPreparingAnArtifact(bool known)
    {
        // A service that learns a song's format only by fetching it still has the song: inspection answers with an
        // unknown format, judged when the song opens, rather than with no source at all.
        var fixture = new AvailabilityFixture("pandora") { Linked = true, ProbeMediaKnown = known };
        var opened = await fixture.Open(headOnly: true);
        Assert.NotNull(opened);
        using (opened.Response)
        {
            Assert.Equal("pandora", opened.ServingProviderId);
            Assert.Equal(known ? "flac" : "unknown", opened.Lease.Media.Codec);
            Assert.Equal(known ? "flac" : "unknown", opened.Lease.Media.Container);
        }
        fixture.VerifyInspection();
        Assert.Empty(fixture.Links);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlaybackSourceInspection_DownloadSourceWithoutTheSongHasNoSource(bool failed)
    {
        var fixture = new AvailabilityFixture("pandora") { Linked = true, ProbeAvailable = false, ProbeError = failed ? ProviderErrorKind.NotFound : null };
        Assert.Null(await fixture.Open(headOnly: true));
        fixture.VerifyInspection();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordingAvailability_EarlierMissDoesNotStarveMonochrome(bool transient)
    {
        var fixture = new AvailabilityFixture("pandora,monochrome", includeMonochrome: true);
        fixture.Resolve = _ => Task.FromResult(transient
            ? ProviderOutcome<ProviderRecordingAvailability>.Failure(new(ProviderErrorKind.TransientFailure))
            : ProviderOutcome<ProviderRecordingAvailability>.Success(new(null)));
        fixture.MonochromeResolve = _ => Task.FromResult(ProviderOutcome<ProviderRecordingAvailability>.Failure(new(ProviderErrorKind.TransientFailure)));
        Assert.Null(await fixture.Open());
        Assert.Equal(1, fixture.MonochromeLookups);
        fixture.MonochromeResolve = _ => Task.FromResult(ProviderOutcome<ProviderRecordingAvailability>.Success(
            new(new("monochrome", ProviderResourceKind.Track, "target-track"))));
        var stream = await fixture.Open();
        Assert.NotNull(stream);
        Assert.Equal("monochrome", stream.ServingProviderId);
        stream.Response.Dispose();
        // Both failed to answer the first time, so both are asked again, in the listener's order.
        fixture.VerifyLookups(transient ? 2 : 1);
        Assert.Equal(2, fixture.MonochromeLookups);
    }

    [Theory]
    [InlineData(ProviderErrorKind.TransientFailure, true)]
    [InlineData(ProviderErrorKind.NotFound, false)]
    public async Task RecordingAvailability_OnlyASourceThatAnsweredIsNotAskedAgain(ProviderErrorKind first, bool askedAgain)
    {
        var fixture = new AvailabilityFixture("pandora");
        var found = fixture.Resolve;
        fixture.Resolve = _ => Task.FromResult(ProviderOutcome<ProviderRecordingAvailability>.Failure(new(first)));
        Assert.Null(await fixture.Open());
        fixture.Resolve = found;
        var stream = await fixture.Open();
        Assert.Equal(askedAgain, stream != null);
        stream?.Response.Dispose();
        fixture.VerifyLookups(askedAgain ? 2 : 1);
    }

    // A song opened from an album's page at a service that lists songs but cannot play them here was never remembered.
    // With no other service to ask, nothing named it, and the source that finds songs by what they are was never asked.
    [Fact]
    public async Task RecordingAvailability_ASongOnlyEverListedIsNamedForTheSourceThatFindsSongsByWhatTheyAre()
    {
        var fixture = new AvailabilityFixture("qobuz,pandora", listedOnly: true);

        var stream = await fixture.OpenListed();

        Assert.NotNull(stream);
        Assert.Equal("pandora", stream.ServingProviderId);
        stream.Response.Dispose();
        Assert.Equal(1, fixture.Named);
        fixture.VerifyLookups(1);
    }

    [Fact]
    public async Task RecordingAvailability_EarlierFailureReachesWorkingMonochrome()
    {
        var fixture = new AvailabilityFixture("pandora,monochrome", includeMonochrome: true);
        fixture.Resolve = _ => Task.FromResult(ProviderOutcome<ProviderRecordingAvailability>.Failure(new(ProviderErrorKind.TransientFailure)));
        var stream = await fixture.Open();
        Assert.NotNull(stream);
        Assert.Equal("monochrome", stream.ServingProviderId);
        stream.Response.Dispose();
        fixture.VerifyLookups(1);
        Assert.Equal(1, fixture.MonochromeLookups);
    }

    [Fact]
    public async Task RecordingAvailability_MultipleSourcesShareOneLookupDeadline()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var fixture = new AvailabilityFixture("pandora,monochrome", clock: clock, includeMonochrome: true);
        DateTimeOffset? deadline = null;
        fixture.Resolve = context =>
        {
            deadline = context.Deadline;
            clock.Advance(TimeSpan.FromSeconds(4));
            return Task.FromResult(ProviderOutcome<ProviderRecordingAvailability>.Success(new(null)));
        };
        fixture.MonochromeResolve = context =>
        {
            Assert.Equal(deadline, context.Deadline);
            Assert.Equal(TimeSpan.FromSeconds(6), context.Deadline - clock.GetUtcNow());
            return Task.FromResult(ProviderOutcome<ProviderRecordingAvailability>.Success(new(null)));
        };
        Assert.Null(await fixture.Open());
        Assert.Equal(1, fixture.MonochromeLookups);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordingAvailability_SearchExtensionResolvesOnlyWithinStreamingOrder(bool inOrder)
    {
        var root = Path.Combine(Path.GetTempPath(), "allstarr-playback-availability", Guid.NewGuid().ToString("N"));
        try
        {
            const string source = """
                {"name":"fixture","version":"1.0.0","type":["metadata_provider","download_provider"],
                 "permissions":{"network":["media.example.test"]}}
                """;
            const string script = """
                var calls = 0;
                registerExtension({customSearch:function(){throw new Error('playback must not search');},
                  getTrack:function(id){return {id:id,name:String(calls),artists:'Artist'};},
                  checkAvailability:function(isrc,title,artist,options){
                    if (options.qobuz_id === 'source-track') calls++;
                    return {available:true,track_id:'target-track'};
                  },download:function(id,quality,path){return file.download('https://media.example.test/audio',path,{});}});
                """;
            var normalized = SpotiFlacExtensionCompatibility.NormalizeManifest(source, script);
            var manifest = ExtensionSdkV1.ParseManifest(normalized);
            var clients = new Mock<IHttpClientFactory>();
            clients.Setup(item => item.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new AvailabilityDownloadHandler()));
            var sandbox = new ExtensionSandbox(root, normalized, script, clients.Object, NullLogger.Instance,
                new ExtensionRuntimePermissionSet(new HashSet<string>(["https://media.example.test/"]),
                    new HashSet<string>(), new HashSet<string>()), Path.Combine(root, "runtime"));
            var options = new ProviderDownloadWorkspaceOptions { RootPath = Path.Combine(root, "workspaces"), MaximumArtifactBytes = 1024 };
            var store = new Mock<IProviderDownloadArtifactStore>(MockBehavior.Strict);
            store.Setup(item => item.GetWorkspaceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ProviderDownloadWorkspaceEntity?)null);
            var streaming = new ExtensionDownloadStreamingCapabilityAdapter(sandbox, manifest, null,
                new ProviderDownloadArtifactResolver(store.Object, options, audioVerifier: FixtureAudioVerifier.Instance), options);
            var fixture = new AvailabilityFixture(inOrder ? manifest.Id : "qobuz", implementation: streaming);

            var first = await fixture.Open();
            Assert.Equal(inOrder, first != null);
            if (first != null)
            {
                Assert.Equal(manifest.Id, first.ServingProviderId);
                first.Response.Dispose();
                using var second = (await fixture.Open())!.Response;
                var link = Assert.Single(fixture.Links);
                Assert.Equal("target-track", link.ExternalId.Value);
                Assert.Equal(ProviderIdentityVerification.Verified, link.Verification);
            }
            else Assert.Empty(fixture.Links);
            using var count = JsonDocument.Parse(sandbox.InvokeJson("getTrack", """{"id":"calls"}""")!);
            Assert.Equal(inOrder ? "1" : "0", count.RootElement.GetProperty("title").GetString());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(ProviderErrorKind.RateLimited)]
    [InlineData(ProviderErrorKind.TransientFailure)]
    public async Task MonochromeLookup_DoesNotCacheTemporaryFailureAsMissing(ProviderErrorKind kind)
    {
        var fixture = new AvailabilityFixture("monochrome", providerId: "monochrome");
        fixture.Resolve = _ => Task.FromResult(ProviderOutcome<ProviderRecordingAvailability>.Failure(
            new(kind, kind == ProviderErrorKind.RateLimited ? TimeSpan.FromSeconds(47) : null)));
        Assert.Null(await fixture.Open());
        Assert.Null(await fixture.Open());
        fixture.VerifyLookups(2);
    }

    [Fact]
    public async Task RecordingAvailability_AbsentStreamingOrderDoesNotResolve()
    {
        var fixture = new AvailabilityFixture("qobuz");
        Assert.Null(await fixture.Open());
        fixture.VerifyLookups(0);
    }

    [Fact]
    public async Task RecordingAvailability_EarlierVerifiedRouteDoesNotResolve()
    {
        var fixture = new AvailabilityFixture("qobuz,pandora", verifiedFirst: true);
        using var response = (await fixture.Open())!.Response;
        fixture.VerifyLookups(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordingAvailability_PersistsVerifiedMappingAndReusesIt(bool accountBound)
    {
        var fixture = new AvailabilityFixture("pandora", accountBound: accountBound);
        using var first = (await fixture.Open())!.Response;
        using var second = (await fixture.Open())!.Response;
        fixture.VerifyLookups(1);
        var link = Assert.Single(fixture.Links);
        Assert.Equal(fixture.RecordingId, link.CanonicalRecordingId);
        Assert.Equal("target-track", link.ExternalId.Value);
        Assert.Equal(ProviderIdentityVerification.Verified, link.Verification);
        Assert.Equal("availability", link.VerificationMethod);
        Assert.Equal(accountBound ? ProviderIdentityScope.Account : ProviderIdentityScope.Catalog, link.Scope);
    }

    [Theory]
    [InlineData("account")]
    [InlineData("policy")]
    [InlineData("manual")]
    [InlineData("health")]
    public async Task RecordingAvailability_RestrictedRoutesDoNotResolve(string restriction)
    {
        var fixture = new AvailabilityFixture("pandora", restriction: restriction);
        Assert.Null(await fixture.Open());
        fixture.VerifyLookups(0);
    }

    [Fact]
    public async Task RecordingAvailability_FirstRangeCanResolveAFreshSource()
    {
        var fixture = new AvailabilityFixture("pandora");
        using var response = (await fixture.Open("bytes=10-19"))!.Response;
        fixture.VerifyLookups(1);
    }

    [Fact]
    public async Task RecordingAvailability_ConflictingLinkDoesNotPlay()
    {
        var fixture = new AvailabilityFixture("pandora", conflict: true);
        Assert.Null(await fixture.Open());
        fixture.VerifyLookups(1);
        Assert.Single(fixture.Links);
    }

    [Fact]
    public async Task RecordingAvailability_ConcurrentRequestsShareLookup()
    {
        var fixture = new AvailabilityFixture("pandora");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Resolve = async context =>
        {
            started.SetResult();
            await release.Task.WaitAsync(context.CancellationToken);
            return ProviderOutcome<ProviderRecordingAvailability>.Success(new(new("pandora", ProviderResourceKind.Track, "target-track")));
        };
        var first = fixture.Open();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = fixture.Open();
        release.SetResult();
        foreach (var stream in await Task.WhenAll(first, second)) stream!.Response.Dispose();
        fixture.VerifyLookups(1);
        Assert.Single(fixture.Links);
    }

    [Fact]
    public async Task RecordingAvailability_MissCacheDoesNotHidePersistedMapping()
    {
        var fixture = new AvailabilityFixture("pandora");
        fixture.Resolve = _ => Task.FromResult(ProviderOutcome<ProviderRecordingAvailability>.Success(new(null)));
        Assert.Null(await fixture.Open());
        Assert.Null(await fixture.Open());
        fixture.VerifyLookups(1);
        fixture.Linked = true;
        using var response = (await fixture.Open())!.Response;
        fixture.VerifyLookups(1);
    }

    [Fact]
    public async Task RecordingAvailability_CallerCancellationStopsLookup()
    {
        var fixture = new AvailabilityFixture("pandora");
        using var cancellation = new CancellationTokenSource();
        fixture.Resolve = async context =>
        {
            cancellation.Cancel();
            await Task.Delay(Timeout.InfiniteTimeSpan, context.CancellationToken);
            return ProviderOutcome<ProviderRecordingAvailability>.Success(new(null));
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Open(cancellation: cancellation.Token));
        Assert.Empty(fixture.Links);
    }

    [Fact]
    public async Task RecordingAvailability_TimeoutPreservesMissAndBoundsDeadline()
    {
        var fixture = new AvailabilityFixture("pandora");
        fixture.Resolve = context =>
        {
            Assert.InRange(context.Deadline - DateTimeOffset.UtcNow, TimeSpan.Zero, TimeSpan.FromSeconds(10));
            Assert.True(context.Policy.AllowManagedDownloads);
            throw new TimeoutException();
        };
        Assert.Null(await fixture.Open());
        fixture.VerifyLookups(1);
        Assert.Empty(fixture.Links);
    }

    [Fact]
    public async Task RecordingAvailability_ExhaustedVerifiedRouteResolvesFallback()
    {
        var fixture = new AvailabilityFixture("qobuz,pandora", verifiedFirst: true,
            firstError: ProviderErrorKind.TransientFailure);
        var stream = await fixture.Open();
        Assert.NotNull(stream);
        Assert.Equal("pandora", stream.ServingProviderId);
        stream.Response.Dispose();
        fixture.VerifyLookups(1);
    }

    [Fact]
    public async Task RecordingAvailability_ForbiddenVerifiedRouteResolvesAnotherSource()
    {
        var fixture = new AvailabilityFixture("qobuz,pandora", verifiedFirst: true,
            firstError: ProviderErrorKind.Forbidden);
        var stream = await fixture.Open();
        using var response = Assert.IsType<ProtocolProviderStream>(stream).Response;
        Assert.Equal("pandora", stream.ServingProviderId);
        fixture.VerifyLookups(1);
    }

    [Fact]
    public async Task RecordingAvailability_AccountRevisionChangesExpireMiss()
    {
        var fixture = new AvailabilityFixture("pandora", accountBound: true);
        fixture.Resolve = _ => Task.FromResult(ProviderOutcome<ProviderRecordingAvailability>.Success(new(null)));
        Assert.Null(await fixture.Open());
        Assert.Null(await fixture.Open());
        fixture.VerifyLookups(1);
        fixture.AccountRevision++;
        Assert.Null(await fixture.Open());
        fixture.VerifyLookups(2);
    }

    [Fact]
    public async Task RecordingAvailability_ExplicitPolicyDenialDoesNotResolve()
    {
        var fixture = new AvailabilityFixture("pandora", explicitDenied: true);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Open());
        fixture.VerifyLookups(0);
    }

    [Fact]
    public async Task RecordingAvailability_LookupDeadlineUsesRemainingPlaybackBudget()
    {
        var fixture = new AvailabilityFixture("pandora");
        fixture.Resolve = context =>
        {
            Assert.InRange(context.Deadline - DateTimeOffset.UtcNow, TimeSpan.Zero, TimeSpan.FromSeconds(2));
            return Task.FromResult(ProviderOutcome<ProviderRecordingAvailability>.Success(new(null)));
        };
        Assert.Null(await fixture.Open(remaining: TimeSpan.FromSeconds(2)));
        fixture.VerifyLookups(1);
    }

    [Fact]
    public async Task RecordingAvailability_UserStreamingOrderExcludesRegistryAppend()
    {
        var fixture = new AvailabilityFixture("pandora", effectiveOrder: "qobuz");
        Assert.Null(await fixture.Open());
        fixture.VerifyLookups(0);
    }

    [Fact]
    public async Task RecordingAvailability_UnresponsiveLookupStopsAtTenSeconds()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var fixture = new AvailabilityFixture("pandora", clock: clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<ProviderOutcome<ProviderRecordingAvailability>>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observed = default;
        fixture.Resolve = context =>
        {
            observed = context.CancellationToken;
            started.SetResult();
            return release.Task;
        };
        var opening = fixture.Open();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Null(await opening.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(observed.IsCancellationRequested);
        release.SetResult(ProviderOutcome<ProviderRecordingAvailability>.Success(new(new("pandora", ProviderResourceKind.Track, "late-track"))));
        Assert.Empty(fixture.Links);
        fixture.VerifyLookups(1);
    }

    [Fact]
    public async Task RecordingAvailability_CancelledWaiterDoesNotCancelSharedLookup()
    {
        var fixture = new AvailabilityFixture("pandora");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Resolve = async context =>
        {
            started.SetResult();
            await release.Task.WaitAsync(context.CancellationToken);
            return ProviderOutcome<ProviderRecordingAvailability>.Success(new(new("pandora", ProviderResourceKind.Track, "target-track")));
        };
        var first = fixture.Open();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cancelled = new CancellationTokenSource();
        var second = fixture.Open(cancellation: cancelled.Token);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        release.SetResult();
        using var response = (await first)!.Response;
        fixture.VerifyLookups(1);
    }

    [Fact]
    public async Task RecordingAvailability_RequestedQualityChangesExpireMiss()
    {
        var fixture = new AvailabilityFixture("pandora");
        fixture.Resolve = _ => Task.FromResult(ProviderOutcome<ProviderRecordingAvailability>.Success(new(null)));
        Assert.Null(await fixture.Open(requestedQuality: ProviderAudioQuality.Any));
        Assert.Null(await fixture.Open(requestedQuality: ProviderAudioQuality.HighResolution));
        fixture.VerifyLookups(2);
    }

    [Fact]
    public async Task RecordingAvailability_SourceFoundDuringASlowLoneStartRacesIt()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lookupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var found = new TaskCompletionSource<ProviderOutcome<ProviderRecordingAvailability>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = new AvailabilityFixture("qobuz,pandora", verifiedFirst: true, effectiveOrder: "qobuz,pandora", clock: clock,
            firstStart: async context =>
            {
                firstStarted.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, context.CancellationToken); }
                catch (OperationCanceledException) { firstStopped.TrySetResult(); throw; }
                return ProviderOutcome<ProviderStreamLease>.Failure(new(ProviderErrorKind.Canceled));
            });
        fixture.Resolve = _ =>
        {
            lookupStarted.TrySetResult();
            return found.Task;
        };
        await fixture.RememberSongAsync("qobuz", "target-track");
        var opening = fixture.Open();
        await lookupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(200));
        clock.Advance(TimeSpan.FromMilliseconds(200));
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await clock.WaitForTimersAsync(TimeSpan.FromSeconds(2));
        clock.Advance(TimeSpan.FromSeconds(2));
        found.SetResult(ProviderOutcome<ProviderRecordingAvailability>.Success(new(new("pandora", ProviderResourceKind.Track, "target-track"))));
        var stream = await opening.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(stream);
        using var response = stream.Response;
        Assert.Equal("pandora", stream.ServingProviderId);
        await firstStopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(fixture.Links);
    }

    // SQLite answers its asynchronous calls before they return, so a slow database holds the thread that asks.
    [Fact]
    public async Task RecordingAvailability_ASlowDatabaseHoldsTheOnlyKnownSourceUpOnlyBriefly()
    {
        using var slow = new ManualResetEventSlim();
        var fixture = new AvailabilityFixture("qobuz,pandora", verifiedFirst: true) { HoldNoting = slow };
        await fixture.RememberSongAsync("qobuz", "target-track");
        try
        {
            using var response = (await Task.Run(() => fixture.Open()).WaitAsync(TimeSpan.FromSeconds(15)))!.Response;
            Assert.Empty(fixture.Links);
        }
        finally { slow.Set(); }
    }

    private sealed class AvailabilityDownloadHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = AudioResponse();
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private sealed class AvailabilityFixture
    {
        private readonly ProtocolProviderGateway gateway;
        private readonly ProtocolExecutionContext protocol = Context();
        private readonly Mock<IProviderDownloadStreamingCapability> download = new();
        private readonly TestMemoryApplicationCache cache = new();
        public Guid RecordingId { get; } = Guid.CreateVersion7();
        public List<TrackIdentityLinkRequest> Links { get; } = [];
        public bool Linked { get; set; }
        public ManualResetEventSlim? HoldNoting { get; set; }
        public bool ProbeMediaKnown { get; set; } = true;
        public bool ProbeAvailable { get; set; } = true;
        public ProviderErrorKind? ProbeError { get; set; }
        public long AccountRevision { get; set; } = 3;
        public int MonochromeLookups { get; private set; }
        /// <summary>How often the song only ever listed at its source was remembered from what is known about it.</summary>
        public int Named { get; private set; }
        public Func<ProviderExecutionContext, Task<ProviderOutcome<ProviderRecordingAvailability>>> MonochromeResolve { get; set; } =
            _ => Task.FromResult(ProviderOutcome<ProviderRecordingAvailability>.Success(new(new("monochrome", ProviderResourceKind.Track, "target-track"))));
        public Func<ProviderExecutionContext, Task<ProviderOutcome<ProviderRecordingAvailability>>> Resolve { get; set; } =
            _ => Task.FromResult(ProviderOutcome<ProviderRecordingAvailability>.Success(new(new("pandora", ProviderResourceKind.Track, "target-track"))));

        public AvailabilityFixture(string order, bool verifiedFirst = false, bool accountBound = false,
            string? restriction = null, bool conflict = false, ProviderErrorKind? firstError = null, bool explicitDenied = false, string? effectiveOrder = null, TimeProvider? clock = null,
            IProviderDownloadStreamingCapability? implementation = null, string providerId = "pandora", bool includeMonochrome = false,
            Func<ProviderExecutionContext, Task<ProviderOutcome<ProviderStreamLease>>>? firstStart = null, bool listedOnly = false)
        {
            var provider = implementation?.ProviderId ?? providerId;
            download.SetupGet(item => item.ProviderId).Returns(provider);
            download.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Streaming);
            download.SetupGet(item => item.SupportsRecordingAvailability).Returns(true);
            download.Setup(item => item.ResolveRecordingAsync(It.IsAny<ProviderExecutionContext>(),
                    It.IsAny<ProviderRecordingAvailabilityRequest>(), It.IsAny<ProviderAudioQuality>()))
                .Returns((ProviderExecutionContext context, ProviderRecordingAvailabilityRequest request, ProviderAudioQuality _) =>
                {
                    Assert.Equal(RecordingId.ToString("D"), request.SampleId);
                    Assert.Equal("Retained title", request.Title);
                    Assert.Equal("source-track", request.ProviderIds["qobuz"]);
                    return Resolve(context);
                });
            var lease = new ProviderStreamLease("lease", new Uri("https://media.example.test/track"),
                DateTimeOffset.UtcNow.AddMinutes(1), false, false, new("audio/flac", "flac", "flac"),
                ProviderStreamRetryBehavior.DoNotRetry, (_, _) => Task.FromResult(AudioResponse()));
            download.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()))
                .ReturnsAsync(ProviderOutcome<ProviderStreamLease>.Success(lease));
            download.Setup(item => item.ProbeStreamAsync(It.Is<ProviderExecutionContext>(context => context.IsReadOnly), It.IsAny<ProviderStreamLeaseRequest>()))
                .ReturnsAsync(() => ProbeError is { } probeError ? ProviderOutcome<ProviderStreamProbeResult>.Failure(new(probeError)) :
                    ProviderOutcome<ProviderStreamProbeResult>.Success(new(ProbeAvailable, DateTimeOffset.UtcNow,
                        ProbeMediaKnown ? new("audio/flac", "flac", "flac") : null)));
            var first = Capability("qobuz", firstError is { } error
                ? ProviderOutcome<ProviderStreamLease>.Failure(new(error)) : ProviderOutcome<ProviderStreamLease>.Success(lease));
            if (firstStart != null)
                first.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()))
                    .Returns((ProviderExecutionContext context, ProviderStreamLeaseRequest _) => firstStart(context));
            var streaming = new List<IProviderStreamingCapability> { first.Object, implementation ?? download.Object };
            if (includeMonochrome)
            {
                var monochrome = new Mock<IProviderDownloadStreamingCapability>();
                monochrome.SetupGet(item => item.ProviderId).Returns("monochrome");
                monochrome.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Streaming);
                monochrome.SetupGet(item => item.SupportsRecordingAvailability).Returns(true);
                monochrome.Setup(item => item.ResolveRecordingAsync(It.IsAny<ProviderExecutionContext>(),
                        It.IsAny<ProviderRecordingAvailabilityRequest>(), It.IsAny<ProviderAudioQuality>()))
                    .Returns((ProviderExecutionContext context, ProviderRecordingAvailabilityRequest _, ProviderAudioQuality _) =>
                    {
                        MonochromeLookups++;
                        return MonochromeResolve(context);
                    });
                monochrome.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()))
                    .ReturnsAsync(ProviderOutcome<ProviderStreamLease>.Success(lease));
                streaming.Add(monochrome.Object);
            }
            // The first source's own pages: it lists the song and says what it is, and plays nothing here.
            var pages = new Mock<IProviderMetadataCapability>();
            pages.SetupGet(item => item.ProviderId).Returns("qobuz");
            pages.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
            pages.Setup(item => item.GetTrackAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderTrackLookupRequest>()))
                .ReturnsAsync(ProviderOutcome<ProviderTrackMetadata>.Success(new(new("qobuz", ProviderResourceKind.Track, "source-track"),
                    "Retained title", [new ProviderArtistCredit("Artist")], duration: TimeSpan.FromSeconds(180), isrc: "USRC17607839", isExplicit: false)));
            bool Lists(IProviderStreamingCapability capability) => listedOnly && capability.ProviderId == "qobuz";
            var registry = new ProviderRegistry(streaming.Select(capability =>
                new ProviderRegistration(new ProviderDescriptor(capability.ProviderId, capability.ProviderId, "Test provider",
                    ProviderOrigin.BuiltIn, "1", "1",
                    [new ProviderCapabilityDescriptor(ProviderCapabilityKind.Streaming, ProviderCapabilitySupportState.Supported,
                        capability.ProviderId == provider && (accountBound || restriction == "account")
                            ? ProviderAccountRequirement.Required : ProviderAccountRequirement.None,
                        "1", ["getStreamLease"], capability.ProviderId == provider && (accountBound || restriction == "account")
                            ? [ProviderAccountScope.Personal] : []),
                        .. Lists(capability) ? new[] { new ProviderCapabilityDescriptor(ProviderCapabilityKind.Metadata,
                            ProviderCapabilitySupportState.Supported, ProviderAccountRequirement.None, "1", ["searchTracks", "getTrack"]) } : []],
                    new ProviderPermissionDescriptor()), Lists(capability) ? [capability, pages.Object] : [capability])));
            var identities = new Mock<ITrackIdentityService>();
            identities.Setup(item => item.ResolveTargetAsync(It.IsAny<ProviderExecutionContext>(), RecordingId,
                    It.IsAny<ProviderTrackIdentityTarget>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ProviderExecutionContext context, Guid _, ProviderTrackIdentityTarget target, CancellationToken _) =>
                    (target.ProviderId == provider && Linked && (!includeMonochrome || Links.Any(x => x.ExternalId.ProviderId == provider))) ||
                    target.ProviderId == "monochrome" && Links.Any(x => x.ExternalId.ProviderId == "monochrome") || target.ProviderId == "qobuz" && verifiedFirst
                        ? new(RecordingId, Guid.CreateVersion7(), new(target.ProviderId, ProviderResourceKind.Track, "target-track"),
                            context.Account == null ? ProviderIdentityScope.Catalog : ProviderIdentityScope.Account,
                            context.Account?.AccountId, ProviderIdentityVerification.Verified, "availability", 1) : null);
            identities.Setup(item => item.GetRecordingAvailabilityAsync(It.IsAny<ProviderExecutionContext>(),
                    It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(restriction == "manual" ? null : new ProviderRecordingAvailabilityRequest(RecordingId.ToString("D"), "Retained title", ["Artist"],
                    "USRC17607839", 180000, new Dictionary<string, string> { ["qobuz"] = "source-track" })
                { ExplicitContentLyrics = explicitDenied ? 1 : 0 });
            if (listedOnly)
            {
                var evidence = new ProviderRecordingAvailabilityRequest(RecordingId.ToString("D"), "Retained title", ["Artist"],
                    "USRC17607839", 180000, new Dictionary<string, string> { ["qobuz"] = "source-track" })
                { ExplicitContentLyrics = 0 };
                identities.Setup(item => item.GetRecordingAvailabilityAsync(It.IsAny<ProviderExecutionContext>(),
                        It.IsAny<string>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(() => Named == 0 ? null : evidence);
                identities.Setup(item => item.RememberSourceAsync(It.IsAny<ProviderExecutionContext>(),
                        It.Is<ProviderExternalResourceId>(track => track.ProviderId == "qobuz" && track.Value == "source-track"),
                        It.IsAny<string>(), It.IsAny<ProviderIdentityScope>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                    .Callback(() => Named++).ReturnsAsync(RecordingId);
                identities.Setup(item => item.TranslateAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderExternalResourceId>(),
                        It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderTrackIdentityTarget>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((ProviderExecutionContext _, ProviderExternalResourceId _, ProviderExecutionContext _,
                        ProviderTrackIdentityTarget target, CancellationToken _) =>
                        Links.FirstOrDefault(link => link.ExternalId.ProviderId == target.ProviderId) is { } link
                            ? new(TrackIdentityTranslationStatus.Translated, RecordingId, null, new(RecordingId, Guid.CreateVersion7(),
                                link.ExternalId, ProviderIdentityScope.Catalog, null, ProviderIdentityVerification.Verified, "availability", 1))
                            : new(Named == 0 ? TrackIdentityTranslationStatus.SourceNotLinked : TrackIdentityTranslationStatus.TargetNotLinked,
                                Named == 0 ? null : RecordingId, null, null));
            }
            identities.Setup(item => item.LinkAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<TrackIdentityLinkRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ProviderExecutionContext _, TrackIdentityLinkRequest request, CancellationToken _) =>
                {
                    Links.Add(request);
                    Linked = !conflict;
                    return new(conflict ? TrackIdentityLinkStatus.Conflict : TrackIdentityLinkStatus.Created, RecordingId,
                        Guid.CreateVersion7(), conflict ? Guid.CreateVersion7() : null);
                });
            identities.Setup(item => item.RememberPlaybackMetadataAsync(It.IsAny<ProviderExecutionContext>(),
                    It.IsAny<ProviderExternalResourceId>(), It.IsAny<Song>(), It.IsAny<CancellationToken>()))
                .Callback(() => HoldNoting?.Wait(CancellationToken.None)).Returns(Task.CompletedTask);
            var accounts = new Mock<IProviderRouteAccountResolver>();
            if (restriction == "account")
                accounts.Setup(item => item.ResolveAsync(It.IsAny<ProviderRouteAccountRequest>(), It.IsAny<CancellationToken>()))
                    .ThrowsAsync(new UnauthorizedAccessException());
            var health = new Mock<IProviderRouteHealthSource>();
            health.Setup(item => item.Get(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<ProviderCapabilityKind>()))
                .Returns(new ProviderRouteHealthSnapshot(ProviderRouteHealthState.Healthy, false));
            if (accountBound)
            {
                var accountId = Guid.CreateVersion7();
                accounts.Setup(item => item.ResolveAsync(It.IsAny<ProviderRouteAccountRequest>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(() => new ProviderRouteAccountResolution(new(accountId, provider, ProviderAccountScope.Personal,
                        AccountRevision, ownerUserId: protocol.RequireActor().EffectiveUserId), AccountRevision));
            }
            if (restriction == "health")
                health.Setup(item => item.Get(provider, It.IsAny<Guid?>(), ProviderCapabilityKind.Streaming))
                    .Returns(new ProviderRouteHealthSnapshot(ProviderRouteHealthState.Unavailable, false));
            if (listedOnly)
                health.Setup(item => item.Get("qobuz", It.IsAny<Guid?>(), ProviderCapabilityKind.Streaming))
                    .Returns(new ProviderRouteHealthSnapshot(ProviderRouteHealthState.Unavailable, false));
            var router = new ProviderRouter(registry, accounts.Object, health.Object, Mock.Of<IProviderRouteSidecarSource>(), identities.Object);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Providers:StreamingOrder"] = order,
                ["Providers:DownloadOrder"] = provider,
                ["Providers:MetadataOrder"] = provider,
                ["Providers:Disabled"] = restriction == "policy" ? provider : ""
            }).Build();
            if (explicitDenied || effectiveOrder != null)
                protocol = protocol with
                {
                    Policy = new(
                    ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty
                        .Add(ProviderCapabilityKind.Streaming, (effectiveOrder ?? provider).Split(',').ToImmutableArray()),
                    ImmutableHashSet<string>.Empty, "max", 0.07)
                    { UserId = protocol.RequireActor().EffectiveUserId, Preferences = new(explicitDenied ? "CleanOnly" : "All") }
                };
            gateway = new(router, registry, new HttpClientFactory(), configuration,
                applicationCache: cache, identities: identities.Object, timeProvider: clock, audioVerifier: FixtureAudioVerifier.Instance);
        }

        // Songs reach playback from search results, which leave their details in the cache.
        public Task RememberSongAsync(string provider, string externalId) => cache.SetStringAsync(
            CacheKeyBuilder.BuildProtocolMetadataKey(provider,
                JsonSerializer.Serialize(new { Actor = protocol.RequireActor(), AccountId = (Guid?)null, AccountRevision = (long?)null }),
                nameof(ProviderResourceKind.Track), externalId),
            JsonSerializer.Serialize(new Song { Title = "Retained title", Artist = "Artist", ExternalProvider = provider, ExternalId = externalId }));

        public Task<ProtocolProviderStream?> Open(string? range = null, CancellationToken cancellation = default,
            TimeSpan? remaining = null, ProviderAudioQuality requestedQuality = ProviderAudioQuality.Lossless, bool headOnly = false) =>
            gateway.OpenStreamAsync(new(protocol.Protocol, protocol.BackendInstanceId, protocol.VerifiedBackendPrincipalId,
                protocol.Principal, protocol.CorrelationId, remaining == null ? protocol.Deadline : DateTimeOffset.UtcNow + remaining.Value,
                cancellation, protocol.Client)
            { Policy = protocol.Policy, IsReadOnly = headOnly },
                "allstarr", RecordingId.ToString("D"), requestedQuality, range, headOnly);

        /// <summary>Plays the song by the id its own source listed it under, as an app does from an album's page.</summary>
        public Task<ProtocolProviderStream?> OpenListed() => gateway.OpenStreamAsync(protocol, "qobuz", "source-track",
            ProviderAudioQuality.Lossless, null, false);

        public void VerifyInspection()
        {
            download.Verify(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()), Times.Never);
            download.Verify(item => item.ProbeStreamAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()), Times.Once);
        }

        public void VerifyLookups(int count) => download.Verify(item => item.ResolveRecordingAsync(
            It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderRecordingAvailabilityRequest>(), It.IsAny<ProviderAudioQuality>()), Times.Exactly(count));
    }
}
