using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Routing;
using allstarr.Core.Storage;

namespace allstarr.Tests;

// A song's id at one source of a service is its id at every source of that service: the built-in Deezer's 123 is the
// Deezer extension's deezer:123. Playback may use the other source without a stored link.
public sealed partial class ProviderRouterTests
{
    [Theory]
    [InlineData("spotiflac-deezer", "deezer:123", "deezer", "123")]
    [InlineData("deezer", "123", "spotiflac-deezer", "deezer:123")]
    [InlineData("spotiflac-qobuz-web", "qobuz:77", "qobuz", "77")]
    [InlineData("qobuz", "77", "spotiflac-qobuz-web", "qobuz:77")]
    [InlineData("spotiflac-tidal-web", "tidal:5", "tidal", "5")]
    public async Task Streaming_UsesTheSameServicesOtherSourceWithoutAStoredLink(string source, string id, string other, string expected)
    {
        var router = Router([Streaming(source), Streaming(other)],
            identity: new FakeIdentityService(ProviderIdentityVerification.Verified, unlinkedTargets: new HashSet<string> { other }));

        var plan = await router.PlanAsync<IProviderStreamingCapability>(Request(ProviderCapabilityKind.Streaming,
            [source, other], states: Playable(source, other), source: Track(source, id)));

        Assert.Equal([source, other], plan.Candidates.Select(candidate => candidate.Provider.Id));
        Assert.Equal(expected, plan.Candidates[1].TrackId!.Value);
        Assert.Contains(plan.Decision.Candidates, item => item.ProviderId == other && item.Status == ProviderRouteDecisionStatus.Accepted);
    }

    // The requested source is paused, so only its twin can play the song; the listener's order still decides between
    // the twin and an unrelated source.
    [Fact]
    public async Task Streaming_APausedSourcesTwinKeepsItsPlaceInTheListenersOrder()
    {
        var router = Router([Streaming("spotiflac-deezer"), Streaming("qobuz"), Streaming("deezer")],
            health: new FakeHealthSource(new Dictionary<string, ProviderRouteHealthSnapshot>
            {
                ["spotiflac-deezer"] = new(ProviderRouteHealthState.Unknown, CircuitOpen: true)
            }),
            identity: new FakeIdentityService(ProviderIdentityVerification.Verified, unlinkedTargets: new HashSet<string> { "deezer" }));

        var plan = await router.PlanAsync<IProviderStreamingCapability>(Request(ProviderCapabilityKind.Streaming,
            ["spotiflac-deezer", "deezer", "qobuz"], states: Playable("spotiflac-deezer", "deezer", "qobuz"),
            source: Track("spotiflac-deezer", "deezer:123")));

        Assert.Equal(["deezer", "qobuz"], plan.Candidates.Select(candidate => candidate.Provider.Id));
        Assert.Equal("123", plan.Candidates[0].TrackId!.Value);
        Assert.Equal("circuit-open", plan.Decision.Candidates.Single(item => item.ProviderId == "spotiflac-deezer").ReasonCode);
    }

    // A different service, an unknown spelling or another capability is never guessed.
    [Fact]
    public async Task Streaming_NeverGuessesAnIdForAnotherServiceOrCapability()
    {
        var unlinked = new HashSet<string> { "qobuz", "spotiflac-amazon", "deezer" };
        var router = Router([Streaming("spotiflac-deezer"), Streaming("qobuz"), Streaming("spotiflac-amazon")],
            identity: new FakeIdentityService(ProviderIdentityVerification.Verified, unlinkedTargets: unlinked));
        var plan = await router.PlanAsync<IProviderStreamingCapability>(Request(ProviderCapabilityKind.Streaming,
            ["spotiflac-deezer", "qobuz", "spotiflac-amazon"], states: Playable("spotiflac-deezer", "qobuz", "spotiflac-amazon"),
            source: Track("spotiflac-deezer", "deezer:123")));
        Assert.Equal(["spotiflac-deezer"], plan.Candidates.Select(candidate => candidate.Provider.Id));

        var metadata = Router([Metadata("spotiflac-deezer"), Metadata("deezer")],
            identity: new FakeIdentityService(ProviderIdentityVerification.Verified, unlinkedTargets: unlinked));
        var lookup = await metadata.PlanAsync<IProviderMetadataCapability>(Request(ProviderCapabilityKind.Metadata,
            ["spotiflac-deezer", "deezer"], source: Track("spotiflac-deezer", "deezer:123")));
        Assert.Equal(["spotiflac-deezer"], lookup.Candidates.Select(candidate => candidate.Provider.Id));
    }

    // A link the listener released or a suggestion nobody accepted is no missing link: the twin stays refused.
    [Fact]
    public async Task Streaming_AnUnverifiedLinkIsNotReplacedByTheSameServiceId()
    {
        var router = Router([Streaming("spotiflac-deezer"), Streaming("deezer")],
            identity: new FakeIdentityService(ProviderIdentityVerification.Unknown));
        var plan = await router.PlanAsync<IProviderStreamingCapability>(Request(ProviderCapabilityKind.Streaming,
            ["spotiflac-deezer", "deezer"], states: Playable("spotiflac-deezer", "deezer"), source: Track("spotiflac-deezer", "deezer:123")));
        Assert.Equal(["spotiflac-deezer"], plan.Candidates.Select(candidate => candidate.Provider.Id));
        Assert.Equal("verified-identity-required", plan.Decision.Candidates.Single(item => item.ProviderId == "deezer").ReasonCode);
    }

    // The id at the other source may carry a correction made by hand: released, replaced or given to another recording.
    // The shared spelling does not get round it. Automatic bookkeeping is no correction.
    [Theory]
    [InlineData("manual-released", false, false, false)]
    [InlineData("manual-replaced", false, false, false)]
    [InlineData("listener-choice", true, false, false)]
    [InlineData("listener-choice", true, true, true)]
    [InlineData("automatic-match", false, false, true)]
    public async Task Streaming_TheSameServiceIdRespectsACorrectionMadeByHand(string method, bool pinned, bool sameRecording, bool offered)
    {
        var recording = Guid.NewGuid();
        var router = Router([Streaming("spotiflac-deezer"), Streaming("deezer")],
            identity: new FakeIdentityService(ProviderIdentityVerification.Verified, unlinkedTargets: new HashSet<string> { "deezer" },
                sourceRecording: recording, links: id => Link(sameRecording ? recording : Guid.NewGuid(), id,
                    pinned ? ProviderIdentityVerification.Pinned : ProviderIdentityVerification.Verified, method)));

        var plan = await router.PlanAsync<IProviderStreamingCapability>(Request(ProviderCapabilityKind.Streaming,
            ["spotiflac-deezer", "deezer"], states: Playable("spotiflac-deezer", "deezer"), source: Track("spotiflac-deezer", "deezer:123")));

        Assert.Equal(offered ? ["spotiflac-deezer", "deezer"] : ["spotiflac-deezer"], plan.Candidates.Select(candidate => candidate.Provider.Id));
    }

    private static TrackIdentityResolution Link(Guid recording, ProviderExternalResourceId id, ProviderIdentityVerification verification,
        string method) => new(recording, Guid.CreateVersion7(), id, ProviderIdentityScope.Catalog, null, verification, method, 1);

    [Theory]
    [InlineData("spotiflac-deezer", "deezer:123", "deezer", "123")]
    [InlineData("deezer", "123", "spotiflac-deezer", "deezer:123")]
    [InlineData("deezer", "123", "qobuz", null)]
    [InlineData("deezer", "123", "deezer", null)]
    [InlineData("apple-music", "123", "spotiflac-apple-music", null)]
    [InlineData("spotiflac-deezer", "deezer:", "deezer", null)]
    [InlineData("allstarr", "123", "deezer", null)]
    public void ServiceCatalog_TranslatesOnlyKnownSpellings(string from, string id, string to, string? expected) =>
        Assert.Equal(expected, ServiceCatalog.SongIdFor(from, id, to));

    [Fact]
    public async Task StreamingFallback_ALastingFailureAtOneSourceStillAdvances()
    {
        var router = Router([Streaming("deezer"), Streaming("qobuz")]);
        var plan = await router.PlanAsync<IProviderStreamingCapability>(Request(ProviderCapabilityKind.Streaming, ["deezer", "qobuz"],
            states: Playable("deezer", "qobuz")));
        Assert.Equal(ProviderFallbackDisposition.Advance,
            router.EvaluateFallback(plan, 0, new(ProviderErrorKind.PermanentFailure)).Disposition);
    }

    private static ProviderRouteProviderState[] Playable(params string[] providers) =>
        providers.Select(provider => new ProviderRouteProviderState(provider, availableQualities: [ProviderAudioQuality.Lossless])).ToArray();
}
