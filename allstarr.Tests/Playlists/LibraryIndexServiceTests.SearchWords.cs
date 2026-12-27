using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed partial class LibraryIndexServiceTests
{
    private async Task<ProtocolExecutionContext> SeedSearchWordsAsync()
    {
        var viewer = Context(_userA, "principal-a");
        LibraryTrackIndexInput Song(string id, string title, string artist, long milliseconds) => Input() with
        {
            BackendItemId = id,
            FilePath = "/media/music/" + id + ".flac",
            Title = title,
            Artist = artist,
            AlbumArtist = artist,
            Album = title,
            DurationMilliseconds = milliseconds,
            Isrc = null
        };
        await _service.UpsertAsync(viewer, Song("vertigo", "Vertigo", "Griff", 179_757));
        await _service.UpsertAsync(viewer, Song("shh", "SHH…DON’T SAY IT", "FLETCHER", 171_000));
        await _service.UpsertAsync(viewer, Song("sowhat", "So What", "P!nk", 215_000));
        await _service.UpsertAsync(viewer, Song("kamakazi", "Kamakazi", "Lil Mosey", 139_200));
        await _service.UpsertAsync(viewer, Song("mona", "Mona Lisa", "Dominic Fike", 136_000));
        await _service.UpsertAsync(viewer, Song("gone", "Vertigo Acoustic", "Griff", 181_000));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.LibraryTracks.SingleAsync(track => track.BackendItemId == "gone")).IndexedAt = LibraryTrackRecord.Gone;
            await db.SaveChangesAsync();
        }
        await _service.WarmOwnershipAsync(viewer);
        return viewer;
    }

    [Theory]
    [InlineData("vertigo griff", "vertigo", "Vertigo Griff")]
    [InlineData("pink so what", "sowhat", "P!nk So What")]
    [InlineData("so what p!nk", "sowhat", "So What P!nk")]
    [InlineData("griff vertigo", "vertigo", "Griff Vertigo")]
    [InlineData("VERTIGO  Griff", "vertigo", "Vertigo Griff")]
    [InlineData("shh don't say it", "shh", "SHH…DON’T SAY IT")]
    [InlineData("shh... don’t say it", "shh", "SHH…DON’T SAY IT")]
    [InlineData("shh dont say it fletcher", "shh", "SHH…DON’T SAY IT FLETCHER")]
    [InlineData("mona lisa dominic fike", "mona", "Mona Lisa Dominic Fike")]
    [InlineData("mona li", "mona", null)]
    public async Task SearchWordsFindTheLibrarySongInAnyFieldOrderAndSpelling(string query, string id, string? spelling)
    {
        var viewer = await SeedSearchWordsAsync();
        var match = Assert.Single(await _service.FindByWordsAsync(viewer, query, 20));
        Assert.Equal(id, match.BackendItemId);
        Assert.Equal(spelling, match.Spelling);
    }

    [Theory]
    [InlineData("kamikaze lil mosey")]
    [InlineData("lil mosey")]
    [InlineData("vertigo acoustic")]
    [InlineData("vi")]
    public async Task SearchWordsGuessNoMisspellingsAndLeaveOutArtistOnlyMatchesAndSongsGoneFromTheMediaServer(string query)
    {
        var viewer = await SeedSearchWordsAsync();
        Assert.Empty(await _service.FindByWordsAsync(viewer, query, 20));
    }

    [Theory]
    [InlineData("mona lisa dominic fike", "Mona Lisa", "Dominic Fike")]
    [InlineData("dominic fike mona lisa", "Mona Lisa", "Dominic Fike")]
    // The name typed last may still be unfinished.
    [InlineData("mona lisa domi", "Mona Lisa", "Dominic Fike")]
    [InlineData("dominic fike mon", "Mona Lisa", "Dominic Fike")]
    // One name alone, or an artist beside words that name nothing of theirs, is left to the media server.
    [InlineData("mona lisa", null, null)]
    [InlineData("dominic fike", null, null)]
    [InlineData("griff mona lisa", null, null)]
    [InlineData("lisa dominic fike", null, null)]
    public async Task SearchFindsTheAlbumAndArtistTypedTogether(string query, string? album, string? artist)
    {
        var viewer = await SeedSearchWordsAsync();
        var names = await _service.FindNamesAsync(viewer, query, 2);
        Assert.Equal(album == null ? [] : [new LibraryAlbumName(album, artist!)], names.Albums);
        Assert.Equal(artist, names.Artist);
    }

    [Fact]
    public async Task SearchListsTheListenersAlbumAndArtistWhenBothNamesAreTyped()
    {
        var viewer = await SeedSearchWordsAsync();
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "mona lisa dominic fike", 0, 20, 20, null))
            .ReturnsAsync(new SearchResult { Albums = [new Album { Id = "ext-deezer-album-mona", Title = "Mona Lisa", Artist = "Dominic Fike", ExternalProvider = "deezer", ExternalId = "mona" }] });
        // The media server looks for all the words in one name.
        var native = new Mock<INativeMusicSearch<string>>();
        native.Setup(item => item.SearchAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        native.Setup(item => item.SearchAgainAsync("Mona Lisa", It.IsAny<CancellationToken>())).ReturnsAsync(
            [new(MusicItemKind.Album, "own-album", "Mona Lisa", "Dominic Fike", ""), new(MusicItemKind.Album, "other-album", "Mona Lisa", "Somebody Else", "")]);
        native.Setup(item => item.SearchAgainAsync("Dominic Fike", It.IsAny<CancellationToken>())).ReturnsAsync(
            [new(MusicItemKind.Artist, "own-artist", "Dominic Fike", null, ""), new(MusicItemKind.Album, "another-album", "Sunburn", "Dominic Fike", "")]);

        var result = await new MusicSearchService(gateway.Object, _service, factory: _factory).SearchAsync(viewer,
            new MusicSearchRequest("mona lisa dominic fike", MusicSearchWindow.None, new(20), new(20), MusicSearchWindow.None), native.Object);

        // The service's copy of the album the listener has is left out.
        Assert.Equal(["own-album"], result.Albums.Select(entry => entry.Native?.Id ?? entry.Album!.Id));
        Assert.Equal(["own-artist"], result.Artists.Select(entry => entry.Native?.Id ?? entry.Artist!.Id));
    }

    [Fact]
    public async Task SearchWordsWaitForNothingBeforeTheLibraryIndexIsBuilt()
    {
        var viewer = Context(_userA, "principal-a");
        await _service.UpsertAsync(viewer, Input() with { Title = "Vertigo", Artist = "Griff" });
        Assert.Empty(await _service.FindByWordsAsync(viewer, "vertigo griff", 20));
        await _service.WarmOwnershipAsync(viewer);
        Assert.Single(await _service.FindByWordsAsync(viewer, "vertigo griff", 20));
    }

    [Fact]
    public async Task SearchTiesAServiceSongToTheLibrarySongWithTheSameTitleMainArtistAndLength()
    {
        var viewer = await SeedSearchWordsAsync();
        LibraryRecordingLookup Lookup(string id, string title, string artist, double seconds, string? isrc = null) =>
            new("ext-deezer-song-" + id, null, isrc, "deezer", id, new LibraryRecordingFacts(title, artist, title, seconds));

        var found = await _service.FindKnownRecordingTracksAsync(viewer,
        [
            Lookup("same", "Vertigo", "Griff", 180),
            Lookup("longer", "Vertigo", "Griff", 185),
            Lookup("other-artist", "Vertigo", "Khalid", 180),
            Lookup("misspelled", "Kamikaze", "Lil Mosey", 139),
            Lookup("live", "Mona Lisa (Live)", "Dominic Fike", 136)
        ]);

        Assert.Equal("vertigo", Assert.Single(found, pair => pair.Key == "ext-deezer-song-same").Value);
        // Lookups without facts, as mixes and playlists send, are tied by identifiers only.
        Assert.Empty(await _service.FindKnownRecordingTracksAsync(viewer, [new("ext-deezer-song-same", null, null, "deezer", "same")]));
        Assert.Single(found);
    }

    [Fact]
    public async Task SearchListsTheListenersOwnSongFirstForTitleAndArtistWordsAndHidesItsServiceCopy()
    {
        var viewer = await SeedSearchWordsAsync();
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "vertigo griff", 20, 0, 0, null))
            .ReturnsAsync(new SearchResult
            {
                Songs =
                [
                    new Song { Id = "ext-deezer-song-vertigo", Title = "Vertigo", Artist = "Griff", Album = "Vertigo", Duration = 180,
                        ExternalProvider = "deezer", ExternalId = "vertigo" },
                    new Song { Id = "ext-deezer-song-khalid", Title = "Vertigo", Artist = "Khalid", Duration = 201,
                        ExternalProvider = "deezer", ExternalId = "khalid" }
                ]
            });
        var native = new Mock<INativeMusicSearch<string>>();
        native.Setup(item => item.SearchAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        native.Setup(item => item.GetSongsAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string> ids, CancellationToken _) => ids.Where(id => id == "vertigo")
                .Select(id => new NativeMusicItem<string>(MusicItemKind.Song, id, "Vertigo", "Griff", "own copy")
                { DurationSeconds = 179.757, AlbumText = "Vertigo" }).ToArray());

        var result = await new MusicSearchService(gateway.Object, _service, factory: _factory).SearchAsync(viewer,
            new MusicSearchRequest("vertigo griff", new(20), MusicSearchWindow.None, MusicSearchWindow.None, MusicSearchWindow.None),
            native.Object);

        Assert.Equal(["vertigo", "ext-deezer-song-khalid"], result.Songs.Select(entry => entry.Native?.Id ?? entry.Song!.Id));
    }
}
