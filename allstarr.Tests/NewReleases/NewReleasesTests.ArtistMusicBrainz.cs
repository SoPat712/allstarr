using allstarr.Providers.Contracts;
using allstarr.Core.Jobs;
using allstarr.Core.Matching;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Providers.MusicBrainz;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed partial class NewReleasesTests
{
    private const string Act = "11111111-1111-4111-8111-111111111111", OtherAct = "22222222-2222-4222-8222-222222222222";

    [Fact]
    public async Task ArtistMusicBrainz_TheLibrarysOwnIdJoinsTheArtistsPagesOnEveryService()
    {
        await TaggedSongAsync("Loose", Act);
        var service = new ProofService();
        service.Artist("spotiflac-qobuz-web", "qobuz:7", ("Glass Weather", ["Neon"]));
        service.Artist("spotiflac-qobuz-web", "qobuz:8", ("Glass Weather", ["Neon"]));
        var listed = new MusicBrainzPages().Artist(Act, "https://www.deezer.com/artist/1", "https://open.qobuz.com/artist/7",
            "https://www.qobuz.com/us-en/interpreter/artist/7", "https://tidal.com/artist/3", "https://www.discogs.com/artist/9");
        var index = ArtistIndex(service.Gateway.Object, musicBrainz: listed.Client.Object);
        await index.RecordCandidatesAsync(_first, ["Artist"], [.. service.Artists,
            new() { Name = "Artist", ExternalProvider = "deezer", ExternalId = "1" }, new() { Name = "Artist", ExternalProvider = "tidal", ExternalId = "3" }]);

        Assert.True(await index.ProveByMusicBrainzAsync(_first, "Artist", default));

        var proof = await index.ReadProofAsync(_first, "Artist");
        Assert.Equal(["1", "3", "qobuz:7"], proof.Songs.Select(link => link.ArtistId).Order());
        Assert.Equal(proof.Songs, proof.MusicBrainz);
        Assert.Equal(("musicbrainz", null), (proof.By("qobuz", "7"), proof.By("qobuz", "8")));
        // Search and the page read what was saved; no question about these is left, and only the namesake waits for a person.
        Assert.Equal(3, (await index.ReadSavedAsync(_first, ["Artist"]))["Artist"].Count);
        var review = (await index.ReadReviewAsync(_first, ["Artist"]))["Artist"];
        Assert.Equal("qobuz:8", Assert.Single(review.Candidates).ArtistId);
        Assert.Equal(3, review.MusicBrainz.Count);
        // No service was asked, and a second time nobody is.
        Assert.Equal(0, service.Reads);
        var asked = listed.Asked;
        Assert.True(await index.ProveByMusicBrainzAsync(_first, "Artist", default, onlyDue: true));
        Assert.Equal(asked, listed.Asked);
        _clock.UtcNow += LibraryArtistIndex.PagesFor;
        Assert.True(await index.ProveByMusicBrainzAsync(_first, "Artist", default, onlyDue: true));
        Assert.True(listed.Asked > asked);
    }

    [Fact]
    public async Task ArtistMusicBrainz_APersonsNotTheSameWinsAndAPageOfTwoArtistsJoinsNothing()
    {
        await TaggedSongAsync("Loose", Act);
        var listed = new MusicBrainzPages().Artist(Act, "https://www.deezer.com/artist/1", "https://tidal.com/artist/3", "https://open.qobuz.com/artist/7")
            .Artist(OtherAct, "https://tidal.com/artist/3");
        var index = ArtistIndex(musicBrainz: listed.Client.Object);
        await index.RecordCandidatesAsync(_first, ["Artist"], [new() { Name = "Artist", ExternalProvider = "deezer", ExternalId = "1" },
            new() { Name = "Artist", ExternalProvider = "tidal", ExternalId = "3" }, new() { Name = "Artist", ExternalProvider = "qobuz", ExternalId = "7" }]);
        Assert.True(await index.SetFixAsync(_first, "Artist", "deezer", "1", false));

        await index.ProveByMusicBrainzAsync(_first, "Artist", default);

        Assert.Equal("7", Assert.Single(await index.ReadAsync(_first, "Artist")).ArtistId);
        Assert.Equal("7", Assert.Single((await index.ReadSavedAsync(_first, ["Artist"]))["Artist"]).ArtistId);
        Assert.True(await index.SetFixAsync(_first, "Artist", "deezer", "1", null));
        Assert.Equal(["1", "7"], (await index.ReadAsync(_first, "Artist")).Select(link => link.ArtistId).Order());
    }

    [Fact]
    public async Task ArtistMusicBrainz_WithoutAnIdInTheFilesATiedServiceArtistNamesTheArtist()
    {
        // The library has one untagged song, and its recording ties the artist on Deezer.
        await ArtistSongAsync("Loose", "1");
        var listed = new MusicBrainzPages().Artist(Act, "https://www.deezer.com/artist/1", "https://tidal.com/artist/3", "https://music.apple.com/fr/artist/5");
        var index = ArtistIndex(musicBrainz: listed.Client.Object);
        await index.RecordCandidatesAsync(_first, ["Artist"], [new() { Name = "Artist", ExternalProvider = "tidal", ExternalId = "3" },
            new() { Name = "Artist", ExternalProvider = "apple-musickit", ExternalId = "5" }]);

        await index.ProveByMusicBrainzAsync(_first, "Artist", default);

        var proof = await index.ReadProofAsync(_first, "Artist");
        Assert.Equal(["1", "3", "5"], proof.Songs.Select(link => link.ArtistId).Order());
        // What a shared recording shows stays told as shared songs.
        Assert.Equal(("songs", "musicbrainz", "musicbrainz"), (proof.By("deezer", "1"), proof.By("tidal", "3"), proof.By("apple-musickit", "5")));
        // It all stands by that one tie.
        Assert.True(await index.SetFixAsync(_first, "Artist", "deezer", "1", false));
        Assert.Empty(await index.ReadAsync(_first, "Artist"));
        Assert.True(await index.SetFixAsync(_first, "Artist", "deezer", "1", null));
        Assert.Equal(3, (await index.ReadAsync(_first, "Artist")).Count);
        await using (var db = _factory.CreateDbContext()) await db.LibraryTracks.ExecuteDeleteAsync();
        Assert.Empty(await index.ReadAsync(_first, "Artist"));
    }

    [Fact]
    public async Task ArtistMusicBrainz_AnUnclearArtistOrOnlyANameJoinsNothing()
    {
        Artist[] found = [new() { Name = "Artist", ExternalProvider = "deezer", ExternalId = "1" }, new() { Name = "Artist", ExternalProvider = "tidal", ExternalId = "3" }];
        var listed = new MusicBrainzPages().Artist(Act, "https://www.deezer.com/artist/1", "https://tidal.com/artist/3").Artist(OtherAct, "https://www.deezer.com/artist/1");
        var index = ArtistIndex(musicBrainz: listed.Client.Object);
        // Only the name agrees: nobody is asked.
        await ArtistSongAsync("Untagged", null);
        await index.RecordCandidatesAsync(_first, ["Artist"], found);
        await index.ProveByMusicBrainzAsync(_first, "Artist", default);
        Assert.Equal(0, listed.Asked);
        // The tied page is listed for two artists, so it doesn't say which one this is.
        Assert.True(await index.SetFixAsync(_first, "Artist", "deezer", "1", true));
        await index.ProveByMusicBrainzAsync(_first, "Artist", default);
        Assert.Equal("1", Assert.Single(await index.ReadAsync(_first, "Artist")).ArtistId);
        Assert.True(await index.SetFixAsync(_first, "Artist", "deezer", "1", null));
        // The library has two acts of this name.
        await TaggedSongAsync("Loose", Act);
        await TaggedSongAsync("Other", OtherAct);
        await index.ProveByMusicBrainzAsync(_first, "Artist", default);
        Assert.Empty(await index.ReadAsync(_first, "Artist"));
    }

    [Fact]
    public async Task ArtistMusicBrainz_TellsTwoArtistsWithTheAlbumApartAndLeavesWhatAnAlbumTied()
    {
        await LibraryAlbumAsync("Lanterns Over Kelp", ProofTitles);
        var service = new ProofService();
        service.Artist("deezer", "1", ("Lanterns Over Kelp", ProofTitles));
        service.Artist("deezer", "4", ("Lanterns Over Kelp", ProofTitles));
        service.Artist("ytmusic", "topic", ("Lanterns Over Kelp", ProofTitles));
        var listed = new MusicBrainzPages().Artist(Act, "https://www.deezer.com/artist/1", "https://music.youtube.com/channel/channel");
        var index = ArtistIndex(service.Gateway.Object, musicBrainz: listed.Client.Object);
        await index.ProveByAlbumsAsync(_first, "Artist", default);
        Assert.Equal("topic", Assert.Single(await index.ReadAsync(_first, "Artist")).ArtistId);

        await TaggedSongAsync("Loose", Act);
        await index.RecordCandidatesAsync(_first, ["Artist"], [new() { Name = "Artist", ExternalProvider = "ytmusic", ExternalId = "channel" }]);
        await index.ProveByMusicBrainzAsync(_first, "Artist", default);

        // Both have the album on Deezer, and MusicBrainz knows which one is meant. YouTube Music has two pages for the artist.
        Assert.Equal(["1", "channel", "topic"], (await index.ReadAsync(_first, "Artist")).Select(link => link.ArtistId).Order());
        var proof = await index.ReadProofAsync(_first, "Artist");
        Assert.Equal(("songs", null, "musicbrainz"), (proof.By("deezer", "1"), proof.By("deezer", "4"), proof.By("ytmusic", "channel")));
        Assert.Equal(["1", "topic"], proof.Albums.Select(album => album.ArtistId).Order());
    }

    [Fact]
    public async Task ArtistMusicBrainz_OfSeveralPagesOnOneServiceOnlyThoseWithSharedSongsCount()
    {
        await LibraryAlbumAsync("Lanterns Over Kelp", ProofTitles);
        await TaggedSongAsync("Loose", Act);
        var service = new ProofService();
        service.Artist("deezer", "1", ("Lanterns Over Kelp", ProofTitles));
        service.Artist("deezer", "2", ("Trenches", ["Curbs", "Zuko", "Bend", "Extra"]));
        service.Artist("qobuz", "7", ("Lanterns Over Kelp", ProofTitles));
        service.Artist("qobuz", "8", ("Lanterns Over Kelp", ProofTitles));
        service.Artist("qobuz", "9", ("Lanterns Over Kelp", ProofTitles));
        var listed = new MusicBrainzPages().Artist(Act, "https://www.deezer.com/artist/1", "https://www.deezer.com/artist/2",
            "https://open.qobuz.com/artist/7", "https://open.qobuz.com/artist/8", "https://tidal.com/artist/3");
        var index = ArtistIndex(service.Gateway.Object, musicBrainz: listed.Client.Object);
        await index.RecordCandidatesAsync(_first, ["Artist"], [.. service.Artists, new() { Name = "Artist", ExternalProvider = "tidal", ExternalId = "3" }]);

        await index.ProveByMusicBrainzAsync(_first, "Artist", default);
        Assert.Equal("3", Assert.Single(await index.ReadAsync(_first, "Artist")).ArtistId);

        await index.ProveByAlbumsAsync(_first, "Artist", default);
        // Deezer's second page is a namesake's. Qobuz has two pages for the artist, and a third one nobody lists.
        Assert.Equal(["1", "3", "7", "8"], (await index.ReadAsync(_first, "Artist")).Select(link => link.ArtistId).Order());
        Assert.Equal(["2", "9"], (await index.ReadReviewAsync(_first, ["Artist"]))["Artist"].Candidates.Select(candidate => candidate.ArtistId).Order());
    }

    [Fact]
    public async Task ArtistMusicBrainz_PagesStayWithTheArtistTheFilesNameAndABusyServerTakesNothingAway()
    {
        var song = await TaggedSongAsync("Loose", Act);
        var listed = new MusicBrainzPages().Artist(Act, "https://www.deezer.com/artist/1").Artist(OtherAct, "https://www.deezer.com/artist/2");
        var index = ArtistIndex(musicBrainz: listed.Client.Object);
        await index.RecordCandidatesAsync(_first, ["Artist"], [new() { Name = "Artist", ExternalProvider = "deezer", ExternalId = "1" },
            new() { Name = "Artist", ExternalProvider = "deezer", ExternalId = "2" }]);
        await index.ProveByMusicBrainzAsync(_first, "Artist", default);
        Assert.Equal("1", Assert.Single(await index.ReadAsync(_first, "Artist")).ArtistId);
        // More songs change nothing.
        await TaggedSongAsync("Second", Act);
        Assert.Equal("1", Assert.Single(await index.ReadAsync(_first, "Artist")).ArtistId);
        listed.Busy = true;
        Assert.False(await index.ProveByMusicBrainzAsync(_first, "Artist", default));
        Assert.Equal("1", Assert.Single(await index.ReadAsync(_first, "Artist")).ArtistId);

        // The files are tagged as another act now, so the first one's page goes at once and the right one comes with the next answer.
        await using (var db = _factory.CreateDbContext())
            await db.LibraryTracks.ExecuteUpdateAsync(set => set.SetProperty(row => row.MusicBrainzArtistId, OtherAct).SetProperty(row => row.Revision, row => row.Revision + 1));
        Assert.Empty(await index.ReadAsync(_first, "Artist"));
        listed.Busy = false;
        await index.ProveByMusicBrainzAsync(_first, "Artist", default, onlyDue: true);
        Assert.Equal("2", Assert.Single(await index.ReadAsync(_first, "Artist")).ArtistId);
        Assert.NotEqual(Guid.Empty, song.Id);
    }

    [Fact]
    public async Task ArtistMusicBrainz_AServiceNoSearchHasFoundYetIsJoinedByItsSourceHere()
    {
        await TaggedSongAsync("Loose", Act);
        var listed = new MusicBrainzPages().Artist(Act, "https://www.deezer.com/artist/1", "https://tidal.com/artist/3");
        var registry = new Mock<IProviderRegistry>();
        registry.Setup(item => item.FindByCapability(ProviderCapabilityKind.Metadata, false)).Returns([new ProviderDescriptor("spotiflac-deezer", "Deezer",
            "Fixture", ProviderOrigin.Extension, "1", "1", [new ProviderCapabilityDescriptor(ProviderCapabilityKind.Metadata,
                ProviderCapabilitySupportState.Supported, ProviderAccountRequirement.None, "1", ["searchArtists"])], new ProviderPermissionDescriptor())]);
        registry.Setup(item => item.ResolveProviderId(It.IsAny<string>())).Returns((string id) => id);
        var index = ArtistIndex(registry: registry.Object, musicBrainz: listed.Client.Object);

        await index.ProveByMusicBrainzAsync(_first, "Artist", default);

        // Nothing here reads Tidal, so its page is of no use to anyone.
        Assert.Equal(new LibraryArtistLink("spotiflac-deezer", "deezer:1"), Assert.Single(await index.ReadAsync(_first, "Artist")));
    }

    [Fact]
    public async Task ArtistMusicBrainz_TheJobAsksItFirstAndComesBackWhenItIsBusy()
    {
        await TaggedSongAsync("Loose", Act);
        var service = new ProofService();
        service.Artist("deezer", "1", ("Glass Weather", ["Neon"]));
        var listed = new MusicBrainzPages { Busy = true }.Artist(Act, "https://www.deezer.com/artist/1");
        var index = ArtistIndex(service.Gateway.Object, musicBrainz: listed.Client.Object);
        var links = new LibraryArtistLinks(index, _queue, _clock);
        await links.RequestAsync(_first, "Artist", default);
        Assert.True(await links.IsCheckingAsync(_first, "Artist", default));
        // Behind a long queue nobody waits for it, but it's still to come.
        _clock.UtcNow = _clock.UtcNow.AddMinutes(2);
        Assert.False(await links.IsCheckingAsync(_first, "Artist", default));
        Assert.True(await links.IsCheckingOrQueuedAsync(_first, "Artist", default));
        await index.RecordCandidatesAsync(_first, ["Artist"], service.Artists);
        var claim = (await _queue.ClaimNextAsync("artist-links", [LibraryArtistLinks.JobType]))!;
        Assert.True(await links.IsCheckingAsync(_first, "Artist", default));

        var done = await new LibraryArtistLinkJobHandler(index).ExecuteAsync(new(claim, Mock.Of<IServiceProvider>()), default);
        await _queue.CompleteAsync(claim, done);

        Assert.Equal(DurableJobCompletionKind.Deferred, done.Kind);
        // The comparing is done; only MusicBrainz is waited for.
        Assert.False(await links.IsCheckingAsync(_first, "Artist", default));
        Assert.False(await links.IsCheckingOrQueuedAsync(_first, "Artist", default));
        listed.Busy = false;
        _clock.UtcNow = _clock.UtcNow.AddMinutes(11);
        Assert.Equal(1, await RunArtistJobsAsync(index));
        Assert.Equal("musicbrainz", (await index.ReadProofAsync(_first, "Artist")).By("deezer", "1"));
        Assert.False(await links.IsCheckingAsync(_first, "Artist", default));
    }

    [Fact]
    public async Task ArtistAlbumProof_AServiceThatAnswersAfterTheDaysComparisonIsComparedTheSameDay()
    {
        await ArtistSongAsync("Loose", "tied");
        var service = new ProofService();
        (string, string[])[] releases = [("Lanterns Over Kelp", ProofTitles), ("Tidepool Static", ["Neon", "Glass", "Wire", "Static"]), ("Loose", ["Loose"])];
        service.Artist("deezer", "tied", releases);
        service.Artist("qobuz", "quick", releases);
        var index = ArtistIndex(service.Gateway.Object);
        var links = new LibraryArtistLinks(index, _queue, _clock);
        await links.RequestAsync(_first, "Artist", default);
        Assert.Equal(1, await RunArtistJobsAsync(index));
        Assert.Equal(["quick", "tied"], (await index.ReadAsync(_first, "Artist")).Select(link => link.ArtistId).Order());

        // A slow service names the artist only now. Searching again and again asks for one comparison.
        service.Artist("tidal", "slow", releases);
        for (var search = 0; search < 3; search++) await links.RecordCandidatesAsync(_first, ["Artist"], service.Artists, default);
        Assert.Equal(1, await RunArtistJobsAsync(index));

        Assert.Equal(["quick", "slow", "tied"], (await index.ReadAsync(_first, "Artist")).Select(link => link.ArtistId).Order());
        Assert.Equal([1, 1], new[] { "quick", "slow" }.Select(service.AlbumLists));
        await links.RecordCandidatesAsync(_first, ["Artist"], service.Artists, default);
        Assert.Equal(0, await RunArtistJobsAsync(index));
    }

    [Fact]
    public async Task ArtistAlbumProof_AServiceThatIsDownIsAskedOnceMoreAndThenLeftForTomorrow()
    {
        await ArtistSongAsync("Loose", "tied");
        var service = new ProofService { Down = "qobuz" };
        service.Artist("deezer", "tied", ("Loose", ["Loose"]));
        service.Artist("qobuz", "unreachable", ("Loose", ["Loose"]));
        var index = ArtistIndex(service.Gateway.Object);
        var links = new LibraryArtistLinks(index, _queue, _clock);
        await links.RequestAsync(_first, "Artist", default);
        var runs = 0;
        for (var search = 0; search < 6; search++)
        {
            await links.RecordCandidatesAsync(_first, ["Artist"], service.Artists, default);
            runs += await RunArtistJobsAsync(index);
        }
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task ArtistAlbumProof_TheFirstSameArtistAnswerLetsItSpeakForTheOthers()
    {
        // The library's own album agrees with nobody's, so everything was compared for nothing before a person answered.
        await LibraryAlbumAsync("Home Recordings", "One", "Two", "Three", "Four");
        var service = new ProofService();
        (string, string[])[] releases = [("Lanterns Over Kelp", ProofTitles), ("Tidepool Static", ["Neon", "Glass", "Wire", "Static"]), ("Loose", ["Loose"])];
        service.Artist("deezer", "real", releases);
        service.Artist("qobuz", "same", releases);
        service.Artist("tidal", "namesake", ("Glass Weather", ["Neon", "Glass", "Wire", "Static"]));
        var index = ArtistIndex(service.Gateway.Object);
        var links = new LibraryArtistLinks(index, _queue, _clock);
        await links.RequestAsync(_first, "Artist", default);
        await RunArtistJobsAsync(index);
        Assert.Empty(await index.ReadAsync(_first, "Artist"));

        Assert.True(await links.SetFixAsync(_first, "Artist", "deezer", "real", true, default));
        Assert.Equal(1, await RunArtistJobsAsync(index));

        Assert.Equal(["real", "same"], (await index.ReadAsync(_first, "Artist")).Select(link => link.ArtistId).Order());
        Assert.Equal("namesake", Assert.Single((await index.ReadReviewAsync(_first, ["Artist"]))["Artist"].Candidates).ArtistId);
        // A second answer has nothing new to say about the rest.
        Assert.True(await links.SetFixAsync(_first, "Artist", "tidal", "namesake", true, default));
        Assert.Equal(0, await RunArtistJobsAsync(index));
    }

    [Fact]
    public async Task ArtistAlbumProof_AnAnswerGivenWhileTheArtistIsStillComparedCountsRightAfter()
    {
        await LibraryAlbumAsync("Home Recordings", "One", "Two", "Three", "Four");
        var service = new ProofService { Hold = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        (string, string[])[] releases = [("Lanterns Over Kelp", ProofTitles), ("Tidepool Static", ["Neon", "Glass", "Wire", "Static"]), ("Loose", ["Loose"])];
        service.Artist("deezer", "real", releases);
        service.Artist("qobuz", "same", releases);
        var index = ArtistIndex(service.Gateway.Object);
        var links = new LibraryArtistLinks(index, _queue, _clock);
        var handler = new LibraryArtistLinkJobHandler(index);
        await links.RequestAsync(_first, "Artist", default);
        var first = (await _queue.ClaimNextAsync("artist-links", [LibraryArtistLinks.JobType]))!;
        var comparing = handler.ExecuteAsync(new(first, Mock.Of<IServiceProvider>()), default);
        await service.Reading.Task.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.True(await links.SetFixAsync(_first, "Artist", "deezer", "real", true, default));
        var second = (await _queue.ClaimNextAsync("artist-links", [LibraryArtistLinks.JobType]))!;
        var waits = await handler.ExecuteAsync(new(second, Mock.Of<IServiceProvider>()), default);
        Assert.Equal(DurableJobCompletionKind.Deferred, waits.Kind);
        await _queue.CompleteAsync(second, waits);
        service.Hold.SetResult();
        await _queue.CompleteAsync(first, await comparing);
        Assert.Equal("real", Assert.Single(await index.ReadAsync(_first, "Artist")).ArtistId);
        Assert.True(await links.IsCheckingAsync(_first, "Artist", default));

        _clock.UtcNow = _clock.UtcNow.AddSeconds(11);
        Assert.Equal(1, await RunArtistJobsAsync(index));
        Assert.Equal(["real", "same"], (await index.ReadAsync(_first, "Artist")).Select(link => link.ArtistId).Order());
        Assert.False(await links.IsCheckingAsync(_first, "Artist", default));
    }

    [Fact]
    public async Task ArtistMusicBrainz_AServerThatStaysBusyIsLeftForTheNextVisit()
    {
        await TaggedSongAsync("Loose", Act);
        var index = ArtistIndex(new ProofService().Gateway.Object, musicBrainz: new MusicBrainzPages { Busy = true }.Client.Object);
        var links = new LibraryArtistLinks(index, _queue, _clock);
        await links.RequestAsync(_first, "Artist", default);
        var runs = 0;
        for (var wait = 0; wait < 20; wait++)
        {
            runs += await RunArtistJobsAsync(index);
            _clock.UtcNow = _clock.UtcNow.AddMinutes(11);
        }
        Assert.Equal(6, runs);
        await using var db = _factory.CreateDbContext();
        Assert.Equal(DurableJobState.Succeeded, (await db.Jobs.SingleAsync(job => job.Type == LibraryArtistLinks.JobType)).State);
        Assert.Null((await index.ReadProofAsync(_first, "Artist")).MusicBrainzAskedAt);
    }

    [Fact]
    public async Task ArtistMusicBrainz_WhenTheFilesLoseTheirIdATiedArtistIsAskedForInstead()
    {
        await TaggedSongAsync("Loose", Act);
        var listed = new MusicBrainzPages().Artist(Act, "https://www.deezer.com/artist/1", "https://tidal.com/artist/3");
        var index = ArtistIndex(musicBrainz: listed.Client.Object);
        await index.RecordCandidatesAsync(_first, ["Artist"], [new() { Name = "Artist", ExternalProvider = "deezer", ExternalId = "1" },
            new() { Name = "Artist", ExternalProvider = "tidal", ExternalId = "3" }]);
        await index.ProveByMusicBrainzAsync(_first, "Artist", default);
        Assert.Equal(2, (await index.ReadAsync(_first, "Artist")).Count);
        await using (var db = _factory.CreateDbContext())
            await db.LibraryTracks.ExecuteUpdateAsync(set => set.SetProperty(row => row.MusicBrainzArtistId, (string?)null).SetProperty(row => row.Revision, row => row.Revision + 1));
        Assert.Empty(await index.ReadAsync(_first, "Artist"));

        Assert.True(await index.SetFixAsync(_first, "Artist", "deezer", "1", true));
        await index.ProveByMusicBrainzAsync(_first, "Artist", default, onlyDue: true);
        Assert.Equal(["1", "3"], (await index.ReadAsync(_first, "Artist")).Select(link => link.ArtistId).Order());
    }

    private async Task<int> RunArtistJobsAsync(LibraryArtistIndex index)
    {
        for (var ran = 0; ; ran++)
        {
            if (await _queue.ClaimNextAsync("artist-links", [LibraryArtistLinks.JobType]) is not { } claim) return ran;
            await _queue.CompleteAsync(claim, await new LibraryArtistLinkJobHandler(index).ExecuteAsync(new(claim, Mock.Of<IServiceProvider>()), default));
        }
    }

    private async Task<LibraryTrackRecord> TaggedSongAsync(string title, string musicBrainzArtist)
    {
        var song = await ArtistSongAsync(title, null);
        await using var db = _factory.CreateDbContext();
        await db.LibraryTracks.Where(row => row.Id == song.Id).ExecuteUpdateAsync(set => set.SetProperty(row => row.MusicBrainzArtistId, musicBrainzArtist));
        return song;
    }

    // MusicBrainz with the pages it lists for each artist.
    private sealed class MusicBrainzPages
    {
        private readonly Dictionary<string, string[]> _pages = [];
        public Mock<IMusicBrainzCatalogClient> Client { get; } = new();
        public bool Busy { get; set; }
        public int Asked { get; private set; }

        public MusicBrainzPages()
        {
            Client.Setup(item => item.LookupArtistAddressesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string id, CancellationToken _) => Answer() && _pages.TryGetValue(id, out var pages) ? new(id, pages) : null);
            Client.Setup(item => item.LookupAddressArtistsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyCollection<string> addresses, CancellationToken _) => Answer() ? addresses.Distinct()
                    .Select(address => (address, Artists: _pages.Where(artist => artist.Value.Contains(address)).Select(artist => artist.Key).ToArray()))
                    .Where(item => item.Artists.Length > 0).ToDictionary(item => item.address, item => (IReadOnlyList<string>)item.Artists) : null);
        }

        public MusicBrainzPages Artist(string id, params string[] addresses)
        {
            _pages[id] = addresses;
            return this;
        }

        private bool Answer()
        {
            Asked++;
            return Busy ? throw new MusicBrainzLookupException(MusicBrainzService.BusyCode, "busy", true) : true;
        }
    }
}
