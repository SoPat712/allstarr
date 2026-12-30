using System.Collections.Immutable;
using System.Net;
using allstarr.Core.Capabilities;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using allstarr.Core.Routing;
using allstarr.Core.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Moq;

namespace allstarr.Tests;

public sealed partial class TrackIdentityServiceTests
{
    private sealed class ServiceAwayState
    {
        public bool PagesPaused, PagesFail, AudioSource, ServiceOff, OnlyByIsrc, SearchFails, FirstFoundFails, OwnAudioPlays, ChosenHangs;
        public bool? PageExplicit, OtherExplicit;
        public int PageReads;
        public TimeSpan Deadline = TimeSpan.FromMinutes(1);
        public readonly TaskCompletionSource ChosenArrives = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // One listing service ("spotify"; "tidal" when it also has audio, which then fails) and one source that plays ("qobuz").
    private async Task<(ProtocolProviderGateway Gateway, Func<ProtocolExecutionContext> Context)> ServiceAwayAsync(ServiceAwayState state,
        string? payload, string service, string filter = "All", Guid? listener = null, PlaybackDeliveryActivityStore? activity = null,
        ManagedTrackCacheService? cache = null)
    {
        var account = await SeedUserAccount(service, _userA);
        var user = listener ?? _userA;
        if (payload != null)
        {
            await using var db = await _factory.CreateDbContextAsync();
            db.ExternalMetadataSnapshots.Add(new()
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = _userA,
                ProviderAccountId = account.Id,
                ProviderId = service,
                ResourceKind = "track",
                ExternalIdHash = CanonicalCatalogKeys.Hash("shown"),
                SnapshotVersion = 1,
                Protocol = "jellyfin",
                BackendInstanceId = "fixture",
                BackendPrincipalId = _userA.ToString("N"),
                ProviderRevision = "1",
                PayloadJson = payload,
                PayloadSha256 = CanonicalCatalogKeys.Hash(payload),
                CorrelationId = "listing",
                RetrievedAt = _clock.UtcNow
            });
            await db.SaveChangesAsync();
        }
        var pages = new Mock<IProviderMetadataCapability>();
        pages.SetupGet(item => item.ProviderId).Returns(service);
        pages.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        pages.Setup(item => item.GetTrackAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderTrackLookupRequest>()))
            .ReturnsAsync(() =>
            {
                state.PageReads++;
                return state.PagesFail ? ProviderOutcome<ProviderTrackMetadata>.Failure(ProviderError.ServiceUnavailable())
                    : ProviderOutcome<ProviderTrackMetadata>.Success(new(new(service, ProviderResourceKind.Track, "shown"), "The Black Dog",
                        [new("Taylor Swift")], duration: TimeSpan.FromSeconds(238), isrc: "USUG12401028", isExplicit: state.PageExplicit,
                        explicitContentLyrics: state.PageExplicit is { } value ? value ? 1 : 0 : null));
            });
        var audio = new Mock<IProviderStreamingCapability>();
        audio.SetupGet(item => item.ProviderId).Returns(service);
        audio.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Streaming);
        audio.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()))
            .ReturnsAsync(() => state.OwnAudioPlays ? Playing() : ProviderOutcome<ProviderStreamLease>.Failure(ProviderError.ServiceUnavailable()));
        var streaming = new Mock<IProviderStreamingCapability>();
        streaming.SetupGet(item => item.ProviderId).Returns("qobuz");
        streaming.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Streaming);
        streaming.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()))
            .Returns(async (ProviderExecutionContext execution, ProviderStreamLeaseRequest request) =>
            {
                if (state.ChosenHangs && request.TrackId.Value == "chosen")
                    await (execution.NobodyWaits ? state.ChosenArrives.Task : Task.Delay(Timeout.Infinite, execution.CancellationToken));
                return Playing();
            });
        var found = new ProviderTrackMetadata(new("qobuz", ProviderResourceKind.Track, "found"), "The Black Dog", [new("Taylor Swift")],
            duration: TimeSpan.FromSeconds(238), isrc: "USUG12401028", isExplicit: state.OtherExplicit,
            explicitContentLyrics: state.OtherExplicit is { } marked ? marked ? 1 : 0 : null);
        var catalog = new Mock<IProviderMetadataCapability>();
        catalog.SetupGet(item => item.ProviderId).Returns("qobuz");
        catalog.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        catalog.Setup(item => item.GetTrackAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderTrackLookupRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderTrackMetadata>.Success(found));
        catalog.Setup(item => item.LookupByIsrcAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderIsrcLookupRequest>()))
            .ReturnsAsync(() => state.SearchFails ? ProviderOutcome<ProviderTrackMetadata>.Failure(ProviderError.ServiceUnavailable())
                : ProviderOutcome<ProviderTrackMetadata>.Success(found));
        catalog.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(() => state.SearchFails ? ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(ProviderError.ServiceUnavailable())
                : ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("qobuz", state.OnlyByIsrc ? [] : [found])));
        // Another source that has the song too, but cannot play it now.
        var failing = new Mock<IProviderStreamingCapability>();
        failing.SetupGet(item => item.ProviderId).Returns("deezer");
        failing.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Streaming);
        failing.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderStreamLease>.Failure(ProviderError.ServiceUnavailable()));
        var alsoFound = new ProviderTrackMetadata(new("deezer", ProviderResourceKind.Track, "also-found"), "The Black Dog", [new("Taylor Swift")],
            duration: TimeSpan.FromSeconds(238), isrc: "USUG12401028");
        var failingCatalog = new Mock<IProviderMetadataCapability>();
        failingCatalog.SetupGet(item => item.ProviderId).Returns("deezer");
        failingCatalog.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
        failingCatalog.Setup(item => item.GetTrackAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderTrackLookupRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderTrackMetadata>.Success(alsoFound));
        failingCatalog.Setup(item => item.LookupByIsrcAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderIsrcLookupRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderTrackMetadata>.Success(alsoFound));
        failingCatalog.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("deezer", [alsoFound])));
        static ProviderOutcome<ProviderStreamLease> Playing() => ProviderOutcome<ProviderStreamLease>.Success(new("lease",
            new Uri("https://media.example.test/track"), DateTimeOffset.UtcNow.AddMinutes(1), true, true, new("audio/flac", "flac", "flac"),
            ProviderStreamRetryBehavior.DoNotRetry, (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new ByteArrayContent([0x66, 0x4c, 0x61, 0x43]) })));
        static ProviderCapabilityDescriptor Descriptor(ProviderCapabilityKind kind, ProviderAccountRequirement requirement) =>
            new(kind, ProviderCapabilitySupportState.Supported, requirement, "1",
                kind == ProviderCapabilityKind.Metadata ? ["searchTracks", "getTrack", "lookupByIsrc"] : ["getStreamLease"],
                requirement == ProviderAccountRequirement.None ? [] : [ProviderAccountScope.Personal]);
        var own = state.AudioSource ? (IProviderCapability[])[pages.Object, audio.Object] : [pages.Object];
        var others = new List<(string Id, IProviderCapability[] Capabilities)> { ("qobuz", [streaming.Object, catalog.Object]) };
        if (state.FirstFoundFails) others.Insert(0, ("deezer", [failing.Object, failingCatalog.Object]));
        var registry = new ProviderRegistry([
            new ProviderRegistration(new(service, service, "Fixture", ProviderOrigin.BuiltIn, "1", "1",
                own.Select(item => Descriptor(item.Capability, ProviderAccountRequirement.Required)).ToArray(), new()), own),
            .. others.Select(other => new ProviderRegistration(new(other.Id, other.Id, "Fixture", ProviderOrigin.BuiltIn, "1", "1", [
                Descriptor(ProviderCapabilityKind.Streaming, ProviderAccountRequirement.None),
                Descriptor(ProviderCapabilityKind.Metadata, ProviderAccountRequirement.None)
            ], new()), other.Capabilities))]);
        var health = new Mock<IProviderRouteHealthSource>();
        health.Setup(item => item.Get(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<ProviderCapabilityKind>()))
            .Returns((string provider, Guid? _, ProviderCapabilityKind kind) => new ProviderRouteHealthSnapshot(ProviderRouteHealthState.Healthy,
                provider == service && kind == ProviderCapabilityKind.Metadata && state.PagesPaused));
        var accounts = new Mock<IProviderRouteAccountResolver>();
        accounts.Setup(item => item.ResolveAsync(It.IsAny<ProviderRouteAccountRequest>(), It.IsAny<CancellationToken>()))
            .Returns((ProviderRouteAccountRequest request, CancellationToken _) => request.Actor.EffectiveUserId != _userA
                ? throw new UnauthorizedAccessException()
                : Task.FromResult<ProviderRouteAccountResolution?>(request.ProviderId != service ? null : new(new(account.Id,
                    account.ProviderId, account.Scope, account.Revision, account.Enabled, account.OwnerUserId), account.Revision)));
        var router = new ProviderRouter(registry, accounts.Object, health.Object, Mock.Of<IProviderRouteSidecarSource>(), _service);
        var gateway = new ProtocolProviderGateway(router, registry, Mock.Of<IHttpClientFactory>(),
            new ConfigurationBuilder().AddInMemoryCollection([new("ProtocolExecution:SourceStartTimeoutSeconds", state.ChosenHangs ? "4" : "15")]).Build(),
            identities: _service, audioVerifier: FixtureAudioVerifier.Instance, playbackActivity: activity, managedTrackCache: cache);
        var order = ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty
            .Add(ProviderCapabilityKind.Streaming, [service, .. others.Select(other => other.Id)])
            .Add(ProviderCapabilityKind.Metadata, [service, .. others.Select(other => other.Id)]);
        return (gateway, () => new ProtocolExecutionContext(ProtocolKind.Jellyfin, "fixture", user.ToString("N"),
            new AllstarrPrincipal(user, "jellyfin", "fixture", user.ToString("N"), "User", false), "service-away",
            DateTimeOffset.UtcNow.Add(state.Deadline), default, new ProtocolClientDescriptor("client", "device"))
        {
            Policy = new(order, state.ServiceOff ? [service] : ImmutableHashSet<string>.Empty, AudioQualityPolicy.DefaultStep, 0.07)
            { UserId = user, Preferences = new(PlaybackStart: "Balanced", ExplicitFilter: filter) }
        });
    }

    private const string ListedSong = """{"Title":"The Black Dog","Artist":"Taylor Swift","Artists":["Taylor Swift"],"DurationMilliseconds":238000}""";

    private static async Task<string> ServiceAwayAnswerAsync(ProtocolProviderGateway gateway, ProtocolExecutionContext context, string service)
    {
        try
        {
            var http = new DefaultHttpContext();
            http.Request.Method = "GET";
            var result = await new ProviderStreamOpener(gateway, new ProtocolStreamingResponseAdapter())
                .OpenAsync(http, context, service, "shown", ProviderAudioQuality.Any);
            if (result is FileStreamResult audio)
            {
                await audio.FileStream.DisposeAsync();
                return $"plays from {http.Response.Headers["X-Allstarr-Provider"]}";
            }
            return ((ObjectResult)result).StatusCode is 503 ? "try again" : "not found";
        }
        catch (ProtocolProviderUnavailableException) { return "try again"; }
        catch (Exception error) { return error.GetType().Name; }
    }

    // The song's pages are paused for a moment. The other source is only found by the ISRC, which the listing lacks and the page has.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServiceAway_ASongStillPlaysOnceItsServiceAnswersAgain(bool pageFails)
    {
        var state = new ServiceAwayState { PagesPaused = !pageFails, PagesFail = pageFails, OnlyByIsrc = true };
        var (gateway, context) = await ServiceAwayAsync(state, ListedSong, "spotify");
        var first = await ServiceAwayAnswerAsync(gateway, context(), "spotify");
        state.PagesPaused = state.PagesFail = false;
        var second = await ServiceAwayAnswerAsync(gateway, context(), "spotify");
        Assert.True(first == "try again" && second == "plays from qobuz", $"while the service is away: {first}; after: {second}, page reads {state.PageReads}");
    }

    // Both the listing service and the source that could play it are away for a moment.
    [Fact]
    public async Task ServiceAway_TryAgainSurvivesWhenTheOtherSourceIsAwayToo()
    {
        var state = new ServiceAwayState { PagesPaused = true, SearchFails = true };
        var (gateway, context) = await ServiceAwayAsync(state, ListedSong, "spotify");
        var first = await ServiceAwayAnswerAsync(gateway, context(), "spotify");
        Assert.True(first == "try again", first);
    }

    // The service's audio fails, its pages answer. The listing lacks the ISRC that finds the song elsewhere.
    [Fact]
    public async Task ServiceAway_AFailingSourcesPageStillFindsTheSongByIsrc()
    {
        var state = new ServiceAwayState { AudioSource = true, OnlyByIsrc = true };
        var (gateway, context) = await ServiceAwayAsync(state, ListedSong, "tidal");
        var answer = await ServiceAwayAnswerAsync(gateway, context(), "tidal");
        Assert.True(answer == "plays from qobuz", $"{answer}, page reads {state.PageReads}");
    }

    // The song is known at one source, which is down. The first other source found has it and is down too; a third plays it.
    [Fact]
    public async Task ServiceAway_TheSearchGoesOnWhenTheFirstSourceItFindsIsDownToo()
    {
        var state = new ServiceAwayState { AudioSource = true, FirstFoundFails = true };
        var (gateway, context) = await ServiceAwayAsync(state, ListedSong, "tidal");
        var answer = await ServiceAwayAnswerAsync(gateway, context(), "tidal");
        Assert.True(answer == "plays from qobuz", answer);
    }

    // A clean-only listener: the service's page says explicit now, an old listing said clean or nothing.
    [Theory]
    [InlineData(0, true)]
    [InlineData(0, null)]
    [InlineData(0, false)]
    [InlineData(null, false)]
    public async Task ServiceAway_CleanOnlyKeepsRefusingWhatThePageCallsExplicit(int? listed, bool? other)
    {
        var state = new ServiceAwayState { PageExplicit = true, OtherExplicit = other };
        var payload = listed == null ? ListedSong : ListedSong.Replace("}", $",\"ExplicitContentLyrics\":{listed}}}");
        var (gateway, context) = await ServiceAwayAsync(state, payload, "spotify", "CleanOnly");
        var answer = await ServiceAwayAnswerAsync(gateway, context(), "spotify");
        Assert.True(!answer.StartsWith("plays", StringComparison.Ordinal), answer);
    }

    // Another listener's account and a switched-off service stay refused, paused or not.
    [Theory]
    [InlineData("other-listener", false)]
    [InlineData("other-listener", true)]
    [InlineData("switched-off", false)]
    [InlineData("switched-off", true)]
    public async Task ServiceAway_WhatWasRefusedStaysRefused(string refused, bool paused)
    {
        var state = new ServiceAwayState { PagesPaused = paused, ServiceOff = refused == "switched-off" };
        var (gateway, context) = await ServiceAwayAsync(state, ListedSong, "spotify", listener: refused == "other-listener" ? _userB : null);
        var answer = await ServiceAwayAnswerAsync(gateway, context(), "spotify");
        Assert.True(!answer.StartsWith("plays", StringComparison.Ordinal), answer);
        Assert.Equal(0, state.PageReads);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.False(db.ProviderTrackIdentities.Any(item => item.ProviderId == "spotify"));
    }
}
