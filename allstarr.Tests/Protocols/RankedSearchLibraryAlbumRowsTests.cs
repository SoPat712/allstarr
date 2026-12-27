using System.Text.Json.Nodes;
using allstarr.Controllers.ClientApi;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Models.Domain;

namespace allstarr.Tests;

/// <summary>One row for an album the library has, whichever services have it too.</summary>
public sealed class RankedSearchLibraryAlbumRowsTests
{
    [Fact]
    public async Task AServicesCopyOfALibraryAlbumJoinsItWhicheverAnswersFirst()
    {
        RankedSearchRow Owned() => Library("home", "25", "Adele", 11, 2016);
        RankedSearchRow Deezer() => Service("deezer", "one", "25", "Adele", 11, 2015);
        RankedSearchRow Qobuz() => Service("qobuz", "two", "25", "Adele", 11, 2015);
        foreach (var libraryFirst in new[] { true, false })
        {
            var rows = await AlbumsAsync(libraryFirst, [Owned()], Deezer(), Qobuz());
            var row = Assert.Single(rows);
            Assert.Equal("home", row["Id"]!.GetValue<string>());
            Assert.Equal(["jellyfin", "deezer", "qobuz"], row["alsoOn"]!.AsArray().Select(copy => copy!["source"]!.GetValue<string>()));
        }
    }

    [Theory]
    // Another edition, another number of songs, another artist.
    [InlineData("25 (Deluxe)", "Adele", 14)]
    [InlineData("25", "Adele", 14)]
    [InlineData("25", "Somebody Else", 11)]
    public async Task AnotherAlbumStaysARowOfItsOwn(string title, string artist, int songs)
    {
        var rows = await AlbumsAsync(true, [Library("home", "25", "Adele", 11, 2015)], Service("deezer", "one", title, artist, songs, 2015));
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row => Assert.Null(row["alsoOn"]));
    }

    [Fact]
    public async Task ACopyThatDoesNotSayHowManySongsItHasJoinsTheAlbumOfTheOthers()
    {
        RankedSearchRow[] services = [Service("deezer", "one", "25", "Adele", null, 2015), Service("qobuz", "two", "25", "Adele", 11, 2015)];
        foreach (var libraryFirst in new[] { true, false })
        {
            // One song of the album at home isn't the whole album.
            var apart = await AlbumsAsync(libraryFirst, [Library("home", "25", "Adele", 1, 2015)], Copy(services));
            Assert.Equal([1, 2], apart.Select(row => row["alsoOn"]?.AsArray().Count ?? 1).Order());
            Assert.Null(apart.Single(row => row["Id"]!.GetValue<string>() == "home")["alsoOn"]);
            var whole = await AlbumsAsync(libraryFirst, [Library("home", "25", "Adele", 11, 2015)], Copy(services));
            Assert.Equal(3, Assert.Single(whole)["alsoOn"]!.AsArray().Count);
        }

        static RankedSearchRow[] Copy(RankedSearchRow[] rows) => [.. rows.Select(row => new RankedSearchRow(row.Item.DeepClone().AsObject(), row.Section, Album: row.Album))];
    }

    [Fact]
    public async Task WhatSomeoneAnsweredAboutAnAlbumDecides()
    {
        // Said to be another album: it stays apart though everything agrees, and so does another service's copy of it only on its own account.
        var apart = await AlbumsAsync(true, [Library("home", "25", "Adele", 11, 2015, new LibraryAlbumFix("deezer", "one", false, false))],
            Service("deezer", "one", "25", "Adele", 11, 2015));
        Assert.Equal(2, apart.Length);

        // Said to be the same one: it joins though it is called something else and has more songs.
        foreach (var libraryFirst in new[] { true, false })
        {
            var same = await AlbumsAsync(libraryFirst, [Library("home", "Twenty Five", "Adele", 10, null, new LibraryAlbumFix("deezer", "one", true, true))],
                Service("deezer", "one", "25", "Adele", 11, 2015));
            Assert.Equal("home", Assert.Single(same)["Id"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task WithoutTheAnswersAndBesideAnotherLibraryAlbumNothingJoins()
    {
        var unknown = Library("home", "25", "Adele", 11, 2015);
        unknown.AlbumFixes = null;
        Assert.Equal(2, (await AlbumsAsync(true, [unknown], Service("deezer", "one", "25", "Adele", 11, 2015))).Length);
        Assert.Equal(2, (await AlbumsAsync(true, [Library("home", "25", "Adele", 11, 2015), Library("twice", "25", "Adele", 11, 2015)])).Length);
    }

    private static async Task<JsonNode[]> AlbumsAsync(bool libraryFirst, RankedSearchRow[] library, params RankedSearchRow[] services)
    {
        JsonNode? last = null;
        var snapshots = new RankedSearchSnapshots("adele 25", 10, ["albums"], null, new ManualTimeProvider(),
            (value, _) => { last = RankedSearchSnapshotJson.Of(value); return Task.CompletedTask; }, sourceOrder: ["deezer", "qobuz"]);
        var running = snapshots.RunAsync(CancellationToken.None);
        if (libraryFirst) await snapshots.AddLibraryAsync(library, CancellationToken.None);
        foreach (var service in services) await snapshots.AddAsync(service.Item["source"]!.GetValue<string>(), [service], CancellationToken.None);
        if (!libraryFirst) await snapshots.AddLibraryAsync(library, CancellationToken.None);
        snapshots.Complete([]);
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        return last!["sections"]!["albums"]!.AsArray().Select(row => row!).ToArray();
    }

    private static RankedSearchRow Library(string id, string title, string artist, int songs, int? year, params LibraryAlbumFix[] answers) => new(
        new JsonObject { ["Id"] = id, ["Name"] = title, ["source"] = "jellyfin", ["sourceName"] = "Jellyfin", ["score"] = 130d }, "albums",
        Native: new NativeMusicItem<object>(MusicItemKind.Album, id, title, artist, new object())
        { AlbumMetadata = new Album { Id = id, Title = title, Artist = artist, SongCount = songs, Year = year, IsLocal = true } })
    { AlbumFixes = answers };

    private static RankedSearchRow Service(string source, string id, string title, string artist, int? songs, int year) => new(
        new JsonObject { ["Id"] = source + "-" + id, ["Name"] = title, ["source"] = source, ["sourceName"] = source, ["score"] = 130d }, "albums",
        Album: new Album { Id = source + "-" + id, Title = title, Artist = artist, SongCount = songs, Year = year, ExternalProvider = source, ExternalId = id });
}
