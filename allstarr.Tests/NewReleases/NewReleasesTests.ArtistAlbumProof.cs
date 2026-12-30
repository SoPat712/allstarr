using allstarr.Providers.Contracts;
using allstarr.Core.Jobs;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed partial class NewReleasesTests
{
    private static readonly string[] ProofTitles = ["Kelp", "Undertow", "Salt Lamp", "Harbor Wall", "Slack Tide"];

    [Fact]
    public async Task ArtistAlbumProof_JoinsTheOneNamesakeWhoseAlbumHasTheLibrarysSongs()
    {
        await LibraryAlbumAsync("Lanterns Over Kelp", ProofTitles);
        var service = new ProofService();
        service.Artist("deezer", "real", ("Lanterns Over Kelp (Deluxe Edition)", [.. ProofTitles, "Bonus Lamp"]));
        service.Artist("deezer", "namesake", ("Lanterns Over Kelp", ["Neon", "Glass", "Wire", "Static", "Chrome"]));
        var index = ArtistIndex(service.Gateway.Object);
        Assert.Empty(await index.ReadAsync(_first, "Artist"));

        await index.ProveByAlbumsAsync(_first, "Artist", default);

        var proof = await index.ReadProofAsync(_first, "Artist");
        Assert.Equal(new LibraryArtistLink("deezer", "real"), Assert.Single(proof.Songs));
        Assert.Equal(new LibraryArtistAlbum("deezer", "real", "Lanterns Over Kelp"), Assert.Single(proof.Albums));
        // Search reads saved links, so it hides the service's row from here on.
        Assert.Equal(new LibraryArtistLink("deezer", "real"), Assert.Single((await index.ReadSavedAsync(_first, ["Artist"]))["Artist"]));
        // Only the other one is left for a person.
        Assert.Equal("namesake", Assert.Single((await index.ReadReviewAsync(_first, ["Artist"]))["Artist"].Candidates).ArtistId);
        // Reading asks no service, and what was compared is not compared again.
        var reads = service.Reads;
        await index.ProveByAlbumsAsync(_first, "Artist", default);
        Assert.Equal(reads, service.Reads);
    }

    [Fact]
    public async Task ArtistAlbumProof_AnAlbumOfTheSameTitleWithOtherSongsLengthsOrVersionsProvesNothing()
    {
        await LibraryAlbumAsync("Lanterns Over Kelp", ProofTitles);
        var service = new ProofService();
        service.Artist("deezer", "other-songs", ("Lanterns Over Kelp", ["Neon", "Glass", "Wire", "Static", "Chrome"]));
        service.Artist("qobuz", "other-lengths", ("Lanterns Over Kelp", ProofTitles), seconds: 240);
        service.Artist("tidal", "live-takes", ("Lanterns Over Kelp", [.. ProofTitles.Select(title => title + " (Live)")]));
        // The name is what is in question, so a song agreeing by its artist's name alone is no evidence.
        service.Artist("apple-musickit", "no-lengths", ("Lanterns Over Kelp", ProofTitles), seconds: null);
        service.Artist("spotify", "part-of-them", ("Lanterns Over Kelp", ["Kelp", "Undertow", "Salt Lamp", "Neon", "Chrome"]));
        var index = ArtistIndex(service.Gateway.Object);

        await index.ProveByAlbumsAsync(_first, "Artist", default);

        Assert.Empty(await index.ReadAsync(_first, "Artist"));
        Assert.Equal(5, (await index.ReadReviewAsync(_first, ["Artist"]))["Artist"].Candidates.Count);
    }

    [Theory]
    // Two thirds of the library album's songs: a bonus track or two of its own don't make it another album.
    [InlineData(6, true)]
    [InlineData(5, false)]
    public async Task ArtistAlbumProof_MostOfTheAlbumsSongsAreEnough(int shared, bool proven)
    {
        string[] titles = [.. ProofTitles, "Low Water", "Buoy", "Night Ferry"];
        await LibraryAlbumAsync("Lanterns Over Kelp", titles);
        var service = new ProofService();
        service.Artist("deezer", "real", ("Lanterns Over Kelp", [.. titles.Take(shared), .. new[] { "Neon", "Glass", "Wire" }.Take(titles.Length - shared)]));
        var index = ArtistIndex(service.Gateway.Object);

        await index.ProveByAlbumsAsync(_first, "Artist", default);

        Assert.Equal(proven, (await index.ReadAsync(_first, "Artist")).Count == 1);
    }

    [Fact]
    public async Task ArtistAlbumProof_ASelfTitledAlbumCountsBecauseItsSongsProveIt()
    {
        await LibraryAlbumAsync("Artist", ProofTitles);
        var service = new ProofService();
        service.Artist("deezer", "real", ("Artist", ProofTitles));
        service.Artist("qobuz", "namesake", ("Artist", ["Neon", "Glass", "Wire", "Static"]));
        var index = ArtistIndex(service.Gateway.Object);

        await index.ProveByAlbumsAsync(_first, "Artist", default);

        Assert.Equal(new LibraryArtistLink("deezer", "real"), Assert.Single(await index.ReadAsync(_first, "Artist")));
    }

    [Fact]
    public async Task ArtistAlbumProof_ASingleIsEnoughWhenItsSongIsJustAsLong()
    {
        // All the library has of the artist: one single, without a recording code.
        await LibraryAlbumAsync("Slack Tide", "Slack Tide");
        var service = new ProofService();
        service.Artist("deezer", "real", ("Lanterns Over Kelp", ProofTitles), ("Slack Tide", ["Slack Tide"]));
        service.Artist("qobuz", "real-too", ("Slack Tide", ["Slack Tide", "Slack Tide (Instrumental)"]));
        service.Artist("tidal", "longer", ("Slack Tide", ["Slack Tide"]), 184);
        service.Artist("spotify", "on-another-release", ("Lanterns Over Kelp", ProofTitles));
        service.Artist("beatport", "another-version", ("Slack Tide", ["Slack Tide (Live)"]));
        service.Artist("amazon-music", "one", ("Slack Tide", ["Slack Tide"]));
        service.Artist("amazon-music", "two", ("Slack Tide", ["Slack Tide"]));
        var index = ArtistIndex(service.Gateway.Object);

        await index.ProveByAlbumsAsync(_first, "Artist", default);

        Assert.Equal(["real", "real-too"], (await index.ReadAsync(_first, "Artist")).Select(link => link.ArtistId).Order());
        Assert.Equal(["another-version", "longer", "on-another-release", "one", "two"],
            (await index.ReadReviewAsync(_first, ["Artist"]))["Artist"].Candidates.Select(candidate => candidate.ArtistId).Order());
        var reads = service.Reads;
        await index.ProveByAlbumsAsync(_first, "Artist", default);
        Assert.Equal(reads, service.Reads);

        await using (var db = _factory.CreateDbContext())
            await db.LibraryTracks.Where(track => track.Title == "Slack Tide").ExecuteDeleteAsync();
        await ArtistSongAsync("Something New", null);
        Assert.Empty(await index.ReadAsync(_first, "Artist"));
    }

    [Theory]
    [InlineData("Home", "Home")]
    [InlineData("Artist", "Undertow")]
    [InlineData("Tide EP", "Undertow", "Salt Lamp", "Harbor Wall")]
    public async Task ArtistAlbumProof_AFewSongsProveNothingUnderATitleManyActsUseOrWhenOneIsMissing(string album, params string[] titles)
    {
        await LibraryAlbumAsync(album, titles);
        var service = new ProofService();
        service.Artist("deezer", "unsure", (album, titles.Length == 1 ? titles : [.. titles[1..], "Kelp"]));
        var index = ArtistIndex(service.Gateway.Object);

        await index.ProveByAlbumsAsync(_first, "Artist", default);

        Assert.Empty(await index.ReadAsync(_first, "Artist"));
    }

    [Fact]
    public async Task ArtistAlbumProof_APersonsAnswerWinsAndTakingItBackLetsTheProofDecide()
    {
        await LibraryAlbumAsync("Lanterns Over Kelp", ProofTitles);
        var service = new ProofService();
        service.Artist("deezer", "real", ("Lanterns Over Kelp", ProofTitles));
        service.Artist("deezer", "namesake", ("Glass Weather", ["Neon", "Glass", "Wire", "Static"]));
        var index = ArtistIndex(service.Gateway.Object);
        // Answered before the albums were ever compared.
        Assert.True(await index.SetFixAsync(_first, "Artist", "deezer", "real", false));
        await index.ProveByAlbumsAsync(_first, "Artist", default);
        Assert.Empty(await index.ReadAsync(_first, "Artist"));
        Assert.Empty((await index.ReadSavedAsync(_first, ["Artist"]))["Artist"]);

        // An answered artist was no candidate, so its albums are compared once a search or a page has shown it again.
        Assert.True(await index.SetFixAsync(_first, "Artist", "deezer", "real", null));
        await index.RecordCandidatesAsync(_first, ["Artist"], service.Artists);
        await index.ProveByAlbumsAsync(_first, "Artist", default);
        Assert.Equal("real", Assert.Single(await index.ReadAsync(_first, "Artist")).ArtistId);

        // "The other one is the artist" replaces what the album said, until it is taken back.
        Assert.True(await index.SetFixAsync(_first, "Artist", "deezer", "namesake", true));
        Assert.Equal("namesake", Assert.Single(await index.ReadAsync(_first, "Artist")).ArtistId);
        Assert.Equal("namesake", Assert.Single((await index.ReadSavedAsync(_first, ["Artist"]))["Artist"]).ArtistId);
        Assert.True(await index.SetFixAsync(_first, "Artist", "deezer", "namesake", null));
        Assert.Equal("real", Assert.Single((await index.ReadSavedAsync(_first, ["Artist"]))["Artist"]).ArtistId);
    }

    [Fact]
    public async Task ArtistAlbumProof_TwoNamesakesWithTheAlbumAreLeftToAPerson()
    {
        await LibraryAlbumAsync("Lanterns Over Kelp", ProofTitles);
        var service = new ProofService();
        service.Artist("deezer", "one", ("Lanterns Over Kelp", ProofTitles));
        service.Artist("deezer", "two", ("Lanterns Over Kelp", ProofTitles));
        // Another service has just the one.
        service.Artist("qobuz", "only", ("Lanterns Over Kelp", ProofTitles));
        var index = ArtistIndex(service.Gateway.Object);

        await index.ProveByAlbumsAsync(_first, "Artist", default);

        Assert.Equal([new LibraryArtistLink("qobuz", "only")], await index.ReadAsync(_first, "Artist"));
        Assert.Equal(["one", "two"], (await index.ReadReviewAsync(_first, ["Artist"]))["Artist"].Candidates.Select(item => item.ArtistId).Order());
        // Ruling one of them out leaves the other proven.
        Assert.True(await index.SetFixAsync(_first, "Artist", "deezer", "one", false));
        Assert.Contains(new LibraryArtistLink("deezer", "two"), await index.ReadAsync(_first, "Artist"));
        Assert.True(await index.SetFixAsync(_first, "Artist", "deezer", "one", null));
        Assert.Equal([new LibraryArtistLink("qobuz", "only")], await index.ReadAsync(_first, "Artist"));
    }

    [Fact]
    public async Task ArtistAlbumProof_JoinsNothingWhereSharedIsrcsSpeakForAnotherArtist()
    {
        await LibraryAlbumAsync("Lanterns Over Kelp", ProofTitles);
        var service = new ProofService();
        service.Artist("deezer", "album-match", ("Lanterns Over Kelp", ProofTitles));
        var index = ArtistIndex(service.Gateway.Object);
        await index.ProveByAlbumsAsync(_first, "Artist", default);
        Assert.Equal("album-match", Assert.Single(await index.ReadAsync(_first, "Artist")).ArtistId);

        // One shared song each is no majority, so the songs tie nobody, but they do not agree with the album either.
        await ArtistSongAsync("Loose", "voted");
        await ArtistSongAsync("Stray", "album-match");
        Assert.Empty(await index.ReadAsync(_first, "Artist"));
        Assert.Empty((await index.ReadSavedAsync(_first, ["Artist"]))["Artist"]);

        // With a majority the songs decide, and the album is not asked about on that service.
        await ArtistSongAsync("Drift", "voted");
        await ArtistSongAsync("Ebb", "voted");
        Assert.Equal("voted", Assert.Single(await index.ReadAsync(_first, "Artist")).ArtistId);
        var reads = service.Reads;
        await index.ProveByAlbumsAsync(_first, "Artist", default);
        Assert.Equal(reads, service.Reads);
    }

    [Fact]
    public async Task ArtistAlbumProof_StandsWhileTheLibraryHasTheSongsAndEndsWithThem()
    {
        await LibraryAlbumAsync("Lanterns Over Kelp", ProofTitles);
        var service = new ProofService();
        service.Artist("deezer", "real", ("Lanterns Over Kelp", ProofTitles));
        var index = ArtistIndex(service.Gateway.Object);
        await index.ProveByAlbumsAsync(_first, "Artist", default);

        await ArtistSongAsync("Something New", null);
        Assert.Single(await index.ReadAsync(_first, "Artist"));

        await using (var db = _factory.CreateDbContext())
            await db.LibraryTracks.Where(track => track.Title == "Kelp" || track.Title == "Undertow").ExecuteDeleteAsync();
        Assert.Empty(await index.ReadAsync(_first, "Artist"));
    }

    [Fact]
    public async Task ArtistAlbumProof_AsksAgainOnlyWhenAServiceDidNotAnswer()
    {
        await LibraryAlbumAsync("Lanterns Over Kelp", ProofTitles);
        var service = new ProofService { Down = "qobuz" };
        service.Artist("deezer", "namesake", ("Glass Weather", ["Neon", "Glass", "Wire", "Static"]));
        service.Artist("qobuz", "real", ("Lanterns Over Kelp", ProofTitles));
        // Anyone can upload another act's album under its name.
        service.Artist("soundcloud", "uploader", ("Lanterns Over Kelp", ProofTitles));
        var index = ArtistIndex(service.Gateway.Object);
        await index.ProveByAlbumsAsync(_first, "Artist", default);
        Assert.Empty(await index.ReadAsync(_first, "Artist"));

        service.Down = null;
        await index.ProveByAlbumsAsync(_first, "Artist", default);

        Assert.Equal([new LibraryArtistLink("qobuz", "real")], await index.ReadAsync(_first, "Artist"));
        Assert.Equal(1, service.AlbumLists("namesake"));
        Assert.Equal(0, service.AlbumLists("uploader"));
    }

    [Fact]
    public async Task ArtistAlbumProof_AServiceStillShownTwiceIsComparedInTheBackgroundAfterASearch()
    {
        // Shared songs tie the artist on one service; the other one was never proven, so search showed it as a second row.
        await LibraryAlbumAsync("Lanterns Over Kelp", ProofTitles);
        await ArtistSongAsync("Single", "tied");
        var service = new ProofService();
        service.Artist("deezer", "tied", ("Lanterns Over Kelp", ProofTitles));
        service.Artist("qobuz", "real", ("Lanterns Over Kelp", ProofTitles));
        var index = ArtistIndex(service.Gateway.Object);
        var links = new LibraryArtistLinks(index, _queue, _clock);
        Assert.Equal("tied", Assert.Single(await index.ReadAsync(_first, "Artist")).ArtistId);

        await links.RecordCandidatesAsync(_first, ["Artist"], service.Artists, default);
        await links.RecordCandidatesAsync(_first, ["Artist"], service.Artists, default);
        var claim = (await _queue.ClaimNextAsync("artist-links", [LibraryArtistLinks.JobType]))!;
        Assert.Equal(0, service.Reads);
        var done = await new LibraryArtistLinkJobHandler(index).ExecuteAsync(new(claim, Mock.Of<IServiceProvider>()), default);
        await _queue.CompleteAsync(claim, done);

        Assert.Equal(DurableJobCompletionKind.Succeeded, done.Kind);
        Assert.Equal(["real", "tied"], (await links.ReadSavedAsync(_first, ["Artist"], default))["Artist"].Select(link => link.ArtistId).Order());
        _clock.UtcNow = _clock.UtcNow.AddDays(1);
        await links.RecordCandidatesAsync(_first, ["Artist"], service.Artists, default);
        Assert.Null(await _queue.ClaimNextAsync("artist-links", [LibraryArtistLinks.JobType]));
    }

    [Fact]
    public async Task ArtistAlbumProof_AnArtistTiedByOneSongVouchesForTheOnesWhoseAlbumsItShares()
    {
        // The library has one song of the artist, so its own albums prove nothing.
        await ArtistSongAsync("Loose", "tied");
        var service = new ProofService();
        (string, string[])[] releases = [("Lanterns Over Kelp", ProofTitles), ("Tidepool Static", ["Neon", "Glass", "Wire", "Static", "Chrome"]), ("Loose", ["Loose"])];
        service.Artist("deezer", "tied", releases);
        service.Artist("qobuz", "real", [("Lanterns Over Kelp (Deluxe Edition)", [.. ProofTitles, "Bonus Lamp"]), .. releases[1..]]);
        // The service filed a namesake's album under the tied artist: one shared release is not enough.
        service.Artist("tidal", "one-album", ("Lanterns Over Kelp", ProofTitles), ("Glass Weather", ProofTitles));
        // Titles alone never are.
        service.Artist("spotify", "titles-only", [.. releases.Select(release => (release.Item1, release.Item2.Select(title => title + " Again").ToArray()))]);
        var index = ArtistIndex(service.Gateway.Object);

        await index.ProveByAlbumsAsync(_first, "Artist", default);

        Assert.Equal(["real", "tied"], (await index.ReadAsync(_first, "Artist")).Select(link => link.ArtistId).Order());
        Assert.Equal(["one-album", "titles-only"], (await index.ReadReviewAsync(_first, ["Artist"]))["Artist"].Candidates.Select(item => item.ArtistId).Order());
        var album = Assert.Single((await index.ReadProofAsync(_first, "Artist")).Albums);
        Assert.Equal(("qobuz", "real", "deezer"), (album.ProviderId, album.ArtistId, album.Via));
        Assert.Contains(album.Title, releases.Select(release => release.Item1));
        // The tied artist's albums are listed once for all of them, and nothing is asked again.
        Assert.Equal(1, service.AlbumLists("tied"));
        var reads = service.Reads;
        await index.ProveByAlbumsAsync(_first, "Artist", default);
        Assert.Equal(reads, service.Reads);
    }

    [Fact]
    public async Task ArtistAlbumProof_LookingAtAnArtistsOpenQuestionsComparesAllItsNamesakesInTurn()
    {
        await ArtistSongAsync("Loose", "tied");
        var service = new ProofService();
        (string, string[])[] releases = [("Lanterns Over Kelp", ProofTitles), ("Tidepool Static", ["Neon", "Glass", "Wire", "Static"]), ("Loose", ["Loose"])];
        service.Artist("deezer", "tied", releases);
        // The service names four, and doesn't say how many albums each has.
        foreach (var namesake in new[] { "9", "3", "2" }) service.Artist("qobuz", namesake, ("Glass Weather", ["Neon", "Glass", "Wire", "Static"]));
        service.Artist("qobuz", "1", releases);
        var index = ArtistIndex(service.Gateway.Object);
        var links = new LibraryArtistLinks(index, _queue, _clock);

        // The first three it named come first, the last one with the next visit.
        await VisitAsync();
        Assert.Equal("tied", Assert.Single(await index.ReadAsync(_first, "Artist")).ArtistId);
        Assert.Equal([1, 1, 1, 0], new[] { "9", "3", "2", "1" }.Select(service.AlbumLists));
        _clock.UtcNow = _clock.UtcNow.AddDays(1);
        await VisitAsync();
        Assert.Equal(["1", "tied"], (await index.ReadAsync(_first, "Artist")).Select(link => link.ArtistId).Order());
        Assert.Equal([1, 1, 1, 1], new[] { "9", "3", "2", "1" }.Select(service.AlbumLists));

        _clock.UtcNow = _clock.UtcNow.AddDays(1);
        await links.DiscoverAsync(_first, "Artist", default);
        Assert.Null(await _queue.ClaimNextAsync("artist-links", [LibraryArtistLinks.JobType]));

        async Task VisitAsync()
        {
            await links.DiscoverAsync(_first, "Artist", default);
            var claim = (await _queue.ClaimNextAsync("artist-links", [LibraryArtistLinks.JobType]))!;
            await _queue.CompleteAsync(claim, await new LibraryArtistLinkJobHandler(index).ExecuteAsync(new(claim, Mock.Of<IServiceProvider>()), default));
        }
    }

    [Fact]
    public async Task ArtistAlbumProof_WhatATiedArtistVouchesForEndsWithItsOwnTie()
    {
        await ArtistSongAsync("Loose", "tied");
        var service = new ProofService();
        (string, string[])[] releases = [("Lanterns Over Kelp", ProofTitles), ("Tidepool Static", ["Neon", "Glass", "Wire", "Static"]), ("Loose", ["Loose"])];
        service.Artist("deezer", "tied", releases);
        service.Artist("qobuz", "real", releases);
        var index = ArtistIndex(service.Gateway.Object);
        await index.ProveByAlbumsAsync(_first, "Artist", default);
        Assert.Equal(2, (await index.ReadAsync(_first, "Artist")).Count);

        // Somebody says the tied artist is another act, so nothing it showed counts either, until that is taken back.
        Assert.True(await index.SetFixAsync(_first, "Artist", "deezer", "tied", false));
        Assert.Empty(await index.ReadAsync(_first, "Artist"));
        Assert.Empty((await index.ReadSavedAsync(_first, ["Artist"]))["Artist"]);
        Assert.True(await index.SetFixAsync(_first, "Artist", "deezer", "tied", null));
        Assert.Equal(2, (await index.ReadAsync(_first, "Artist")).Count);

        // Without the song nothing ties the first one any more. A person's answer does it as well as a song.
        await using (var db = _factory.CreateDbContext()) await db.LibraryTracks.ExecuteDeleteAsync();
        Assert.Empty(await index.ReadAsync(_first, "Artist"));
        Assert.True(await index.SetFixAsync(_first, "Artist", "deezer", "tied", true));
        Assert.Equal(["real", "tied"], (await index.ReadAsync(_first, "Artist")).Select(link => link.ArtistId).Order());
    }

    private async Task LibraryAlbumAsync(string album, params string[] titles)
    {
        foreach (var title in titles)
        {
            var song = await ArtistSongAsync(title, null);
            await using var db = _factory.CreateDbContext();
            await db.LibraryTracks.Where(row => row.Id == song.Id).ExecuteUpdateAsync(set => set.SetProperty(row => row.Album, album));
        }
    }

    // Services with artists called "Artist", their albums and songs; every song is three minutes unless told otherwise.
    private sealed class ProofService
    {
        private readonly Dictionary<string, Album[]> _artists = [];
        private readonly List<string> _lists = [];
        public Mock<IProtocolProviderGateway> Gateway { get; } = new();
        public List<Artist> Artists { get; } = [];
        public string? Down { get; set; }
        // Set, every read of an artist's albums waits for it; Reading says that one got there.
        public TaskCompletionSource? Hold { get; set; }
        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Reads { get; private set; }
        public int AlbumLists(string artist) => _lists.Count(item => item == artist);

        public ProofService()
        {
            // No service plays the library's songs themselves, so only albums and pages can prove anything.
            Gateway.Setup(item => item.GetProviderOrder(It.IsAny<ProviderCapabilityKind>())).Returns([]);
            Gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Artist", 0, 0, 20, null))
                .ReturnsAsync(() => new SearchResult { Artists = [.. Artists] });
            Gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>()))
                .Returns(async (ProtocolExecutionContext _, string provider, string artist, int _) =>
                {
                    if (Hold is { } hold)
                    {
                        Reading.TrySetResult();
                        await hold.Task;
                    }
                    Read(provider);
                    _lists.Add(artist);
                    return [.. _artists[artist].Select(album => new Album
                    {
                        Title = album.Title,
                        Artist = album.Artist,
                        ArtistId = album.ArtistId,
                        ExternalProvider = provider,
                        ExternalId = album.ExternalId,
                        SongCount = album.SongCount
                    })];
                });
            Gateway.Setup(item => item.GetAlbumAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync((ProtocolExecutionContext _, string provider, string id) =>
                {
                    Read(provider);
                    return _artists.Values.SelectMany(albums => albums).Single(album => album.ExternalId == id);
                });
        }

        private void Read(string provider)
        {
            Reads++;
            if (provider == Down) throw new HttpRequestException("down");
        }

        public void Artist(string provider, string id, params (string Title, string[] Songs)[] albums) => Add(provider, id, 180, albums);
        public void Artist(string provider, string id, (string Title, string[] Songs) album, int? seconds) => Add(provider, id, seconds, [album]);

        private void Add(string provider, string id, int? seconds, (string Title, string[] Songs)[] albums)
        {
            Artists.Add(new() { Name = "Artist", ExternalProvider = provider, ExternalId = id });
            _artists[id] = [.. albums.Select((album, at) => new Album
            {
                Title = album.Title,
                Artist = "Artist",
                ArtistId = $"ext-{provider}-artist-{id}",
                ExternalProvider = provider,
                ExternalId = $"{id}-{at}",
                SongCount = album.Songs.Length,
                Songs = [.. album.Songs.Select(title => new Song { Title = title, Artist = "Artist", Duration = seconds })]
            })];
        }
    }
}
