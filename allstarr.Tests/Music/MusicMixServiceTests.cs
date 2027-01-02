using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using Moq;

namespace allstarr.Tests;

public sealed class MusicMixServiceTests
{
    private const string SeedId = "ext-deezer-song-42";

    private readonly ProtocolExecutionContext _context = new(
        ProtocolKind.Subsonic, "backend", "principal", null, "mix-test",
        DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None);

    [Fact]
    public async Task SimilarSongs_ResolveOptionalRecordingSuggestionsAndDropUnresolvedOnes()
    {
        var context = MusicObservationsTests.Context();
        using var handler = new ListenBrainzSimilarTracksTests.Handler("ok");
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "42"))
            .ReturnsAsync(new Song { Id = "seed", ExternalId = "42", Artist = "Seed artist", Title = "Seed" });
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "42", 2)).ReturnsAsync([]);
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Artist First", 3, 0, 0, "deezer"))
            .ReturnsAsync(new SearchResult { Songs = [new Song { Id = "found", Title = "First", Artist = "Artist" }] });
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Artist Second", 3, 0, 0, "deezer"))
            .ReturnsAsync(new SearchResult());

        var result = await new MusicMixService(gateway.Object, similarSongs: new SimilarSongSources(listenBrainz: ListenBrainzSimilarTracksTests.Create(handler)))
            .SimilarSongsAsync(context, "deezer", "42", "seed", 2);

        Assert.Equal("found", Assert.Single(result).Id);
        Assert.Equal(1, handler.Calls);
        gateway.VerifyAll();
        gateway.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SimilarSongs_PreferProviderRecommendationsAndDropTheSeed()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "42")).ReturnsAsync(Song(SeedId, "42"));
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "42", 2))
            .ReturnsAsync([Song(SeedId, "42"), Song("ext-deezer-song-43", "43"), Song("ext-deezer-song-44", "44"),
                Song("ext-deezer-song-45", "45")]);

        var songs = await new MusicMixService(gateway.Object).SimilarSongsAsync(_context, "deezer", "42", SeedId, 2);

        Assert.Equal(["ext-deezer-song-43", "ext-deezer-song-44"], songs.Select(song => song.Id));
        gateway.VerifyAll();
        gateway.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SimilarSongs_DropTheSeedByItsPublicIdToo()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "42")).ReturnsAsync(Song(SeedId, "42"));
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "42", 5))
            .ReturnsAsync([Song("NATIVE-7", "other-42"), Song("ext-deezer-song-43", "43")]);

        var songs = await new MusicMixService(gateway.Object).SimilarSongsAsync(_context, "deezer", "42", "native-7", 5);

        Assert.Equal(["ext-deezer-song-43"], songs.Select(song => song.Id));
    }

    [Fact]
    public async Task SimilarSongs_FallBackToTheSeedArtistWithoutRecommendations()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "42", 2)).ReturnsAsync([]);
        gateway.Setup(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "42")).ReturnsAsync(Song(SeedId, "42"));
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Fixture Artist", 2, 0, 0, "deezer"))
            .ReturnsAsync(new SearchResult
            {
                Songs = [Song(SeedId, "42"), Song("ext-deezer-song-43", "43"), Song("ext-deezer-song-44", "44"),
                    Song("ext-deezer-song-45", "45")]
            });

        var songs = await new MusicMixService(gateway.Object).SimilarSongsAsync(_context, "deezer", "42", SeedId, 2);

        Assert.Equal(["ext-deezer-song-43", "ext-deezer-song-44"], songs.Select(song => song.Id));
        gateway.VerifyAll();
    }

    // Allstarr's own id stands for what several services have. The song comes back as one of them knows it, whose id means
    // nothing to the others.
    [Fact]
    public async Task SimilarSongs_OfAllstarrsOwnIdAreAskedByThatIdAndThenInEveryService()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "allstarr", "recording")).ReturnsAsync(Song("ext-allstarr-song-recording", "42"));
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "allstarr", "recording", 2)).ReturnsAsync([]);
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Fixture Artist", 2, 0, 0, null))
            .ReturnsAsync(new SearchResult { Songs = [Song("ext-deezer-song-43", "43")] });

        var songs = await new MusicMixService(gateway.Object).SimilarSongsAsync(_context, "allstarr", "recording", "ext-allstarr-song-recording", 2);

        Assert.Equal(["ext-deezer-song-43"], songs.Select(song => song.Id));
        gateway.VerifyAll();
    }

    [Fact]
    public async Task SimilarSongs_AreEmptyWhenTheSeedHasNoArtist()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "42", 5)).ReturnsAsync([]);
        gateway.Setup(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "42"))
            .ReturnsAsync(new Song { Id = SeedId, ExternalProvider = "deezer", ExternalId = "42", Title = "Seed" });

        Assert.Empty(await new MusicMixService(gateway.Object).SimilarSongsAsync(_context, "deezer", "42", SeedId, 5));
        gateway.VerifyAll();
        gateway.VerifyNoOtherCalls();
    }

    [Fact]
    public void StableOrder_IsAFixedHashOfSeedAndCandidate()
    {
        Assert.Equal(
            MusicMixService.StableOrder("seed", "candidate"),
            MusicMixService.StableOrder("seed", "candidate"));
        Assert.NotEqual(
            MusicMixService.StableOrder("seed", "candidate"),
            MusicMixService.StableOrder("other-seed", "candidate"));
        Assert.Matches("^[0-9a-f]{64}$", MusicMixService.StableOrder("seed", "candidate"));
    }

    private static Song Song(string id, string externalId) => new()
    {
        Id = id,
        Title = $"Song {externalId}",
        Artist = "Fixture Artist",
        ExternalProvider = "deezer",
        ExternalId = externalId
    };
}
