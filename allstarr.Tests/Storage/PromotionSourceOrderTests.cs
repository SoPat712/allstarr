using allstarr.Providers.Contracts;
using allstarr.Core.Downloads;
using allstarr.Core.Enrichment;
using allstarr.Core.Jobs;
using allstarr.Core.Matching;
using allstarr.Models.Domain;
using Moq;

namespace allstarr.Tests;

public sealed class PromotionSourceOrderTests
{
    private static readonly string[] Order = ["deezer", "apple-musickit", "spotiflac-deezer"];
    private static readonly PromotionProfile Profile = new() { AllowLossy = true, HiResCeiling = new(24, 48000) };

    private static PromotionTrack Track(Guid recording) => new()
    {
        RecordingId = recording,
        Song = new() { ExternalProvider = "deezer", ExternalId = "built-in", Codec = "mp3", SampleRate = 44100, Bitrate = 320 }
    };

    private static VerifiedProviderDownloadArtifact Artifact(string provider, string codec, int? bits, int rate) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "/song", new string('a', 64), 1, Guid.NewGuid(), Guid.NewGuid(), provider, null,
            ProviderDownloadArtifactState.Verified, null)
        { Codec = codec, BitDepth = bits, SampleRate = rate };

    [Fact]
    public void AnAddWithOneStoredLossyCopyAlsoPlansTheListenersOtherServices()
    {
        var recording = Guid.NewGuid();
        var track = Track(recording);
        var sources = PromotionAcquisition.Sources(Profile, track, [track.Song], Order);

        Assert.Equal(new[] { "apple-musickit", "spotiflac-deezer", "deezer" }, sources.Select(item => item.ProviderId));
        Assert.All(sources[..2], item => Assert.True(item.Recording && item.ExternalId == recording.ToString("D")));
        Assert.False(sources[2].Recording);
        var command = PromotionDownloadJobHandler.Command(new(Guid.NewGuid(), recording, sources, Profile), sources[0],
            Guid.NewGuid(), Guid.NewGuid(), "correlation", 1);
        Assert.Equal("allstarr", command.ProviderId);
        Assert.Equal(recording.ToString("D"), command.ExternalTrackId);
        Assert.Equal(new[] { "apple-musickit" }, command.ProviderPriority);
        Assert.False(command.AcceptArtifact!(Artifact("deezer", "mp3", null, 44100)));
        Assert.True(command.AcceptArtifact!(Artifact("apple-musickit", "flac", 24, 48000)));
    }

    [Fact]
    public void AnAppleMusicSongNotYetPlayedIsDownloadedThroughTheAppleMusicAccount()
    {
        var recording = Guid.NewGuid();
        var track = new PromotionTrack
        {
            RecordingId = recording,
            Song = new() { ExternalProvider = "apple-download", ExternalId = "1000000001" }
        };
        string[] order = ["deezer", "apple-musickit", "qobuz"];

        var sources = PromotionAcquisition.Sources(Profile, track, [], order,
            serviceId: id => id == "apple-download" ? "apple-musickit" : id);

        // The album's own Apple song is sent to the registered Apple service, and Apple is not asked a second time
        // to look the recording up.
        Assert.Equal(new[] { "deezer", "apple-musickit", "qobuz" }, sources.Select(item => item.ProviderId));
        Assert.Equal(new[] { true, false, true }, sources.Select(item => item.Recording));
        Assert.Equal("1000000001", sources[1].ExternalId);
        var command = PromotionDownloadJobHandler.Command(new(Guid.NewGuid(), recording, sources, Profile), sources[1],
            Guid.NewGuid(), Guid.NewGuid(), "correlation", 1);
        Assert.Equal("apple-musickit", command.ProviderId);
        Assert.Equal(new[] { "apple-musickit" }, command.ProviderPriority);
    }

    [Fact]
    public void ACleanOnlyListenerIsSentOnlyToServicesThatRateTheirSongsInTheListenersOrder()
    {
        var recording = Guid.NewGuid();
        var track = Track(recording);
        string[] order = ["deezer", "unrated-service", "apple-musickit", "spotiflac-deezer"];
        var rated = new HashSet<string> { "deezer", "apple-musickit", "spotiflac-deezer" };

        var sources = PromotionAcquisition.Sources(Profile, track, [track.Song], order, rated);

        Assert.Equal(new[] { "apple-musickit", "spotiflac-deezer", "deezer" }, sources.Select(item => item.ProviderId));
        Assert.Equal(new[] { true, true, false }, sources.Select(item => item.Recording));
        Assert.All(sources[..2], item => Assert.Equal(recording.ToString("D"), item.ExternalId));
        Assert.DoesNotContain(PromotionAcquisition.Sources(Profile, track, [track.Song], order, new HashSet<string>()),
            item => item.Recording);
    }

    [Fact]
    public void AListenerWithoutCleanOnlyIsSentToEveryServiceInTheirOrder()
    {
        var track = Track(Guid.NewGuid());
        string[] order = ["deezer", "unrated-service", "apple-musickit", "spotiflac-deezer"];

        var sources = PromotionAcquisition.Sources(Profile, track, [track.Song], order);

        Assert.Equal(new[] { "unrated-service", "apple-musickit", "spotiflac-deezer", "deezer" }, sources.Select(item => item.ProviderId));
        Assert.Equal(new[] { true, true, true, false }, sources.Select(item => item.Recording));
    }

    [Fact]
    public async Task ACleanOnlyAddMovesPastAServiceWhoseSongIsNotVerifiedClean()
    {
        var recording = Guid.NewGuid();
        var sources = PromotionAcquisition.Sources(Profile, Track(recording), [], ["apple-musickit", "spotiflac-deezer"],
            new HashSet<string> { "apple-musickit", "spotiflac-deezer" });
        var tried = new List<string>();
        var completion = await PromotionDownloadJobHandler.RunAsync(new(Guid.NewGuid(), recording, sources, Profile), source =>
        {
            tried.Add(source.ProviderId);
            return Task.FromResult(source.ProviderId == "apple-musickit"
                ? ManagedTrackDownloadResult.Failure("managed_download_clean_required", "Not verified clean.")
                : ManagedTrackDownloadResult.Success(Artifact("spotiflac-deezer", "flac", 16, 44100)));
        });

        Assert.Equal(DurableJobCompletionKind.Succeeded, completion.Kind);
        Assert.Equal(new[] { "apple-musickit", "spotiflac-deezer" }, tried);
    }

    [Fact]
    public void ACopyThatSaysNothingOfItsQualityKeepsTheListenersOrder()
    {
        var track = Track(Guid.NewGuid());
        track.Song.Codec = null;
        var stored = new Song { ExternalProvider = "spotiflac-deezer", ExternalId = "ext", Codec = "flac", BitDepth = 16, SampleRate = 44100 };
        var sources = PromotionAcquisition.Sources(Profile, track, [stored, track.Song], Order);

        Assert.Equal(new[] { "spotiflac-deezer", "deezer", "apple-musickit" }, sources.Select(item => item.ProviderId));
        Assert.Equal(new[] { false, false, true }, sources.Select(item => item.Recording));
    }

    [Fact]
    public void AServiceRejectedForAnEarlierSongIsStillPlannedForTheNextOne()
    {
        var earlier = Track(Guid.NewGuid());
        earlier.RejectedProviders.Add("apple-musickit");
        Assert.DoesNotContain(PromotionAcquisition.Sources(Profile, earlier, [], Order), item => item.ProviderId == "apple-musickit");
        var next = Track(Guid.NewGuid());
        Assert.Contains(PromotionAcquisition.Sources(Profile, next, [], Order), item => item.ProviderId == "apple-musickit");
    }

    [Fact]
    public async Task ALossyFileFromTheFirstSourcePassesTheAddToTheLosslessOne()
    {
        var recording = Guid.NewGuid();
        var sources = new PromotionDownloadSource[]
        {
            new("deezer", "built-in", null, null, null, null),
            new("apple-musickit", recording.ToString("D"), null, null, null, null, Recording: true)
        };
        var tried = new List<string>();
        var completion = await PromotionDownloadJobHandler.RunAsync(new(Guid.NewGuid(), recording, sources, Profile), source =>
        {
            tried.Add(source.ProviderId);
            return Task.FromResult(source.ProviderId == "deezer"
                ? ManagedTrackDownloadResult.Failure("managed_download_route_exhausted", "Below the floor.")
                : ManagedTrackDownloadResult.Success(Artifact("apple-musickit", "flac", 24, 48000)));
        });

        Assert.Equal(DurableJobCompletionKind.Succeeded, completion.Kind);
        Assert.Equal(new[] { "deezer", "apple-musickit" }, tried);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AServiceWithOnlyLossyAudioIsAskedLastAndNotOnceALosslessFileIsThere(bool lossless)
    {
        var sources = new[] { "apple-musickit", "spotiflac-ytmusic", "qobuz" }
            .Select(provider => new PromotionDownloadSource(provider, "id", null, null, null, null, Recording: true)).ToArray();
        var tried = new List<string>();
        var completion = await PromotionDownloadJobHandler.RunAsync(new(Guid.NewGuid(), Guid.NewGuid(), sources, Profile), source =>
        {
            tried.Add(source.ProviderId);
            return Task.FromResult(lossless && source.ProviderId == "apple-musickit"
                ? ManagedTrackDownloadResult.Success(Artifact("apple-musickit", "flac", 24, 44100))
                : ManagedTrackDownloadResult.Failure("managed_download_route_exhausted", "No copy."));
        }, provider => provider == "spotiflac-ytmusic");

        Assert.Equal(lossless ? DurableJobCompletionKind.Succeeded : DurableJobCompletionKind.Failed, completion.Kind);
        Assert.Equal(lossless ? ["apple-musickit"] : new[] { "apple-musickit", "qobuz", "spotiflac-ytmusic" }, tried);
    }

    [Theory]
    [InlineData(24, 44100, "first")]
    [InlineData(16, 44100, "first,second,third,hi-res")]
    public async Task AGoodFileEndsTheSearchUnlessAServiceSaysItHasABetterOne(int bits, int rate, string expected)
    {
        var sources = new[] { "first", "second", "third", "fourth", "fifth" }
            .Select(provider => new PromotionDownloadSource(provider, "id", null, null, null, null)).ToList();
        if (bits == 16) sources.Add(new("hi-res", "id", "flac", 24, 48000, null));
        sources.Add(new("same", "id", "flac", 16, 44100, null));
        var tried = new List<string>();
        var completion = await PromotionDownloadJobHandler.RunAsync(new(Guid.NewGuid(), Guid.NewGuid(), [.. sources], Profile), source =>
        {
            tried.Add(source.ProviderId);
            return Task.FromResult(ManagedTrackDownloadResult.Success(Artifact(source.ProviderId, "flac", bits, rate)));
        });

        Assert.Equal(DurableJobCompletionKind.Succeeded, completion.Kind);
        Assert.Equal(expected, string.Join(",", tried));
    }

    [Fact]
    public async Task ASourceThatFailedForAnEarlierSongIsTriedForTheNext()
    {
        var sources = new PromotionDownloadSource[]
        {
            new("apple-musickit", "first", null, null, null, null),
            new("spotiflac-deezer", "first", null, null, null, null)
        };
        var tried = new List<string>();
        var first = await PromotionDownloadJobHandler.RunAsync(new(Guid.NewGuid(), Guid.NewGuid(), sources, Profile), source =>
        {
            tried.Add(source.ProviderId);
            return Task.FromResult(source.ProviderId == "apple-musickit"
                ? ManagedTrackDownloadResult.Failure("managed_download_failed", "Failed.")
                : ManagedTrackDownloadResult.Success(Artifact("spotiflac-deezer", "flac", 16, 44100)));
        });
        Assert.Equal(DurableJobCompletionKind.Succeeded, first.Kind);
        var next = await PromotionDownloadJobHandler.RunAsync(new(Guid.NewGuid(), Guid.NewGuid(),
            [new("apple-musickit", "next", null, null, null, null)], Profile), source =>
        {
            tried.Add(source.ProviderId);
            return Task.FromResult(ManagedTrackDownloadResult.Success(Artifact("apple-musickit", "flac", 24, 48000)));
        });

        Assert.Equal(DurableJobCompletionKind.Succeeded, next.Kind);
        Assert.Equal(new[] { "apple-musickit", "spotiflac-deezer", "apple-musickit" }, tried);
    }

    [Fact]
    public async Task AnAddIsHeldOnlyWhenEverySourceFallsBelowTheFloorAndWaitsForAPausedOne()
    {
        var sources = Order.Select(provider => new PromotionDownloadSource(provider, "id", null, null, null, null)).ToArray();
        var tried = new List<string>();
        var held = await PromotionDownloadJobHandler.RunAsync(new(Guid.NewGuid(), Guid.NewGuid(), sources, Profile), source =>
        {
            tried.Add(source.ProviderId);
            // A lossy file handed back as a success still falls below a lossless floor.
            return Task.FromResult(source.ProviderId == "deezer"
                ? ManagedTrackDownloadResult.Success(Artifact("deezer", "mp3", null, 44100))
                : ManagedTrackDownloadResult.Failure("managed_download_route_exhausted", "Below the floor."));
        });
        Assert.Equal(DurableJobCompletionKind.Failed, held.Kind);
        Assert.Equal("promotion_sources_exhausted", held.ErrorCode);
        Assert.Equal(Order, tried);

        var waiting = await PromotionDownloadJobHandler.RunAsync(new(Guid.NewGuid(), Guid.NewGuid(), sources, Profile), source =>
            Task.FromResult(source.ProviderId == "apple-musickit"
                ? ManagedTrackDownloadResult.Retry("managed_download_provider_paused", "Paused.")
                : ManagedTrackDownloadResult.Failure("managed_download_route_exhausted", "Below the floor.")));
        Assert.Equal(DurableJobCompletionKind.Retry, waiting.Kind);
    }

    [Fact]
    public async Task ABetterSourceWaitingItsTurnHoldsTheAddInsteadOfHandingItToAWorseOne()
    {
        var turn = new DateTimeOffset(2026, 12, 7, 19, 0, 0, TimeSpan.Zero);
        var sources = Order.Select(provider => new PromotionDownloadSource(provider, "id", null, null, null, null)).ToArray();
        var tried = new List<string>();
        var completion = await PromotionDownloadJobHandler.RunAsync(new(Guid.NewGuid(), Guid.NewGuid(), sources, Profile), source =>
        {
            tried.Add(source.ProviderId);
            return Task.FromResult(ManagedTrackDownloadResult.Waiting(ManagedTrackDownloadService.WaitingTurnCode,
                "Waiting its turn on Deezer.", turn, planned: true));
        });

        Assert.Equal(new[] { "deezer" }, tried);
        Assert.Equal(DurableJobCompletionKind.Deferred, completion.Kind);
        Assert.Equal(turn, completion.WaitingUntil);
        Assert.Equal("Waiting its turn on Deezer.", completion.SafeMessage);
    }

    [Fact]
    public async Task AFileAlreadyInHandIsKeptRatherThanWaitedPast()
    {
        var sources = new PromotionDownloadSource[]
        {
            new("deezer", "id", "flac", 16, 44100, null),
            new("apple-musickit", "id", "flac", 24, 48000, null)
        };
        var tried = new List<string>();
        var completion = await PromotionDownloadJobHandler.RunAsync(new(Guid.NewGuid(), Guid.NewGuid(), sources, Profile), source =>
        {
            tried.Add(source.ProviderId);
            return Task.FromResult(source.ProviderId == "deezer"
                ? ManagedTrackDownloadResult.Success(Artifact("deezer", "flac", 16, 44100))
                : ManagedTrackDownloadResult.Waiting(ManagedTrackDownloadService.WaitingTurnCode, "Waiting its turn.",
                    DateTimeOffset.UtcNow.AddHours(1), planned: true));
        });

        Assert.Equal(new[] { "deezer", "apple-musickit" }, tried);
        Assert.Equal(DurableJobCompletionKind.Succeeded, completion.Kind);
    }

    // Songs added with their album were often never played, so no service but the album's own is linked to them.
    [Fact]
    public async Task ASongNoOtherServiceIsLinkedToIsLookedUpBeforeItsDownload()
    {
        var recording = Guid.NewGuid();
        var track = Track(recording);
        (track.Song.Title, track.Song.Artist, track.Song.Duration, track.Song.Isrc) = ("Oblivion", "Grimes", 251, "GBAFL1100342");
        var payload = new PromotionDownloadPayload(Guid.NewGuid(), recording, PromotionAcquisition.Sources(Profile, track, [track.Song],
            [.. Order, "qobuz", "tidal"]), Profile);
        var linked = new HashSet<string>();
        var identities = new Mock<ITrackIdentityService>();
        identities.Setup(item => item.FindLinkedProvidersAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new Dictionary<Guid, IReadOnlySet<string>> { [recording] = linked });
        ExternalTrackMatchSnapshot? asked = null;
        var links = new Mock<ICrossProviderLinkResolver>();
        links.Setup(item => item.ResolveAsync(It.IsAny<ExternalTrackMatchSnapshot>(), It.IsAny<IReadOnlyList<ProviderExternalResourceId>>(),
                It.IsAny<ProviderActorContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((ExternalTrackMatchSnapshot song, IReadOnlyList<ProviderExternalResourceId> _, ProviderActorContext _, string _, CancellationToken _) => asked = song)
            .ReturnsAsync([new("apple-musickit", "1000000002", true, 0.99, "isrc-lookup"), new("qobuz", "a-namesake", false, 0.6, "cross-service-match")]);
        var handler = new PromotionDownloadJobHandler(null!, null!, identities.Object, links.Object);
        Task<PromotionDownloadSource[]> FindAsync() => handler.WithFoundCopiesAsync(payload, track.Song,
            new(ProviderActorKind.SystemJob, null, durableJobId: Guid.NewGuid(), actingForUserId: Guid.NewGuid()), "correlation", CancellationToken.None);

        var sources = await FindAsync();

        // The order stays; only a sure copy is downloaded directly, and the unsure one is left to the router.
        Assert.Equal(payload.Sources.Select(item => item.ProviderId), sources.Select(item => item.ProviderId));
        Assert.Equal(("1000000002", false), (sources[0].ExternalId, sources[0].Recording));
        Assert.All(sources.Where(item => item.ProviderId is "spotiflac-deezer" or "qobuz" or "tidal"), item => Assert.True(item.Recording));
        Assert.Equal(("Oblivion", "GBAFL1100342", 251000L), (asked!.Title, asked.Isrc, asked.DurationMilliseconds));

        // A service whose link was already decided, by the listener perhaps, is left to the router.
        linked.Add("apple-musickit");
        Assert.True((await FindAsync())[0].Recording);
        linked.Clear();
        links.Setup(item => item.ResolveAsync(It.IsAny<ExternalTrackMatchSnapshot>(), It.IsAny<IReadOnlyList<ProviderExternalResourceId>>(),
            It.IsAny<ProviderActorContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("down"));
        Assert.Equal(payload.Sources, await FindAsync());
    }

    [Fact]
    public async Task AStoppedAccountPassesTheAddOnAndIsAskedAgainOnlyWhenNoOtherSourceHadIt()
    {
        var sources = Order.Select(provider => new PromotionDownloadSource(provider, "id", null, null, null, null)).ToArray();
        var recheck = new DateTimeOffset(2026, 12, 7, 20, 0, 0, TimeSpan.Zero);
        ManagedTrackDownloadResult Stopped() => ManagedTrackDownloadResult.Waiting(ManagedTrackDownloadService.AccountStoppedCode,
            "Downloads from Deezer are stopped.", recheck, planned: false);
        var tried = new List<string>();
        var passed = await PromotionDownloadJobHandler.RunAsync(new(Guid.NewGuid(), Guid.NewGuid(), sources, Profile), source =>
        {
            tried.Add(source.ProviderId);
            return Task.FromResult(source.ProviderId == "deezer" ? Stopped()
                : ManagedTrackDownloadResult.Success(Artifact(source.ProviderId, "flac", 16, 44100)));
        });
        var held = await PromotionDownloadJobHandler.RunAsync(new(Guid.NewGuid(), Guid.NewGuid(), sources, Profile), source =>
            Task.FromResult(source.ProviderId == "deezer" ? Stopped()
                : ManagedTrackDownloadResult.Failure("managed_download_route_exhausted", "Below the floor.")));

        Assert.Equal(DurableJobCompletionKind.Succeeded, passed.Kind);
        Assert.Equal("apple-musickit", tried[1]);
        Assert.Equal((recheck, true, "Downloads from Deezer are stopped."), (held.WaitingUntil!.Value, held.CountsDeferral, held.SafeMessage));
    }
}
