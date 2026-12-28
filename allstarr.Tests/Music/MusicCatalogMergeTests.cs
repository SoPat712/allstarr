using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using Moq;

namespace allstarr.Tests;

public sealed class MusicCatalogMergeTests
{
    private readonly ProtocolExecutionContext _context = new(
        ProtocolKind.Subsonic, "backend", "principal", null, "merge-test",
        DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None);

    private static readonly Guid Listener = Guid.CreateVersion7();
    private readonly ProtocolExecutionContext _listener = new(
        ProtocolKind.Subsonic, "backend", Listener.ToString(),
        new AllstarrPrincipal(Listener, "subsonic", "backend", Listener.ToString(), "Listener", false), "merge-test",
        DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None);

    [Fact]
    public async Task ArtistAlbums_SkipANamesakeThatSharesNoAlbumWithTheLibrary()
    {
        var gateway = ArtistGateway(
            [ProviderArtist("namesake", "Grimes", 40), ProviderArtist("real", "Grimes", 8)],
            new Dictionary<string, List<Album>>
            {
                ["namesake"] = [ProviderAlbum("n1", "Grimes Plays the Hits")],
                ["real"] = [ProviderAlbum("r1", "Visions"), ProviderAlbum("r2", "Art Angels")]
            });

        var albums = await new MusicCatalogMerge(gateway.Object).MissingArtistAlbumsAsync(_context, "Grimes", [NativeAlbum("Visions")]);

        Assert.Equal(["ext-deezer-album-r2"], albums.Select(album => album.Id));
        gateway.Verify(item => item.SearchAsync(_context, "Grimes", 0, 0, 20, null), Times.Once);
        gateway.Verify(item => item.GetArtistAlbumsAsync(_context, "deezer", "namesake"), Times.Once);
    }

    // Each candidate artist's catalog was read one after another, so an artist page waited for the sum of them.
    [Fact]
    public async Task ArtistAlbums_ReadTheCandidatesCatalogsSideBySideAndWeighThemInOrder()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.SearchAsync(_context, "Grimes", 0, 0, 20, null))
            .ReturnsAsync(new SearchResult { Artists = [ProviderArtist("namesake", "Grimes", 40), AppleArtist("real", "Grimes", 8)] });
        gateway.Setup(item => item.GetArtistAlbumsAsync(_context, "deezer", "namesake")).Returns(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(800));
            return new List<Album> { ProviderAlbum("n1", "Grimes Plays the Hits") };
        });
        gateway.Setup(item => item.GetArtistAlbumsAsync(_context, "applemusic", "real")).Returns(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(800));
            return new List<Album> { AppleAlbum("r1", "Visions"), AppleAlbum("r2", "Art Angels") };
        });
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var albums = await new MusicCatalogMerge(gateway.Object).MissingArtistAlbumsAsync(_context, "Grimes", [NativeAlbum("Visions")]);

        // The namesake shares no album with the library, so only the real artist's albums are added.
        Assert.Contains("ext-applemusic-album-r2", albums.Select(album => album.Id));
        Assert.DoesNotContain(albums, album => album.ExternalProvider == "deezer");
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(1500), $"The catalogs took {watch.Elapsed}");
    }

    [Fact]
    public async Task ArtistAlbums_ReturnOnlyMissingAlbumsWithDuplicatesCollapsed()
    {
        var copies = new[] { ProviderAlbum("r2", "Art Angels"), ProviderAlbum("r3", "art angels") };
        foreach (var album in copies) album.Upc = "012345678905";
        var gateway = ArtistGateway(
            [ProviderArtist("real", "Grimes", 8)],
            new Dictionary<string, List<Album>>
            {
                ["real"] =
                [
                    ProviderAlbum("r1", "Visions"),
                    copies[0],
                    copies[1],
                    ProviderAlbum("r4", "Miss Anthropocene"),
                    ProviderAlbum("r5", "Halfaxa")
                ]
            });

        var albums = await new MusicCatalogMerge(gateway.Object).MissingArtistAlbumsAsync(
            _context, "Grimes", [NativeAlbum("Visions"), NativeAlbum("HALFAXA")]);

        Assert.Equal(["ext-deezer-album-r2", "ext-deezer-album-r4"], albums.Select(album => album.Id));
    }

    [Fact]
    public async Task ArtistAlbums_PreservesDifferentEditionsBesideTheNativeRelease()
    {
        var owned = NativeAlbum("Visions");
        owned.IsExplicit = true;
        var copy = ProviderAlbum("copy", "Visions");
        copy.IsExplicit = true;
        var clean = ProviderAlbum("clean", "Visions");
        clean.IsExplicit = false;
        var gateway = ArtistGateway([ProviderArtist("real", "Grimes", 8)],
            new Dictionary<string, List<Album>> { ["real"] = [copy, clean] });

        var albums = await new MusicCatalogMerge(gateway.Object).MissingArtistAlbumsAsync(_context, "Grimes", [owned]);

        Assert.Equal("ext-deezer-album-clean", Assert.Single(albums).Id);
        Assert.Equal("Visions (Clean)", albums[0].Title);
        Assert.Equal("Visions", owned.Title);
    }

    [Fact]
    public async Task ArtistAlbums_IgnoreCandidatesWithAnotherNameOrNoProviderIdentity()
    {
        var gateway = ArtistGateway(
            [
                ProviderArtist("other", "Gary Grimes", 50),
                new Artist { Id = "no-identity", Name = "Grimes", AlbumCount = 40 },
                ProviderArtist("real", "Grimes", 8)
            ],
            new Dictionary<string, List<Album>> { ["real"] = [ProviderAlbum("r1", "Visions"), ProviderAlbum("r2", "Art Angels")] });

        var albums = await new MusicCatalogMerge(gateway.Object).MissingArtistAlbumsAsync(_context, "Grimes", [NativeAlbum("Visions")]);

        Assert.Equal(["ext-deezer-album-r2"], albums.Select(album => album.Id));
        gateway.Verify(item => item.GetArtistAlbumsAsync(_context, It.IsAny<string>(), It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task ArtistAlbums_LibraryArtistWithoutAlbumsNeverJoinsANamesakeByName()
    {
        var gateway = ArtistGateway(
            [ProviderArtist("smaller", "Grimes", 2), ProviderArtist("larger", "Grimes", 9)],
            new Dictionary<string, List<Album>>
            {
                ["smaller"] = [ProviderAlbum("s1", "Small Album")],
                ["larger"] = [ProviderAlbum("l1", "Visions"), ProviderAlbum("l2", "Art Angels")]
            });

        Assert.Empty(await new MusicCatalogMerge(gateway.Object).MissingArtistAlbumsAsync(_context, "Grimes", []));
        gateway.Verify(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ArtistAlbums_SongLinkedServicesEachAddTheirAlbums()
    {
        var links = Links(new("deezer", "linked"), new("apple-musickit", "apple"));
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.SearchAsync(_listener, "Grimes", 0, 0, 20, null))
            .ReturnsAsync(new SearchResult { Artists = [ProviderArtist("namesake", "Grimes", 50)] });
        gateway.Setup(item => item.GetArtistAlbumsAsync(_listener, "deezer", "linked"))
            .ReturnsAsync([ProviderAlbum("r1", "Visions"), ProviderAlbum("r2", "Art Angels")]);
        gateway.Setup(item => item.GetArtistAlbumsAsync(_listener, "apple-musickit", "apple"))
            .ReturnsAsync([AppleAlbum("a1", "Art Angels"), AppleAlbum("a2", "Miss Anthropocene")]);

        var albums = await new MusicCatalogMerge(gateway.Object, links.Object).MissingArtistAlbumsAsync(_listener, "Grimes", [NativeAlbum("Visions")]);

        // Apple's copy of Art Angels has no barcode but agrees on everything else, so Deezer's copy stands for both.
        Assert.Equal(["ext-deezer-album-r2", "ext-applemusic-album-a2"], albums.Select(album => album.Id));
        gateway.Verify(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "namesake"), Times.Never);
        links.Verify(item => item.RequestAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ArtistAlbums_WithoutSongLinksQueueMatchingAndShowASharedAlbumsArtistWithoutLinkingIt()
    {
        var links = Links();
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.SearchAsync(_listener, "Grimes", 0, 0, 20, null))
            .ReturnsAsync(new SearchResult { Artists = [ProviderArtist("real", "Grimes", 8), AppleArtist("apple", "Grimes", 5)] });
        gateway.Setup(item => item.GetArtistAlbumsAsync(_listener, "deezer", "real"))
            .ReturnsAsync([ProviderAlbum("r1", "Visions"), ProviderAlbum("r2", "Art Angels")]);
        gateway.Setup(item => item.GetArtistAlbumsAsync(_listener, "applemusic", "apple"))
            .ReturnsAsync([AppleAlbum("a1", "Visions"), AppleAlbum("a3", "Halfaxa Demos")]);

        var albums = await new MusicCatalogMerge(gateway.Object, links.Object).MissingArtistAlbumsAsync(_listener, "Grimes", [NativeAlbum("Visions")]);

        // The shared album lets this page show their albums, but the artists stay a question for a person to answer.
        Assert.Equal(["ext-deezer-album-r2", "ext-applemusic-album-a3"], albums.Select(album => album.Id));
        var owner = _listener.Actor!.EffectiveUserId!.Value;
        links.Verify(item => item.ReadAsync(owner, "Grimes", It.IsAny<CancellationToken>()), Times.Once);
        links.Verify(item => item.RequestAsync(owner, "Grimes", It.IsAny<CancellationToken>()), Times.Once);
        links.Verify(item => item.RecordCandidatesAsync(owner, It.Is<IReadOnlyCollection<string>>(names => names.SequenceEqual(new[] { "Grimes" })),
            It.Is<IReadOnlyCollection<Artist>>(artists => artists.Count == 2), It.IsAny<CancellationToken>()), Times.Once);
        links.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ArtistAlbums_OneFailingServiceKeepsTheOthersAlbums()
    {
        var links = Links(new("deezer", "linked"), new("apple-musickit", "apple"));
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.SearchAsync(_listener, "Grimes", 0, 0, 20, null)).ReturnsAsync(new SearchResult());
        gateway.Setup(item => item.GetArtistAlbumsAsync(_listener, "deezer", "linked"))
            .ReturnsAsync([ProviderAlbum("r1", "Visions"), ProviderAlbum("r2", "Art Angels")]);
        gateway.Setup(item => item.GetArtistAlbumsAsync(_listener, "apple-musickit", "apple"))
            .ThrowsAsync(new HttpRequestException("Apple is down"));

        var albums = await new MusicCatalogMerge(gateway.Object, links.Object).MissingArtistAlbumsAsync(_listener, "Grimes", [NativeAlbum("Visions")]);

        Assert.Equal(["ext-deezer-album-r2"], albums.Select(album => album.Id));
    }

    // The links come from playlists read at Spotify and from another Apple Music source; the ids are the services' own.
    [Fact]
    public async Task ArtistAlbums_LinksAreReadThroughTheListenersOwnSources()
    {
        var links = Links(new("spotify", "4NHQ"), new("tidal", "59165707"), new("apple-musickit", "271256"), new("qobuz", "9"));
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetAlbumSourcesAsync(_listener)).ReturnsAsync(new[] { "apple-download", "spotiflac-spotify-web", "spotiflac-tidal-web" }
            .Select(source => new ProtocolAlbumSource(source, true, true)).ToArray());
        gateway.Setup(item => item.SearchAsync(_listener, "Grimes", 0, 0, 20, null)).ReturnsAsync(new SearchResult());
        var asked = new List<string>();
        gateway.Setup(item => item.GetArtistAlbumsAsync(_listener, It.IsAny<string>(), It.IsAny<string>()))
            .Callback((ProtocolExecutionContext _, string provider, string id) => asked.Add($"{provider}/{id}")).ReturnsAsync([]);

        await new MusicCatalogMerge(gateway.Object, links.Object).MissingArtistAlbumsAsync(_listener, "Grimes", [NativeAlbum("Visions")]);

        Assert.Equal(["apple-download/271256", "spotiflac-spotify-web/4NHQ", "spotiflac-tidal-web/tidal:59165707", "qobuz/9"], asked);
    }

    // Apps show an album under its artist when it has the open page's id, and as a guest appearance otherwise.
    [Fact]
    public async Task ArtistAlbums_HaveTheLibraryArtistsIdOnlyWhereThatArtistLeads()
    {
        Artist linked = new() { Id = "ext-deezer-artist-linked", Name = "Another Spelling" }, host = new() { Id = "ext-deezer-artist-host", Name = "Some Host" };
        Album own = ProviderAlbum("r2", "Art Angels"), guest = ProviderAlbum("g1", "The Host's Album");
        (own.Artist, own.ArtistId, own.Artists) = (linked.Name, linked.Id, [linked, host]);
        (guest.Artist, guest.ArtistId, guest.Artists) = (host.Name, host.Id, [host, linked]);
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.SearchAsync(_listener, "Grimes", 0, 0, 20, null)).ReturnsAsync(new SearchResult());
        gateway.Setup(item => item.GetArtistAlbumsAsync(_listener, "deezer", "linked")).ReturnsAsync([own, guest]);

        var albums = await new MusicCatalogMerge(gateway.Object, Links(new LibraryArtistLink("deezer", "linked")).Object)
            .MissingArtistAlbumsAsync(_listener, "Grimes", [NativeAlbum("Visions")], "native-artist");

        Assert.Equal(["native-artist", host.Id], albums.Select(album => album.ArtistId));
        Assert.Equal(["native-artist", host.Id], albums[0].Artists.Select(artist => artist.Id));
        Assert.Equal([host.Id, linked.Id], albums[1].Artists.Select(artist => artist.Id));
        // The service's own album is kept for other pages.
        Assert.Equal(linked.Id, own.ArtistId);
    }

    // The links name the built-in Apple Music and Deezer; this listener has an Apple Music extension, and Deezer is down.
    [Fact]
    public async Task ArtistAlbums_ALinkedSourceThatGivesNothingLeavesItsServiceToTheSearch()
    {
        var links = Links(new("deezer", "linked"), new("apple-musickit", "271256"));
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        var extension = AppleArtist("271256", "Grimes", 2);
        extension.ExternalProvider = "spotiflac-apple-music";
        gateway.Setup(item => item.SearchAsync(_listener, "Grimes", 0, 0, 20, null))
            .ReturnsAsync(new SearchResult { Artists = [ProviderArtist("namesake", "Grimes", 50), extension] });
        gateway.Setup(item => item.GetArtistAlbumsAsync(_listener, "deezer", "linked")).ThrowsAsync(new HttpRequestException("Deezer is down"));
        gateway.Setup(item => item.GetArtistAlbumsAsync(_listener, "apple-musickit", "271256")).ReturnsAsync([]);
        gateway.Setup(item => item.GetArtistAlbumsAsync(_listener, "spotiflac-apple-music", "271256"))
            .ReturnsAsync([AppleAlbum("a2", "Miss Anthropocene")]);

        var albums = await new MusicCatalogMerge(gateway.Object, links.Object).MissingArtistAlbumsAsync(_listener, "Grimes", [NativeAlbum("Visions")]);

        // The same id at the same service is the linked artist, shared album or not; another Deezer artist of the name isn't.
        Assert.Equal(["ext-applemusic-album-a2"], albums.Select(album => album.Id));
    }

    // Apple says which version of an album it is when it has both, and that a single is one. Deezer lists many albums, so
    // Apple used to be left out of the comparison besides.
    [Fact]
    public async Task ArtistAlbums_ASharedAlbumCountsHoweverTheServiceLabelsIt()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        var others = Enumerable.Range(1, 6).Select(number => ProviderArtist("namesake-" + number, "Grimes", 50 + number));
        gateway.Setup(item => item.SearchAsync(_context, "Grimes", 0, 0, 20, null))
            .ReturnsAsync(new SearchResult { Artists = [.. others, AppleArtist("271256", "Grimes", 0)] });
        gateway.Setup(item => item.GetArtistAlbumsAsync(_context, "deezer", It.IsAny<string>())).ReturnsAsync([]);
        gateway.Setup(item => item.GetArtistAlbumsAsync(_context, "applemusic", "271256"))
            .ReturnsAsync([AppleAlbum("a1", "Visions (Explicit)"), AppleAlbum("a2", "Oblivion - Single")]);

        foreach (var owned in new[] { "Visions", "Oblivion" })
        {
            var albums = await new MusicCatalogMerge(gateway.Object).MissingArtistAlbumsAsync(_context, "Grimes", [NativeAlbum(owned)]);
            Assert.Equal([owned == "Visions" ? "ext-applemusic-album-a2" : "ext-applemusic-album-a1"], albums.Select(album => album.Id));
        }
    }

    [Fact]
    public async Task ArtistAlbums_LeaveOutWhatTheArtistOnlyAppearsOn()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.SearchAsync(_context, "Grimes", 0, 0, 20, null))
            .ReturnsAsync(new SearchResult { Artists = [AppleArtist("271256", "Grimes", 0)] });
        var guest = AppleAlbum("a3", "Pynk (feat. Grimes) - Single");
        guest.Artist = "Janelle Monáe";
        var joint = AppleAlbum("a4", "Shinigami Eyes");
        joint.Artist = "Grimes & Dorian Electra";
        gateway.Setup(item => item.GetArtistAlbumsAsync(_context, "applemusic", "271256"))
            .ReturnsAsync([AppleAlbum("a1", "Visions"), guest, joint]);

        var albums = await new MusicCatalogMerge(gateway.Object).MissingArtistAlbumsAsync(_context, "Grimes", [NativeAlbum("Visions")]);

        Assert.Equal(["ext-applemusic-album-a4"], albums.Select(album => album.Id));
    }

    [Fact]
    public async Task ArtistAlbums_NeedAnArtistName()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);

        Assert.Empty(await new MusicCatalogMerge(gateway.Object).MissingArtistAlbumsAsync(_context, "  ", [NativeAlbum("Visions")]));
        gateway.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("Visions", "Grimes", true)]
    [InlineData("visions", "GRIMES", true)]
    [InlineData("Visions (Deluxe Edition)", "Grimes", true)]
    [InlineData("Starhand Visions", "Grimes", false)]
    [InlineData("Visions of Gideon", "Grimes", false)]
    [InlineData("Visions", "Grimes feat. Janelle Monáe", true)]
    [InlineData("Visions", "Gary Grimes", false)]
    [InlineData("Visions", "Bladee & Grimes", false)]
    public async Task AlbumSongs_MergeOnlyTheSameAlbumByTheSameLeadArtist(string providerTitle, string providerArtist, bool merges)
    {
        var gateway = AlbumGateway(
            [new Album { Id = "ext-deezer-album-9", Title = providerTitle, Artist = providerArtist, ExternalProvider = "deezer", ExternalId = "9" }],
            [ProviderSong("1", "Oblivion"), ProviderSong("2", "Genesis")]);

        var songs = await new MusicCatalogMerge(gateway.Object).MissingAlbumSongsAsync(_context, "Visions", "Grimes", ["Oblivion"]);

        if (merges)
        {
            Assert.Equal(["ext-deezer-song-2"], songs.Select(song => song.Id));
            gateway.Verify(item => item.GetAlbumAsync(_context, "deezer", "9"), Times.Once);
        }
        else
        {
            Assert.Empty(songs);
            gateway.Verify(item => item.GetAlbumAsync(_context, It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }
        gateway.Verify(item => item.SearchAsync(_context, "Grimes Visions", 0, 10, 0, null), Times.Once);
    }

    [Fact]
    public async Task AlbumSongs_ComeFromTheAlbumThatSharesASongNotAnotherOfTheSameName()
    {
        var gateway = AlbumGateway(
            [
                new Album { Title = "Weezer", Artist = "Weezer", ExternalProvider = "deezer", ExternalId = "green" },
                new Album { Title = "Weezer", Artist = "Weezer", ExternalProvider = "deezer", ExternalId = "9" }
            ],
            [ProviderSong("1", "Buddy Holly"), ProviderSong("2", "Say It Ain't So")]);
        gateway.Setup(item => item.GetAlbumAsync(_context, "deezer", "green"))
            .ReturnsAsync(new Album { Title = "Weezer", Artist = "Weezer", Songs = [ProviderSong("7", "Island in the Sun"), ProviderSong("8", "Hash Pipe")] });

        var songs = await new MusicCatalogMerge(gateway.Object).MissingAlbumSongsAsync(_context, "Weezer", "Weezer", ["Buddy Holly"]);

        Assert.Equal(["ext-deezer-song-2"], songs.Select(song => song.Id));
    }

    [Fact]
    public async Task AlbumSongs_ComeFromTheUncensoredPlainEdition()
    {
        // As a search lists one album's editions, the closest of them last.
        static Album Edition(string id, string title, bool isExplicit) =>
            new() { Title = title, Artist = "Drake", ExternalProvider = "deezer", ExternalId = id, IsExplicit = isExplicit };
        var gateway = AlbumGateway(
            [Edition("d", "Scorpion (Deluxe) (Explicit)", true), Edition("dc", "Scorpion (Deluxe) (Clean)", false), Edition("c", "Scorpion (Clean)", false), Edition("9", "Scorpion (Explicit)", true)],
            [ProviderSong("1", "Nonstop"), ProviderSong("2", "In My Feelings")]);

        var songs = await new MusicCatalogMerge(gateway.Object).MissingAlbumSongsAsync(_context, "Scorpion", "Drake", ["Nonstop"]);

        Assert.Equal(["ext-deezer-song-2"], songs.Select(song => song.Id));
    }

    [Fact]
    public async Task AlbumTwins_EachServicesClosestEditionIsComparedFirst()
    {
        var editions = new[] { ("d", "Scorpion (Deluxe) (Clean)", false), ("c", "Scorpion (Clean)", false), ("e", "Scorpion (Explicit)", true) }
            .Select(edition => new Album { Title = edition.Item2, Artist = "Drake", ExternalProvider = "deezer", ExternalId = edition.Item1, IsExplicit = edition.Item3 })
            .Append(new() { Title = "Scorpion (Deluxe)", Artist = "Drake", ExternalProvider = "qobuz", ExternalId = "q" }).ToList();
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetAlbumSourcesAsync(_listener)).ReturnsAsync([new("deezer", true, true), new("qobuz", true, true)]);
        gateway.Setup(item => item.SearchAsync(_listener, It.IsAny<string>(), 0, 10, 0, null)).ReturnsAsync(new SearchResult { Albums = editions });
        gateway.Setup(item => item.GetStoredAlbumAsync(_listener, It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync((Album?)null);
        gateway.Setup(item => item.GetAlbumAsync(_listener, It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync((ProtocolExecutionContext _, string provider, string id) =>
            new Album { Title = "Scorpion", Artist = "Drake", ExternalProvider = provider, ExternalId = id, Songs = [ProviderSong("1", "Nonstop")] });

        var read = await new MusicCatalogMerge(gateway.Object).AlbumTwinCandidatesAsync(_listener, "Scorpion", "Drake", 3);

        Assert.Equal(["e", "c", "q"], read.Select(album => album.ExternalId));
    }

    [Fact]
    public async Task AlbumSongs_AddNothingWhenNoAlbumOfThatNameSharesASong()
    {
        var gateway = AlbumGateway(
            [new Album { Title = "Weezer", Artist = "Weezer", ExternalProvider = "deezer", ExternalId = "9" }],
            [ProviderSong("7", "Island in the Sun"), ProviderSong("8", "Hash Pipe")]);

        Assert.Empty(await new MusicCatalogMerge(gateway.Object).MissingAlbumSongsAsync(_context, "Weezer", "Weezer", ["Buddy Holly"]));
    }

    [Fact]
    public async Task AlbumSongs_ExcludeOwnedTitlesAndRepeatedProviderTitles()
    {
        var gateway = AlbumGateway(
            [new Album { Title = "Visions", Artist = "Grimes", ExternalProvider = "deezer", ExternalId = "9" }],
            [
                ProviderSong("1", "Oblivion"),
                ProviderSong("2", "Genesis"),
                ProviderSong("3", "genesis"),
                ProviderSong("4", "Skin"),
                ProviderSong("5", "Know the Way")
            ]);

        var songs = await new MusicCatalogMerge(gateway.Object).MissingAlbumSongsAsync(
            _context, "Visions", "Grimes", ["OBLIVION", "Know the Way"]);

        Assert.Equal(["ext-deezer-song-2", "ext-deezer-song-4"], songs.Select(song => song.Id));
    }

    [Fact]
    public async Task AlbumSongs_LeaveOutSongsNoSourceCanPlayForTheListener()
    {
        var gateway = AlbumGateway(
            [new Album { Title = "Visions", Artist = "Grimes", ExternalProvider = "deezer", ExternalId = "9" }],
            [ProviderSong("1", "Oblivion"), ProviderSong("2", "Genesis"), ProviderSong("4", "Skin")]);
        gateway.Setup(item => item.ListPlayableSongsAsync(_context, It.IsAny<IReadOnlyList<Song>>()))
            .ReturnsAsync((ProtocolExecutionContext _, IReadOnlyList<Song> found) => found.Where(song => song.ExternalId == "4").ToList());

        var songs = await new MusicCatalogMerge(gateway.Object).MissingAlbumSongsAsync(_context, "Visions", "Grimes", ["Oblivion"]);

        Assert.Equal(["ext-deezer-song-4"], songs.Select(song => song.Id));
        gateway.Verify(item => item.ListPlayableSongsAsync(_context, It.Is<IReadOnlyList<Song>>(found =>
            found.Select(song => song.ExternalId).SequenceEqual(new[] { "2", "4" }))), Times.Once);
    }

    [Fact]
    public async Task AlbumSongs_SkipCandidatesWithoutProviderIdentity()
    {
        var gateway = AlbumGateway(
            [
                new Album { Title = "Visions", Artist = "Grimes" },
                new Album { Title = "Visions", Artist = "Grimes", ExternalProvider = "deezer", ExternalId = "9" }
            ],
            [ProviderSong("2", "Genesis")]);

        var songs = await new MusicCatalogMerge(gateway.Object).MissingAlbumSongsAsync(_context, "Visions", "Grimes", []);

        Assert.Equal(["ext-deezer-song-2"], songs.Select(song => song.Id));
        gateway.Verify(item => item.GetAlbumAsync(_context, "deezer", "9"), Times.Once);
    }

    [Theory]
    [InlineData("", "Grimes")]
    [InlineData("Visions", "")]
    public async Task AlbumSongs_NeedATitleAndAnArtist(string title, string artist)
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);

        Assert.Empty(await new MusicCatalogMerge(gateway.Object).MissingAlbumSongsAsync(_context, title, artist, []));
        gateway.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AdditionsLeaveOutAServiceThatNeverAnswers()
    {
        var hang = new TaskCompletionSource<SearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.SearchAsync(_context, It.IsAny<string>(), 0, It.IsAny<int>(), It.IsAny<int>(), null))
            .Returns(hang.Task);
        var merge = new MusicCatalogMerge(gateway.Object);
        try
        {
            // The limits only guard against a merge that waits for the service; the answer comes long before them.
            var songs = await merge.MissingAlbumSongsAsync(_context, "Visions", "Grimes", ["Oblivion"]).WaitAsync(TimeSpan.FromSeconds(20));
            var albums = await merge.MissingArtistAlbumsAsync(_context, "Grimes", [NativeAlbum("Visions")]).WaitAsync(TimeSpan.FromSeconds(20));

            Assert.Empty(songs);
            Assert.Empty(albums);
            Assert.False(hang.Task.IsCompleted);
        }
        finally
        {
            hang.TrySetException(new HttpRequestException("fixture"));
        }
    }

    [Theory]
    [InlineData("Visions", "Visions", true)]
    [InlineData("Visions (Deluxe Edition)", "Visions", true)]
    [InlineData("Visions", "Visions (Deluxe Edition)", true)]
    [InlineData("Starhand Visions", "Visions", false)]
    [InlineData("Visions of Gideon", "Visions", false)]
    [InlineData(null, "Visions", false)]
    // What a service adds to a title: its rating beside the other edition, its format, its edition and what it is music for.
    [InlineData("Scorpion (Explicit)", "Scorpion", true)]
    [InlineData("Scorpion (Clean)", "Scorpion", true)]
    [InlineData("HIGHEST IN THE ROOM - Single (Explicit)", "HIGHEST IN THE ROOM", true)]
    [InlineData("Death Race For Love (Bonus Track Version) (Explicit)", "Death Race for Love", true)]
    [InlineData("SO CLOSE TO WHAT??? (deluxe) (Clean)", "So Close to What", true)]
    [InlineData("Confessions (20th Anniversary Edition)", "Confessions", true)]
    [InlineData("Animal (Expanded Edition)", "Animal", true)]
    [InlineData("Racine Carrée (Standard US Version)", "Racine carrée", true)]
    [InlineData("The Forever Story", "The Forever Story (Extended Version)", true)]
    [InlineData("Wreck-It Ralph (Original Score)", "Wreck-It Ralph", true)]
    [InlineData("Dilwale (Original Motion Picture Soundtrack)", "Dilwale - Deluxe Edition", true)]
    [InlineData("Stay Alive (Prod. SUGA of BTS)", "Stay Alive", true)]
    // Another recording of it is another album.
    [InlineData("Red (Taylor's Version)", "Red", false)]
    [InlineData("The Final Countdown (Remixed)", "The Final Countdown", false)]
    [InlineData("Ruin My Life (Piano Version)", "Ruin My Life", false)]
    [InlineData("Animal + Cannibal (15th Anniversary)", "Animal", false)]
    [InlineData("Clean", "Explicit", false)]
    [InlineData("(Explicit)", "(Clean)", false)]
    // Titles that are only a sign.
    [InlineData("÷ (Deluxe)", "÷ (Deluxe)", true)]
    [InlineData("÷ (Deluxe)", "× (Deluxe)", false)]
    [InlineData("÷", "×", false)]
    [InlineData("- (Deluxe)", "÷ (Deluxe)", false)]
    [InlineData("?", "?", true)]
    [InlineData("?", "!", false)]
    public void IsSameAlbum_AcceptsOnlyEditionSuffixes(string? candidate, string libraryTitle, bool expected) =>
        Assert.Equal(expected, MusicCatalogMerge.IsSameAlbum(candidate, libraryTitle));

    private Mock<IProtocolProviderGateway> ArtistGateway(List<Artist> artists, Dictionary<string, List<Album>> albums)
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.SearchAsync(_context, It.IsAny<string>(), 0, 0, 20, null))
            .ReturnsAsync(new SearchResult { Artists = artists });
        foreach (var (artistId, list) in albums)
            gateway.Setup(item => item.GetArtistAlbumsAsync(_context, "deezer", artistId)).ReturnsAsync(list);
        return gateway;
    }

    private Mock<IProtocolProviderGateway> AlbumGateway(List<Album> candidates, List<Song> songs)
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.SearchAsync(_context, It.IsAny<string>(), 0, 10, 0, null))
            .ReturnsAsync(new SearchResult { Albums = candidates });
        gateway.Setup(item => item.GetAlbumAsync(_context, "deezer", "9"))
            .ReturnsAsync(new Album { Title = "Visions", Artist = "Grimes", Songs = songs });
        gateway.Setup(item => item.ListPlayableSongsAsync(_context, It.IsAny<IReadOnlyList<Song>>()))
            .ReturnsAsync((ProtocolExecutionContext _, IReadOnlyList<Song> found) => found);
        return gateway;
    }

    private static Mock<ILibraryArtistLinks> Links(params LibraryArtistLink[] found)
    {
        var links = new Mock<ILibraryArtistLinks>();
        links.Setup(item => item.ReadAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(found);
        return links;
    }

    private static Artist AppleArtist(string id, string name, int albumCount) => new()
    {
        Id = $"ext-applemusic-artist-{id}",
        Name = name,
        AlbumCount = albumCount,
        ExternalProvider = "applemusic",
        ExternalId = id
    };

    private static Album AppleAlbum(string id, string title) => new()
    {
        Id = $"ext-applemusic-album-{id}",
        Title = title,
        Artist = "Grimes",
        ExternalProvider = "applemusic",
        ExternalId = id
    };

    private static Artist ProviderArtist(string id, string name, int albumCount) => new()
    {
        Id = $"ext-deezer-artist-{id}",
        Name = name,
        AlbumCount = albumCount,
        ExternalProvider = "deezer",
        ExternalId = id
    };

    private static Album ProviderAlbum(string id, string title) => new()
    {
        Id = $"ext-deezer-album-{id}",
        Title = title,
        Artist = "Grimes",
        ExternalProvider = "deezer",
        ExternalId = id,
        Upc = title.ToLowerInvariant() switch
        {
            "visions" => "012345678912",
            "halfaxa" => "012345678929",
            "art angels" => "012345678905",
            _ => null
        }
    };

    private static Album NativeAlbum(string title)
    {
        var album = ProviderAlbum("native-" + title, title);
        album.IsLocal = true;
        album.ExternalProvider = null;
        album.ExternalId = null;
        return album;
    }

    private static Song ProviderSong(string id, string title) => new()
    {
        Id = $"ext-deezer-song-{id}",
        Title = title,
        Artist = "Grimes",
        ExternalProvider = "deezer",
        ExternalId = id
    };
}
