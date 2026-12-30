using allstarr.Providers.Contracts;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using Moq;

namespace allstarr.Tests;

public sealed class StreamingArtistCatalogTests
{
    private readonly ProtocolExecutionContext _context = new(
        ProtocolKind.Jellyfin, "backend", "principal", null, "streaming-artist-test",
        DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None);

    [Fact]
    public async Task AddsTheSameArtistsAlbumsFromAnotherServiceButNotANamesakes()
    {
        var gateway = Gateway();
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "applemusic", "apple"))
            .ReturnsAsync([Album("applemusic", "a1", "Visions"), Album("applemusic", "a2", "Miss Anthropocene")]);
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "namesake"))
            .ReturnsAsync([Album("qobuz", "q1", "Grimes Plays the Hits")]);

        var albums = await new StreamingArtistCatalog(gateway.Object).AlbumsAsync(_context, "deezer", "grimes", Grimes());

        // Apple's Visions is the same album as Deezer's, so only Apple's Miss Anthropocene joins, filed under the Deezer artist.
        Assert.Equal(["ext-deezer-album-dz1", "ext-deezer-album-dz2", "ext-applemusic-album-a2"], albums.Select(album => album.Id));
        Assert.Equal("ext-deezer-artist-grimes", albums[2].ArtistId);
    }

    [Fact]
    public async Task ASlowServiceJoinsOnTheNextVisit()
    {
        var gateway = Gateway();
        var apple = new TaskCompletionSource<List<Album>>();
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "applemusic", "apple")).Returns(apple.Task);
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "namesake")).ReturnsAsync([]);
        var catalog = new StreamingArtistCatalog(gateway.Object) { FirstWait = TimeSpan.FromMilliseconds(200) };

        Assert.Equal(2, (await catalog.AlbumsAsync(_context, "deezer", "grimes", Grimes())).Count);
        apple.SetResult([Album("applemusic", "a1", "Visions"), Album("applemusic", "a2", "Miss Anthropocene")]);

        Assert.Equal(3, (await catalog.AlbumsAsync(_context, "deezer", "grimes", Grimes())).Count);
        gateway.Verify(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Grimes", 0, 0, 20, null), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AServiceThatHangsOrTimesOutDoesNotHideTheOthers(bool timesOut)
    {
        var gateway = Gateway();
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "applemusic", "apple"))
            .ReturnsAsync([Album("applemusic", "a1", "Visions"), Album("applemusic", "a2", "Miss Anthropocene")]);
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "namesake"))
            .Returns(timesOut ? Task.FromException<List<Album>>(new TaskCanceledException()) : new TaskCompletionSource<List<Album>>().Task);
        var catalog = new StreamingArtistCatalog(gateway.Object) { FirstWait = TimeSpan.FromMilliseconds(200) };

        Assert.Equal(3, (await catalog.AlbumsAsync(_context, "deezer", "grimes", Grimes())).Count);
    }

    [Fact]
    public async Task AServiceThatFailedIsCheckedAgainNextTime()
    {
        var gateway = Gateway();
        gateway.SetupSequence(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "applemusic", "apple"))
            .ThrowsAsync(new HttpRequestException("Apple is down"))
            .ReturnsAsync([Album("applemusic", "a1", "Visions"), Album("applemusic", "a2", "Miss Anthropocene")])
            .ReturnsAsync([Album("applemusic", "a1", "Visions"), Album("applemusic", "a2", "Miss Anthropocene")]);
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "namesake")).ReturnsAsync([]);
        var catalog = new StreamingArtistCatalog(gateway.Object);

        Assert.Equal(2, (await catalog.AlbumsAsync(_context, "deezer", "grimes", Grimes())).Count);
        Assert.Equal(3, (await catalog.AlbumsAsync(_context, "deezer", "grimes", Grimes())).Count);
    }

    // A search answers with the services that were quick. The ones it left out are looked for again soon, not in six hours,
    // and a service that is missing the second time doesn't take its albums off the page again.
    [Fact]
    public async Task AServiceTheSearchLeftOutJoinsSoonAndStays()
    {
        var gateway = Gateway();
        Artist apple = new() { Name = "Grimes", ExternalProvider = "applemusic", ExternalId = "apple" },
            tidal = new() { Name = "Grimes", ExternalProvider = "tidal", ExternalId = "grimes-tidal" };
        gateway.SetupSequence(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Grimes", 0, 0, 20, null))
            .ReturnsAsync(new SearchResult { Artists = [apple], Incomplete = true })
            .ReturnsAsync(new SearchResult { Artists = [tidal], Incomplete = true })
            .ReturnsAsync(new SearchResult { Artists = [apple, tidal] });
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "applemusic", "apple"))
            .ReturnsAsync(() => [Album("applemusic", "a1", "Visions"), Album("applemusic", "a2", "Miss Anthropocene")]);
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "tidal", "grimes-tidal"))
            .ReturnsAsync(() => [Album("tidal", "t1", "Visions"), Album("tidal", "t2", "Halfaxa")]);
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var catalog = new StreamingArtistCatalog(gateway.Object, clock);
        async Task<string[]> TitlesAsync() =>
            (await catalog.AlbumsAsync(_context, "deezer", "grimes", Grimes())).Select(album => album.Title).Order().ToArray();
        string[] first = ["Art Angels", "Miss Anthropocene", "Visions"], all = ["Art Angels", "Halfaxa", "Miss Anthropocene", "Visions"];

        Assert.Equal(first, await TitlesAsync());
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(first, await TitlesAsync());
        clock.Advance(TimeSpan.FromSeconds(1));
        await TitlesAsync();
        Assert.Equal(all, await TitlesAsync());
        clock.Advance(TimeSpan.FromSeconds(30));
        await TitlesAsync();
        Assert.Equal(all, await TitlesAsync());
        clock.Advance(TimeSpan.FromHours(5));
        Assert.Equal(all, await TitlesAsync());
        gateway.Verify(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Grimes", 0, 0, 20, null), Times.Exactly(3));
    }

    [Fact]
    public async Task TheOtherServicesAreAskedWhileThisServiceAnswers()
    {
        var gateway = Gateway();
        var own = new TaskCompletionSource<List<Album>>();
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "grimes")).Returns(own.Task);
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "applemusic", "apple"))
            .ReturnsAsync([Album("applemusic", "a1", "Visions"), Album("applemusic", "a2", "Miss Anthropocene")]);
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "namesake")).ReturnsAsync([]);

        var pending = new StreamingArtistCatalog(gateway.Object).AlbumsAsync(_context, "deezer", "grimes", Grimes());

        gateway.Verify(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Grimes", 0, 0, 20, null), Times.Once);
        Assert.False(pending.IsCompleted);
        own.SetResult([Album("deezer", "dz1", "Visions"), Album("deezer", "dz2", "Art Angels")]);
        Assert.Equal(["ext-deezer-album-dz1", "ext-deezer-album-dz2", "ext-applemusic-album-a2"], (await pending).Select(album => album.Id));
    }

    [Fact]
    public async Task LinksNotFoundInTimeAreReportedSoTheyAreNotKeptAsNone()
    {
        var gateway = Gateway();
        var apple = new TaskCompletionSource<List<Album>>();
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "applemusic", "apple")).Returns(apple.Task);
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "namesake")).ReturnsAsync([]);
        var catalog = new StreamingArtistCatalog(gateway.Object);

        await Assert.ThrowsAsync<TimeoutException>(() => catalog.LinksAsync(_context, "deezer", "grimes", "Grimes", TimeSpan.FromMilliseconds(100)));
        apple.SetResult([Album("applemusic", "a1", "Visions")]);

        var (links, whole) = await catalog.LinksAsync(_context, "deezer", "grimes", "Grimes", TimeSpan.FromSeconds(5));
        Assert.Equal([("applemusic", "apple")], links);
        Assert.True(whole);
    }

    [Fact]
    public async Task AnArtistPageWhoseOtherServicesWereNotFoundInTimeIsGatheredAgainSoon()
    {
        var gateway = Gateway();
        var apple = new TaskCompletionSource<List<Album>>();
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "applemusic", "apple")).Returns(apple.Task);
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "namesake")).ReturnsAsync([]);
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var pages = new ArtistServicePages(gateway.Object, new StreamingArtistCatalog(gateway.Object), clock)
        { LinkWait = TimeSpan.FromMilliseconds(100) };
        ArtistServiceLink[] links = [new("deezer", "grimes", "id")];

        var (first, _) = await pages.ReadAsync(_context, "Grimes", links, discover: true);
        Assert.Equal(["deezer"], first!.Links.Select(link => link.Provider));
        apple.SetResult([Album("applemusic", "a1", "Visions")]);
        // Well inside the ten minutes a whole page is kept, but past the minute a cut-short one is.
        clock.Advance(TimeSpan.FromMinutes(2));

        var shown = first.Links;
        for (var attempt = 0; attempt < 50 && shown.Count < 2; attempt++)
        {
            shown = (await pages.ReadAsync(_context, "Grimes", links, discover: true)).Value!.Links;
            if (shown.Count < 2) await Task.Delay(50);
        }
        Assert.Equal(["deezer", "applemusic"], shown.Select(link => link.Provider));
    }

    [Fact]
    public async Task EveryAlbumTheArtistLeadsNamesTheArtistBeingViewed()
    {
        // Deezer stands for a service that names the artist on an album without saying which artist that is.
        var standIn = "ext-deezer-artist-" + ProviderArtistCreditId.For("Grimes");
        var gateway = Gateway();
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "grimes"))
            .ReturnsAsync(() =>
            [
                Credited(Album("deezer", "dz1", "Visions"), standIn, "Grimes"),
                Credited(Album("deezer", "dz2", "Kill V. Maim"), standIn, "Grimes & HANA"),
                Credited(Album("deezer", "dz3", "Welcome to the Opera"), "ext-deezer-artist-anyma", "Anyma")
            ]);
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "applemusic", "apple"))
            .ReturnsAsync(() => [Credited(Album("applemusic", "a1", "Visions"), "ext-applemusic-artist-apple", "Grimes"),
                Credited(Album("applemusic", "a2", "Miss Anthropocene"), "ext-applemusic-artist-apple", "Grimes")]);
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "namesake")).ReturnsAsync([]);

        var albums = await new StreamingArtistCatalog(gateway.Object).AlbumsAsync(_context, "deezer", "grimes", Grimes());

        // Apps read the credits, not only the first artist: another service's id there made an own album a guest appearance.
        Assert.Equal(
        [
            ("ext-deezer-album-dz1", "ext-deezer-artist-grimes", "Grimes"),
            ("ext-deezer-album-dz2", "ext-deezer-artist-grimes", "Grimes & HANA"),
            ("ext-deezer-album-dz3", "ext-deezer-artist-anyma", "Anyma"),
            ("ext-applemusic-album-a2", "ext-deezer-artist-grimes", "Grimes")
        ], albums.Select(album => (album.Id, album.ArtistId, album.Artists[0].Name)));
        Assert.All(albums, album => Assert.Equal(album.ArtistId, album.Artists[0].Id));
    }

    [Theory]
    // One service writes the format into the title and another doesn't.
    [InlineData("Oblivion - Single", 2012, null, "Oblivion", 2012, "single", true)]
    [InlineData("Oblivion", 2012, "single", "Oblivion - Single", 2012, null, true)]
    [InlineData("Oblivion - EP", 2012, null, "Oblivion", 2012, null, true)]
    [InlineData("Oblivion - Single (Explicit)", 2012, null, "Oblivion", 2012, null, true)]
    // An album and the single named after it, and singles of different years, are two releases.
    [InlineData("Oblivion", 2012, "album", "Oblivion - Single", 2012, null, false)]
    [InlineData("Oblivion - Single", 2012, null, "Oblivion", 2012, "album", false)]
    [InlineData("Oblivion - Single", 2012, null, "Oblivion", 2019, "single", false)]
    [InlineData("Oblivion - Single", 2012, null, "Oblivion (Remixes)", 2012, "single", false)]
    public void ASingleIsListedOnceHoweverItsServicesWriteTheTitle(string title, int year, string? type,
        string otherTitle, int otherYear, string? otherType, bool one)
    {
        var first = Album("applemusic", "a1", title);
        (first.Year, first.ReleaseType) = (year, type);
        var second = Album("deezer", "dz1", otherTitle);
        (second.Year, second.ReleaseType) = (otherYear, otherType);

        var shown = MusicAlbumReleases.WithoutServiceRepeats([first, second]).Select(album => album.Id);

        Assert.Equal(one ? ["ext-applemusic-album-a1"] : ["ext-applemusic-album-a1", "ext-deezer-album-dz1"], shown);
    }

    [Fact]
    public void ASingleThatGetsARatingInItsTitleIsStillASingle()
    {
        var rated = Album("deezer", "dz1", "Oblivion");
        (rated.IsExplicit, rated.ReleaseType) = (true, "single");
        var clean = Album("deezer", "dz2", "Oblivion");
        (clean.IsExplicit, clean.ReleaseType) = (false, "single");

        Assert.Equal([("Oblivion (Explicit)", "single"), ("Oblivion (Clean)", "single")],
            MusicAlbumReleases.Collapse([rated, clean]).Select(album => (album.Title, album.ReleaseType)));
    }

    [Fact]
    public void AnOldAlbumIsListedOnceWhenItsServicesDateItDifferently()
    {
        Album Dated(string provider, string id, string title, int year, int? songs = null)
        {
            var album = Album(provider, id, title);
            (album.Year, album.SongCount) = (year, songs);
            return album;
        }

        var shown = MusicAlbumReleases.WithoutServiceRepeats(
        [
            Dated("applemusic", "a1", "Visions", 2012, 13), Dated("applemusic", "a2", "Remixes", 2013, 8),
            Dated("applemusic", "a3", "Grimes", 2010, 10), Dated("applemusic", "a4", "Grimes", 2020, 12),
            Dated("deezer", "dz1", "Visions", 2018), Dated("deezer", "dz2", "Remixes", 2016, 20),
            Dated("deezer", "dz3", "Grimes", 2015)
        ]).Select(album => album.ExternalId);

        // Another length, or a title one service has two albums of, says nothing about which album it is.
        Assert.Equal(["a1", "a2", "a3", "a4", "dz2", "dz3"], shown);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(13, true)]
    public void ALibraryAlbumDoesNotHideTheSingleNamedAfterIt(int songs, bool both)
    {
        var library = new Album { Id = "library", Title = "Oblivion", Artist = "Grimes", Year = 2012, SongCount = songs, IsLocal = true };
        var single = Album("applemusic", "a1", "Oblivion - Single");
        (single.Year, single.SongCount) = (2012, 1);

        Assert.Equal(both ? 2 : 1, MusicAlbumReleases.WithoutServiceRepeats([library, single]).Count);
    }

    [Theory]
    // Tags call a nine-song release an EP that services list as an album: as many songs and the same year join them.
    [InlineData(9, 2012, 1)]
    [InlineData(13, 2012, 2)]
    [InlineData(9, 2019, 2)]
    public void ALibraryEpStandsForTheAlbumAServiceCallsIt(int songs, int year, int shown)
    {
        var library = new Album { Id = "library", Title = "Oblivion EP", Artist = "Grimes", Year = 2012, SongCount = 9, IsLocal = true };
        var service = Album("applemusic", "a1", "Oblivion");
        (service.Year, service.SongCount, service.ReleaseType) = (year, songs, "album");

        Assert.Equal(shown, MusicAlbumReleases.WithoutServiceRepeats([library, service]).Count);
    }

    [Fact]
    public void TheCopyTheListenerSavedStandsForTheOthersWhereTheFirstOneWas()
    {
        Album[] found = [Album("applemusic", "a1", "Visions"), Album("applemusic", "a2", "Art Angels"), Album("deezer", "dz1", "Visions")];

        Assert.Equal(["a1", "a2"], MusicAlbumReleases.WithoutServiceRepeats(found).Select(album => album.ExternalId));
        Assert.Equal(["dz1", "a2"], MusicAlbumReleases.WithoutServiceRepeats(found, new HashSet<string> { "ext-deezer-album-dz1" })
            .Select(album => album.ExternalId));
    }

    // SoundCloud has one album several times, each cut or dated its own way.
    [Fact]
    public void AnUploadedCopyGivesWayToTheReleaseItself()
    {
        Album Dated(string provider, string id, string title, int year, int songs)
        {
            var album = Album(provider, id, title);
            (album.Year, album.SongCount) = (year, songs);
            return album;
        }

        Album[] found =
        [
            Dated("spotiflac-soundcloud", "s1", "Visions", 2018, 11), Dated("applemusic", "a1", "Visions", 2012, 13),
            Dated("spotiflac-soundcloud", "s2", "Visions", 2012, 12), Dated("applemusic", "a2", "Grimes - EP", 2008, 6),
            Dated("spotiflac-soundcloud", "s3", "Grimes", 2011, 5), Dated("spotiflac-soundcloud", "s4", "Halfaxa Demos", 2010, 9),
            Dated("spotiflac-soundcloud", "s5", "Halfaxa Demos", 2011, 10)
        ];

        // What only the uploads have stays, every version of it.
        Assert.Equal(["a1", "a2", "s4", "s5"], MusicAlbumReleases.WithoutServiceRepeats(found).Select(album => album.ExternalId));
        // An upload the listener saved is one they look for.
        Assert.Contains("ext-spotiflac-soundcloud-album-s1", MusicAlbumReleases.WithoutServiceRepeats(found,
            new HashSet<string> { "ext-spotiflac-soundcloud-album-s1" }).Select(album => album.Id));
    }

    // YouTube Music doesn't say how many songs its single "Visions" has.
    [Fact]
    public void ASingleIsNotTakenForTheAlbumItIsNamedAfter()
    {
        var album = Album("applemusic", "a1", "Visions");
        var single = Album("spotiflac-ytmusic-spotiflac", "y1", "Visions");
        (album.Year, album.SongCount, single.Year, single.ReleaseType) = (2012, 13, 2012, "single");
        var copy = Album("spotiflac-tidal-web", "t1", "Visions");
        copy.Year = 2012;

        Assert.Equal(["a1", "y1"], MusicAlbumReleases.WithoutServiceRepeats([album, single, copy]).Select(item => item.ExternalId));
    }

    [Fact]
    public void CopiesOfOneAlbumDoNotUseUpThePlacesOfOthers()
    {
        Album[] found = [Album("applemusic", "a1", "Visions"), Album("deezer", "dz1", "Visions"), Album("applemusic", "a2", "Art Angels"),
            Album("deezer", "dz3", "Geidi Primes"), Album("deezer", "dz2", "Art Angels")];

        Assert.Equal(["a1", "dz1", "a2", "dz2"], MusicAlbumReleases.Within(found, 2).Select(album => album.ExternalId));
        Assert.Empty(MusicAlbumReleases.Within(found, 0));

        // The explicit and the clean version of one title are two albums and take two places.
        (found[0].IsExplicit, found[1].IsExplicit) = (true, false);
        Assert.Equal(["a1", "dz1"], MusicAlbumReleases.Within(found, 2).Select(album => album.ExternalId));
    }

    [Fact]
    public void AlbumsNamedByASignAreNotOneAlbum()
    {
        Album Signed(string provider, string title)
        {
            var album = Album(provider, title, title + " (Deluxe)");
            (album.SongCount, album.Edition) = (16, null);
            return album;
        }
        var owned = Signed("library", "÷");
        owned.IsLocal = true;

        Assert.False(MusicAlbumReleases.Compatible(owned, Signed("deezer", "×")));
        Assert.True(MusicAlbumReleases.Compatible(owned, Signed("deezer", "÷")));
        Assert.Equal(["÷", "×"], MusicAlbumReleases.WithoutServiceRepeats(
            [Signed("applemusic", "÷"), Signed("deezer", "×"), Signed("deezer", "÷")]).Select(album => album.ExternalId));
    }

    private static Album Credited(Album album, string artistId, string name)
    {
        (album.Artist, album.ArtistId) = (name, artistId);
        album.Artists = [new Artist { Id = artistId, Name = name }];
        return album;
    }

    private static Task<Artist?> Grimes() => Task.FromResult<Artist?>(
        new Artist { Id = "ext-deezer-artist-grimes", Name = "Grimes", ExternalProvider = "deezer", ExternalId = "grimes" });

    private static Mock<IProtocolProviderGateway> Gateway()
    {
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "grimes"))
            .ReturnsAsync(() => [Album("deezer", "dz1", "Visions", "012345678912"), Album("deezer", "dz2", "Art Angels", "012345678905")]);
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Grimes", 0, 0, 20, null))
            .ReturnsAsync(new SearchResult
            {
                Artists =
                [
                    new Artist { Id = "ext-deezer-artist-grimes", Name = "Grimes", ExternalProvider = "deezer", ExternalId = "grimes" },
                    new Artist { Id = "ext-applemusic-artist-apple", Name = "Grimes", ExternalProvider = "applemusic", ExternalId = "apple", AlbumCount = 9 },
                    new Artist { Id = "ext-qobuz-artist-namesake", Name = "GRIMES", ExternalProvider = "qobuz", ExternalId = "namesake", AlbumCount = 40 },
                    new Artist { Id = "ext-qobuz-artist-other", Name = "Gary Grimes", ExternalProvider = "qobuz", ExternalId = "other" }
                ]
            });
        return gateway;
    }

    private static Album Album(string provider, string id, string title, string? upc = null) => new()
    {
        Id = $"ext-{provider}-album-{id}",
        Title = title,
        Artist = "Grimes",
        ExternalProvider = provider,
        ExternalId = id,
        Upc = upc
    };
}
