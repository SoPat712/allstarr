using System.Collections.Immutable;
using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Routing;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using Microsoft.Extensions.Configuration;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolProviderStreamingGatewayTests
{
    private const string IdentityIsrc = "USQX91300108";

    [Theory]
    [InlineData("qobuz,deezer", "qobuz")]
    [InlineData("deezer,qobuz", "deezer")]
    public async Task SongIdentity_ANewSongIsNamedByTheSourceFirstInTheSearchOrder(string searchOrder, string expected)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var fixture = new SongIdentityFixture(searchOrder);
        fixture.Qobuz.Answer();
        fixture.Deezer.Answer();

        var song = Assert.Single((await fixture.SearchAsync().WaitAsync(guard.Token)).Songs);

        Assert.Equal($"ext-{expected}-song-{(expected == "qobuz" ? "q-1" : "d-1")}", song.Id);
        Assert.Equal(["deezer", "qobuz"], song.SearchRoutes.Select(route => route.ProviderId).Order().ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SongIdentity_AReadySearchWaitsAMomentForTheSourceThatNamesNewSongs(bool answersInTime)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var fixture = new SongIdentityFixture("qobuz,deezer");
        fixture.Deezer.Answer();

        var search = fixture.SearchAsync();
        await fixture.Clock.WaitForTimersAsync(TimeSpan.FromMilliseconds(100));
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(100));
        await fixture.Clock.WaitForTimersAsync(ProtocolProviderGateway.PreferredCopyWait);
        Assert.False(search.IsCompleted);
        if (answersInTime) fixture.Qobuz.Answer();
        else fixture.Clock.Advance(ProtocolProviderGateway.PreferredCopyWait);

        var song = Assert.Single((await search.WaitAsync(guard.Token)).Songs);
        fixture.Qobuz.Answer();
        Assert.Equal(answersInTime ? "ext-qobuz-song-q-1" : "ext-deezer-song-d-1", song.Id);
    }

    [Theory]
    [InlineData("Get Lucky", 369, true)]
    // A service can give a song another song's code, so the code alone never names it.
    [InlineData("Lose Yourself to Dance", 354, false)]
    [InlineData("Get Lucky", 248, false)]
    public async Task SongIdentity_AKnownSongKeepsItsIdWhenOnlyASourceNotLinkedToItAnswers(string storedTitle, int storedSeconds, bool same)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var recording = Guid.NewGuid();
        var fixture = new SongIdentityFixture("deezer,qobuz", new Song
        {
            Id = "ext-spotify-song-known",
            CanonicalRecordingId = recording,
            ExternalProvider = "spotify",
            ExternalId = "known",
            Title = storedTitle,
            Artist = "Daft Punk",
            Album = "Random Access Memories",
            Duration = storedSeconds,
            Isrc = IdentityIsrc
        });
        fixture.Deezer.Answer();
        fixture.Qobuz.Answer(found: false);

        var song = Assert.Single((await fixture.SearchAsync().WaitAsync(guard.Token)).Songs);

        Assert.Equal(same ? "ext-spotify-song-known" : "ext-deezer-song-d-1", song.Id);
        Assert.Equal(same ? recording : null, song.CanonicalRecordingId);
    }

    [Fact]
    public async Task SongIdentity_TheFirstPlayOfANewSongHasEveryCopySearchFound()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        // Deezer names the song; Qobuz is first for playing.
        var fixture = new SongIdentityFixture("deezer,qobuz");
        fixture.Deezer.Answer();
        fixture.Qobuz.Answer();
        var song = Assert.Single((await fixture.SearchAsync().WaitAsync(guard.Token)).Songs);
        Assert.Equal("ext-deezer-song-d-1", song.Id);
        Assert.Empty(fixture.Joined);

        using var stream = (await fixture.OpenAsync("deezer", "d-1").WaitAsync(guard.Token))!.Response;

        Assert.Equal(["deezer:d-1", "qobuz:q-1"], fixture.Joined.Order().ToArray());
        Assert.All(fixture.JoinedAs, id => Assert.Equal(song.Id, id));
        Assert.Contains("qobuz", fixture.Opened);
        // The copies are joined once; from then on the song's own links name them.
        fixture.Joined.Clear();
        using var again = (await fixture.OpenAsync("deezer", "d-1").WaitAsync(guard.Token))!.Response;
        Assert.Empty(fixture.Joined);
    }

    [Fact]
    public async Task SongIdentity_APlayCutShortLeavesTheCopiesForTheNext()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var fixture = new SongIdentityFixture("deezer,qobuz");
        fixture.Deezer.Answer();
        fixture.Qobuz.Answer();
        await fixture.SearchAsync().WaitAsync(guard.Token);
        // The app asks for the song, gives up while its copies are being joined, and asks again.
        using (var stop = new CancellationTokenSource())
        {
            fixture.StopWhileJoining = stop;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.OpenAsync("deezer", "d-1", stop.Token).WaitAsync(guard.Token));
            fixture.StopWhileJoining = null;
        }

        using var stream = (await fixture.OpenAsync("deezer", "d-1").WaitAsync(guard.Token))!.Response;

        Assert.Equal(["deezer:d-1", "qobuz:q-1"], fixture.Joined.Order().ToArray());
    }

    // SQLite answers its asynchronous calls before they return, so a slow database holds the thread that asks.
    [Fact]
    public async Task SongIdentity_ASlowDatabaseHoldsAFirstPlayUpOnlyBriefly()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var fixture = new SongIdentityFixture("deezer,qobuz");
        fixture.Deezer.Answer();
        fixture.Qobuz.Answer();
        await fixture.SearchAsync().WaitAsync(guard.Token);
        using var slow = new ManualResetEventSlim();
        fixture.HoldJoining = slow;
        try
        {
            var opening = Task.Run(() => fixture.OpenAsync("deezer", "d-1"));
            while (!opening.IsCompleted)
            {
                await Task.Delay(10, guard.Token);
                fixture.Clock.Advance(TimeSpan.FromMilliseconds(20));
            }
            using var stream = (await opening)!.Response;
            Assert.Empty(fixture.Joined);
        }
        finally { slow.Set(); }

        // The copies are still joined, for the plays after this one.
        while (fixture.JoinedCount < 2) await Task.Delay(10, guard.Token);
    }

    [Fact]
    public async Task SongIdentity_ACopyThatIsKnownIsNotRememberedAgain()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var fixture = new SongIdentityFixture("deezer,qobuz") { Known = "qobuz" };
        fixture.Deezer.Answer();
        fixture.Qobuz.Answer();
        await fixture.SearchAsync().WaitAsync(guard.Token);

        using var stream = (await fixture.OpenAsync("deezer", "d-1").WaitAsync(guard.Token))!.Response;

        Assert.Equal(["deezer:d-1"], fixture.Joined);
    }

    /// <summary>Two services list one song under different IDs; the streaming order is Qobuz, then Deezer.</summary>
    private sealed class SongIdentityFixture
    {
        private readonly ProtocolProviderGateway gateway;
        private readonly ProtocolExecutionContext context = Context();
        private volatile bool linked;

        internal SongIdentityFixture(string searchOrder, Song? stored = null)
        {
            var registry = MetadataRegistry(Deezer.Metadata, Qobuz.Metadata);
            var streaming = new[] { "deezer", "qobuz" }.ToDictionary(id => id, id => Streaming(id, (_, _) =>
            {
                lock (Opened) Opened.Add(id);
                return Task.FromResult(AudioResponse());
            }).Object);
            var router = new Mock<IProviderRouter>();
            router.Setup(item => item.PlanAsync<IProviderMetadataCapability>(It.IsAny<ProviderRouteRequest>()))
                .ReturnsAsync((ProviderRouteRequest request) => MetadataPlan(request, registry, Deezer.Metadata, Qobuz.Metadata));
            router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(It.IsAny<ProviderRouteRequest>()))
                .ReturnsAsync((ProviderRouteRequest request) =>
                {
                    // Like the real router: a song plays from the source it is asked for at, and from those it is linked to.
                    var ids = request.SourceTrackId is not { } source ? request.ProviderPriority.Where(streaming.ContainsKey)
                        : linked ? ["qobuz", "deezer"] : [source.ProviderId];
                    var plan = Plan(request, registry, ids.Select(id => streaming[id]).ToArray());
                    return plan with
                    {
                        Candidates = plan.Candidates.Select(candidate => candidate with
                        {
                            TrackId = new(candidate.Provider.Id, ProviderResourceKind.Track, candidate.Provider.Id == "qobuz" ? "q-1" : "d-1")
                        }).ToArray()
                    };
                });
            var identities = new Mock<ITrackIdentityService>();
            identities.Setup(item => item.ResolveManyAsync(It.IsAny<IReadOnlyList<TrackIdentityLookup>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyList<TrackIdentityLookup> lookups, CancellationToken _) => new TrackIdentityResolution?[lookups.Count]);
            identities.Setup(item => item.GetStoredSongsByIsrcAsync(It.IsAny<ProviderActorContext>(), It.IsAny<IReadOnlyCollection<string>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync((ProviderActorContext _, IReadOnlyCollection<string> codes, CancellationToken _) =>
                    (stored != null && codes.Contains(IdentityIsrc) ? new[] { stored } : []).ToLookup(song => song.Isrc!, StringComparer.Ordinal));
            identities.Setup(item => item.GetStoredSongsAsync(It.IsAny<ProviderActorContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            identities.Setup(item => item.RememberSourceAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderExternalResourceId>(),
                    It.IsAny<string>(), It.IsAny<ProviderIdentityScope>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .Callback<ProviderExecutionContext, ProviderExternalResourceId, string, ProviderIdentityScope, string?, CancellationToken>(
                    (execution, track, publicId, _, _, _) =>
                    {
                        // What played is remembered too, beside the audio; only the copies from search are counted.
                        if (execution.OperationId != "playback-search-copy") return;
                        HoldJoining?.Wait(CancellationToken.None);
                        StopWhileJoining?.Cancel();
                        StopWhileJoining?.Token.ThrowIfCancellationRequested();
                        linked = true;
                        lock (Joined)
                        {
                            Joined.Add($"{track.ProviderId}:{track.Value}");
                            JoinedAs.Add(publicId);
                        }
                    })
                .ReturnsAsync(Guid.NewGuid());
            identities.Setup(item => item.GetRememberedSourcesAsync(It.IsAny<ProviderExecutionContext>(),
                    It.IsAny<IReadOnlyCollection<(ProviderExternalResourceId, string?)>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ProviderExecutionContext execution, IReadOnlyCollection<(ProviderExternalResourceId Track, string? Isrc)> songs, CancellationToken _) =>
                    songs.Where(_ => execution.ProviderId == Known).ToDictionary(song => song.Track, _ => Guid.NewGuid()));
            var policies = new Mock<IEffectiveProviderPolicyResolver>();
            policies.Setup(item => item.ResolveForUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new EffectiveProviderPolicySnapshot(
                    ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty
                        .Add(ProviderCapabilityKind.Streaming, ["qobuz", "deezer"])
                        .Add(ProviderCapabilityKind.Metadata, [.. searchOrder.Split(',')]),
                    ImmutableHashSet<string>.Empty, AudioQualityPolicy.DefaultStep, 0.07));
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Providers:MetadataOrder"] = searchOrder,
                ["Providers:StreamingOrder"] = "qobuz,deezer",
                ["Cache:SearchFirstAnswerMilliseconds"] = "100"
            }).Build();
            gateway = new(router.Object, registry, new HttpClientFactory(), configuration, identities: identities.Object,
                effectivePolicies: policies.Object, timeProvider: Clock, audioVerifier: FixtureAudioVerifier.Instance);
        }

        internal ManualTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);
        internal IdentitySource Deezer { get; } = new("deezer", "d-1");
        internal IdentitySource Qobuz { get; } = new("qobuz", "q-1");
        internal CancellationTokenSource? StopWhileJoining { get; set; }
        internal ManualResetEventSlim? HoldJoining { get; set; }
        internal string? Known { get; init; }
        internal int JoinedCount { get { lock (Joined) return Joined.Count; } }
        internal List<string> Joined { get; } = [];
        internal List<string> JoinedAs { get; } = [];
        internal List<string> Opened { get; } = [];

        internal Task<SearchResult> SearchAsync() => gateway.SearchAsync(context, "Get Lucky", 10, 0, 0);

        internal Task<ProtocolProviderStream?> OpenAsync(string provider, string id, CancellationToken cancellation = default) =>
            gateway.OpenStreamAsync(new ProtocolExecutionContext(context.Protocol, context.BackendInstanceId, context.VerifiedBackendPrincipalId,
                context.Principal, context.CorrelationId, context.Deadline, cancellation, context.Client), provider, id, ProviderAudioQuality.Any, null);
    }

    private sealed class IdentitySource
    {
        private readonly TaskCompletionSource<bool> gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal IdentitySource(string provider, string id)
        {
            var metadata = new Mock<IProviderMetadataCapability>();
            metadata.SetupGet(item => item.ProviderId).Returns(provider);
            metadata.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Metadata);
            metadata.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
                .Returns(async (ProviderExecutionContext execution, ProviderMetadataSearchRequest _) =>
                    ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new(provider, await gate.Task.WaitAsync(execution.CancellationToken)
                        ? [new ProviderTrackMetadata(new(provider, ProviderResourceKind.Track, id), "Get Lucky", [new("Daft Punk")],
                            albumTitle: "Random Access Memories", duration: TimeSpan.FromSeconds(369), isrc: IdentityIsrc)]
                        : [])));
            Metadata = metadata.Object;
        }

        internal IProviderMetadataCapability Metadata { get; }

        internal void Answer(bool found = true) => gate.TrySetResult(found);
    }
}
