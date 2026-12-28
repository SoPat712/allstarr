using System.Text.Json;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed partial class TrackIdentityServiceTests
{
    [Theory]
    [InlineData("Smoochies", "Ashnikko", "Smoochies")]
    [InlineData("Smoochies (Deluxe Edition)", "Ashnikko", "Smoochies")]
    [InlineData("Smoochies", "", "Smoochies")]
    // Many acts have one of these, an album named after the act says nothing new, and another act's album is not this one's.
    [InlineData("Greatest Hits", "Ashnikko", null)]
    [InlineData("Ashnikko", "Ashnikko", null)]
    [InlineData("Smoochies", "Someone Else", null)]
    [InlineData("Weedkiller", "Ashnikko", null)]
    public void LibraryArtist_SharedAlbumNeedsATitleOfItsOwnUnderTheSameArtist(string serviceTitle, string serviceArtist, string? expected) =>
        Assert.Equal(expected, LibraryArtistIndex.SharedAlbums("Ashnikko", ["Smoochies", "Greatest Hits", "Ashnikko"],
            [new Album { Title = serviceTitle, Artist = serviceArtist }]).SingleOrDefault());

    [Fact]
    public void LibraryArtist_SharedAlbumsListEveryTitleBothHaveOnceAndUpToTheLimit()
    {
        string[] library = ["Smoochies", "Demidevil", "Weedkiller", "Greatest Hits", "Hi It's Me"];
        Album[] service =
        [
            new() { Title = "Weedkiller", Artist = "Ashnikko" },
            new() { Title = "Smoochies (Deluxe Edition)", Artist = "Ashnikko" },
            new() { Title = "Smoochies", Artist = "Ashnikko" },
            new() { Title = "Greatest Hits", Artist = "Ashnikko" },
            new() { Title = "Demidevil", Artist = "Someone Else" },
            new() { Title = "Hi It's Me", Artist = "Ashnikko" }
        ];

        Assert.Equal(["Weedkiller", "Smoochies", "Hi It's Me"], LibraryArtistIndex.SharedAlbums("Ashnikko", library, service));
        Assert.Equal(["Weedkiller", "Smoochies"], LibraryArtistIndex.SharedAlbums("Ashnikko", library, service, limit: 2));
    }

    [Theory]
    // A single by two artists: the library files it under the other one, and the service names the guest in the title.
    [InlineData("des fleurs x stromae", "Stromae", "des fleurs", "Tove Lo, Stromae", "des fleurs")]
    [InlineData("des fleurs", "Tove Lo & Stromae", "des fleurs", "Tove Lo, Stromae", "des fleurs")]
    [InlineData("des fleurs (feat. Stromae)", "Tove Lo, Stromae", "des fleurs", "Tove Lo, Stromae", "des fleurs")]
    // Somebody else's album on either side, one of the artist's own with that title, or a name nobody credits, says nothing.
    [InlineData("des fleurs", "Stromae", "des fleurs", "Tove Lo, Stromae", null)]
    [InlineData("des fleurs", "Tove Lo", "des fleurs", "Tove Lo, Stromae", null)]
    [InlineData("des fleurs", "Stromae", "des fleurs", "Tove Lo", null)]
    [InlineData("des fleurs x Nina Holt", "Stromae", "des fleurs", "Tove Lo, Stromae", null)]
    public void LibraryArtist_AnAlbumBothSidesCreditTheArtistOnIsShared(string serviceTitle, string serviceArtist, string libraryTitle,
        string libraryArtists, string? expected) =>
        Assert.Equal(expected, LibraryArtistIndex.SharedAlbums("Stromae", [], [new Album { Title = serviceTitle, Artist = serviceArtist }],
            guestAlbums: [new(libraryTitle, libraryArtists)]).SingleOrDefault());

    [Theory]
    // The service prints the guest only in the album's artist list.
    [InlineData("it's not u it's me", "Bea Miller", new[] { "Bea Miller", "6LACK" }, "it’s not u it’s me")]
    [InlineData("it's not u it's me", "Bea Miller", new[] { "Bea Miller" }, null)]
    // Stars stand for the letters the file spells out, one each.
    [InlineData("First F**k - Single", "6LACK & Jhené Aiko", new string[0], "First Fuck")]
    [InlineData("First F***k - Single", "6LACK & Jhené Aiko", new string[0], null)]
    [InlineData("First F**k - Single", "Someone Else", new string[0], null)]
    public void LibraryArtist_ASharedAlbumIsFoundByItsArtistListAndUnderACensoredTitle(string serviceTitle, string serviceArtist,
        string[] serviceArtists, string? expected) =>
        Assert.Equal(expected, LibraryArtistIndex.SharedAlbums("6LACK", ["First Fuck"],
            [new Album { Title = serviceTitle, Artist = serviceArtist, Artists = [.. serviceArtists.Select(name => new Artist { Name = name })] }],
            guestAlbums: [new("it’s not u it’s me", "Bea Miller, 6LACK")]).SingleOrDefault());

    [Fact]
    public async Task LibraryArtist_ASharedAlbumTieSavedByAnEarlierVersionNoLongerLinksTheArtists()
    {
        await SeedArtistAlbumAsync("Velvet Harbor", "Lanterns Over Kelp");
        var index = ArtistAlbumIndex(new Mock<IProtocolProviderGateway>());
        // The first read saves the name's song links; earlier versions kept album ties under the same key beside them.
        Assert.Empty(await index.ReadAsync(_userA, "Velvet Harbor"));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var songs = await db.ExternalMetadataSnapshots.SingleAsync(row => row.ResourceKind == "library-artist-index");
            var payload = JsonSerializer.Serialize(new[] { new { ProviderId = "deezer", ArtistId = "namesake", Album = "Lanterns Over Kelp" } });
            db.ExternalMetadataSnapshots.Add(new()
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = songs.OwnerUserId,
                Protocol = songs.Protocol,
                BackendInstanceId = songs.BackendInstanceId,
                BackendPrincipalId = songs.BackendPrincipalId,
                ProviderId = "allstarr",
                ResourceKind = "library-artist-album-link",
                ExternalIdHash = songs.ExternalIdHash,
                SnapshotVersion = 1,
                ProviderRevision = "album",
                PayloadJson = payload,
                PayloadSha256 = CanonicalCatalogKeys.Hash(payload),
                CorrelationId = "library-artist-link",
                RetrievedAt = _clock.UtcNow
            });
            await db.SaveChangesAsync();
        }

        Assert.Empty(await index.ReadAsync(_userA, "Velvet Harbor"));
        Assert.Empty((await index.ReadProofAsync(_userA, "Velvet Harbor")).Songs);
        Assert.Empty((await index.ReadSavedAsync(_userA, ["Velvet Harbor"])).GetValueOrDefault("Velvet Harbor") ?? []);
        // The pair is an open question again, and a person's answer still settles it.
        await index.RecordCandidatesAsync(_userA, ["Velvet Harbor"], [new Artist { Name = "Velvet Harbor", ExternalProvider = "deezer", ExternalId = "namesake" }]);
        Assert.Equal("namesake", Assert.Single((await index.ReadReviewAsync(_userA, ["Velvet Harbor"]))["Velvet Harbor"].Candidates).ArtistId);
        Assert.True(await index.SetFixAsync(_userA, "Velvet Harbor", "deezer", "namesake", true));
        Assert.Equal(new LibraryArtistLink("deezer", "namesake"), Assert.Single(await index.ReadAsync(_userA, "Velvet Harbor")));
        Assert.Empty((await index.ReadReviewAsync(_userA, ["Velvet Harbor"]))["Velvet Harbor"].Candidates);
    }

    [Fact]
    public async Task LibraryArtist_LookingANameUpRecordsSameNamedArtistsWithoutCheckingTheirAlbumsOrLinkingThem()
    {
        await SeedArtistAlbumAsync("Velvet Harbor", "Lanterns Over Kelp");
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Velvet Harbor", 0, 0, 20, null))
            .ReturnsAsync(new SearchResult
            {
                Artists =
                [
                    new Artist { Name = "Velvet Harbor", ExternalProvider = "deezer", ExternalId = "same", AlbumCount = 9 },
                    new Artist { Name = "VELVET HARBOR", ExternalProvider = "qobuz", ExternalId = "namesake" },
                    // Another name is not this artist at all.
                    new Artist { Name = "Velvet Harbor Tribute", ExternalProvider = "deezer", ExternalId = "tribute" }
                ]
            });
        // This artist has the library's album, which once was enough to tie them.
        gateway.Setup(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "same"))
            .ReturnsAsync([new Album { Title = "Lanterns Over Kelp", Artist = "Velvet Harbor" }]);
        var index = ArtistAlbumIndex(gateway);

        await index.DiscoverAsync(_userA, "Velvet Harbor");
        await index.DiscoverAsync(_userA, "Velvet Harbor");

        Assert.Empty(await index.ReadAsync(_userA, "Velvet Harbor"));
        Assert.Equal(["namesake", "same"], (await index.ReadReviewAsync(_userA, ["Velvet Harbor"]))["Velvet Harbor"].Candidates
            .Select(candidate => candidate.ArtistId).Order(StringComparer.Ordinal));
        gateway.Verify(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), 0, 0, 20, null), Times.Once);
        gateway.Verify(item => item.GetArtistAlbumsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.False(await db.ExternalMetadataSnapshots.AnyAsync(row => row.ResourceKind == "library-artist-album-link"));
    }

    private LibraryArtistIndex ArtistAlbumIndex(Mock<IProtocolProviderGateway> gateway)
    {
        var (_, context) = LinkLibraryIndex();
        var access = new Mock<IBackendLibraryAccessResolver>();
        access.Setup(item => item.ResolveUserAsync(_userA, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BackendLibraryAccessContext(context, new(true, ["music"])));
        return new LibraryArtistIndex(_factory, access.Object, _clock,
            new(gateway.Object, new(), Microsoft.Extensions.Logging.Abstractions.NullLogger<TrackMatchPlayableSearch>.Instance), gateway.Object, _service);
    }

    private async Task SeedArtistAlbumAsync(string artist, string album)
    {
        var track = await SeedLinkLibraryTrackAsync(artist, artist, 180000, title: "Song on " + album, createRecording: false);
        await using var db = await _factory.CreateDbContextAsync();
        await db.LibraryTracks.Where(item => item.Id == track.Id).ExecuteUpdateAsync(update => update.SetProperty(item => item.Album, album));
    }
}
