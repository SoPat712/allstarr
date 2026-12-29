using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Routing;
using allstarr.Models.Domain;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolProviderStreamingGatewayTests
{
    // Once a song from a source used only by hand has played, apps know it by its recording. It stopped playing then,
    // because nothing said any more that somebody had picked it.
    [Theory]
    [InlineData("ext-leaks-song-Demo.V2", ProviderUseMode.ManualOnly, "leaks")]
    // The released song another service named is never taken for the pick, nor one of a source that is switched off.
    [InlineData("ext-deezer-song-released", ProviderUseMode.ManualOnly, "allstarr")]
    [InlineData("ext-leaks-song-Demo.V2", ProviderUseMode.Off, "allstarr")]
    // Used by itself, the source is one of several and the recording's own links decide.
    [InlineData("ext-leaks-song-Demo.V2", ProviderUseMode.Automatic, "allstarr")]
    public async Task APickedSongAskedForByItsRecordingIsStillThatPick(string namedBy, ProviderUseMode mode, string askedOf)
    {
        var recording = Guid.CreateVersion7();
        var context = DisplayPolicyContext(ProtocolKind.Jellyfin, "leaks", mode);
        var pages = SearchRankingCapability("leaks");
        Mock.Get(pages).Setup(item => item.GetTrackAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderTrackLookupRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderTrackMetadata>.Success(new(new("leaks", ProviderResourceKind.Track, "Demo.V2"),
                "Song [V2]", [new("Artist")])));
        var audio = Streaming("leaks", (_, _) => Task.FromResult(AudioResponse())).Object;
        var registry = new ProviderRegistry([new(MetadataRegistry(ProviderUseMode.ManualOnly, pages).GetRequired("leaks"), [pages, audio])]);
        var asked = new List<ProviderExternalResourceId?>();
        var router = new Mock<IProviderRouter>();
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) =>
            {
                asked.Add(request.SourceTrackId);
                return request.SourceTrackId?.ProviderId == "leaks" ? Plan(request, registry, audio)
                    : new(request, [], new ProviderRouteDecisionRecord(request.CorrelationId, ProviderCapabilityKind.Streaming, null, null, []));
            });
        router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => request.ProviderPriority.SequenceEqual(["leaks"]) ? MetadataPlan(request, registry, pages)
                : new(request, [], new ProviderRouteDecisionRecord(request.CorrelationId, ProviderCapabilityKind.Metadata, null, null, [])));
        var identities = new Mock<ITrackIdentityService>();
        identities.Setup(item => item.ResolveRecordingAsync(It.IsAny<ProviderActorContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CanonicalRecordingIdentity(recording, Guid.CreateVersion7(), null, null, 0) { PublicId = namedBy });
        // What a search for its name once linked: the released song.
        identities.Setup(item => item.GetStoredSongsAsync(It.IsAny<ProviderActorContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Song { Id = namedBy, ExternalProvider = "deezer", ExternalId = "released", Title = "Song", Artist = "Artist" }]);
        var gateway = new ProtocolProviderGateway(router.Object, registry, new HttpClientFactory(), identities: identities.Object,
            audioVerifier: FixtureAudioVerifier.Instance);

        using var opened = (await gateway.OpenStreamAsync(context, "allstarr", recording.ToString("D"), ProviderAudioQuality.Any, null))?.Response;

        Assert.Equal(askedOf, asked[0]!.ProviderId);
        Assert.Equal(askedOf == "leaks" ? "Demo.V2" : recording.ToString("D"), asked[0]!.Value);
        Assert.Equal(askedOf == "leaks", opened != null);
        var song = await gateway.GetSongAsync(context, "allstarr", recording.ToString("D"));
        Assert.Equal(askedOf == "leaks" ? "Song [V2]" : "Song", song!.Title);
    }

    // A household can set any service to be used only by hand. Its songs are looked for elsewhere first, but a remix nobody
    // else has still plays from the service it was picked from, also after its first play gave it a recording.
    [Theory]
    [InlineData(ProviderUseMode.ManualOnly, false, "uploads")]
    [InlineData(ProviderUseMode.ManualOnly, true, "catalog")]
    [InlineData(ProviderUseMode.Off, false, null)]
    public async Task ASongOfAServiceUsedByHandPlaysFromItWhenNobodyElseHasIt(ProviderUseMode mode, bool elsewhere, string? playsFrom)
    {
        var recording = Guid.CreateVersion7();
        var context = DisplayPolicyContext(ProtocolKind.Jellyfin, "uploads", mode);
        var pages = new[] { SearchRankingCapability("uploads"), SearchRankingCapability("catalog") };
        var audio = pages.Select(page => Streaming(page.ProviderId, (_, _) => Task.FromResult(AudioResponse())).Object).ToArray();
        var named = MetadataRegistry(pages);
        var registry = new ProviderRegistry(pages.Select((page, index) =>
            new ProviderRegistration(named.GetRequired(page.ProviderId), [page, audio[index]])));
        var router = new Mock<IProviderRouter>();
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => request.SourceTrackId?.ProviderId == "uploads" ? Plan(request, registry, audio[0])
                : elsewhere ? Plan(request, registry, audio[1])
                : new(request, [], new ProviderRouteDecisionRecord(request.CorrelationId, ProviderCapabilityKind.Streaming, null, null, [])));
        router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) =>
                new(request, [], new ProviderRouteDecisionRecord(request.CorrelationId, ProviderCapabilityKind.Metadata, null, null, [])));
        var identities = new Mock<ITrackIdentityService>();
        identities.Setup(item => item.ResolveRecordingAsync(It.IsAny<ProviderActorContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CanonicalRecordingIdentity(recording, Guid.CreateVersion7(), null, null, 0) { PublicId = "ext-uploads-song-42" });
        identities.Setup(item => item.GetStoredSongsAsync(It.IsAny<ProviderActorContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var gateway = new ProtocolProviderGateway(router.Object, registry, new HttpClientFactory(), identities: identities.Object,
            audioVerifier: FixtureAudioVerifier.Instance);

        var opened = await gateway.OpenStreamAsync(context, "allstarr", recording.ToString("D"), ProviderAudioQuality.Any, null);
        using var response = opened?.Response;

        Assert.Equal(playsFrom, opened?.ServingProviderId);
    }
}
