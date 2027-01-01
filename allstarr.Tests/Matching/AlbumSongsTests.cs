using allstarr.Core.Music;
using allstarr.Models.Domain;

namespace allstarr.Tests.Matching;

public class AlbumSongsTests
{
    private static bool Same(string title, string artist, string other, string otherArtist, int seconds = 181, int? otherSeconds = 181) =>
        AlbumSongs.SameSong(new(title, artist, seconds * 1000L), "Album", new Song { Title = other, Artist = otherArtist, Duration = otherSeconds }, "Album");

    [Theory]
    [InlineData("Just What I Am", "Kid Cudi feat. King Chip", "Just What I Am (Explicit Version)", "Kid Cudi")]
    [InlineData("Just What I Am", "Kid Cudi", "Just What I Am (Edited Version)", "Kid Cudi")]
    [InlineData("Unfuckwittable", "Kid Cudi", "Unf***wittable (Edited Version)", "Kid Cudi")]
    [InlineData("F**k You", "CeeLo Green", "Fuck You", "CeeLo Green")]
    // A soundtrack filed under "Various Artists", by a cast whose name reads like two artists.
    [InlineData("Edge of Great", "Various Artists", "Edge of Great (feat. Madison Reyes & Jeremy Shada)", "Julie and the Phantoms Cast")]
    [InlineData("Feel It (From The Original Series “Invincible”)", "d4vd", "Feel It (From “Invincible”)", "d4vd")]
    public void OneSongIsKnownHoweverItsTitleIsPrinted(string title, string artist, string other, string otherArtist) =>
        Assert.True(Same(title, artist, other, otherArtist));

    [Theory]
    [InlineData("Belong to You", "Belong to You (remix)", 185, 185)]
    [InlineData("Calm Down", "Calm Down", 239, 220)]
    [InlineData("Good Day", "Good D*****t", 181, 181)]
    [InlineData("Halo", "Halo (Live)", 181, 181)]
    public void AnotherVersionLengthOrWordIsAnotherSong(string title, string other, int seconds, int otherSeconds) =>
        Assert.False(Same(title, "Artist", other, "Artist", seconds, otherSeconds));

    [Fact]
    public void VariousArtistsProvesNothingWhereALengthIsMissing() =>
        Assert.False(Same("Edge of Great", "Various Artists", "Edge of Great", "Julie and the Phantoms Cast", otherSeconds: null));

    private static Song Listed(string provider, string id, string title, int seconds = 191, string? isrc = null, int? rating = null, string album = "Say what you see") => new()
    {
        Title = title,
        Artist = "Say Now",
        Album = album,
        Duration = seconds,
        Isrc = isrc,
        ExplicitContentLyrics = rating,
        ExternalProvider = provider,
        ExternalId = id
    };

    private static Album Release(bool? isExplicit, params Song[] songs) => new() { Title = songs[0].Album, Artist = "Say Now", IsExplicit = isExplicit, Songs = [.. songs] };

    private static string[] Copies(params Album[] releases) =>
        [.. AlbumSongs.Copies(releases).Select(copies => string.Join("+", copies.Select(song => song.ExternalProvider + song.ExternalId)))];

    [Fact]
    public void EachSongOfAnAlbumIsPairedWithItsCopyOnEveryRelease() =>
        Assert.Equal(["a1+b1+c1", "a2+b2", "b3+c3"], Copies(
            Release(null, Listed("a", "1", "Hot & talking", isrc: "GBAHS2600820", album: "Say what you see - EP"), Listed("a", "2", "Pillow", 182, album: "Say what you see - EP")),
            Release(null, Listed("b", "1", "Hot & talking", 192, "GBAHS2600820"), Listed("b", "2", "Pillow", 183), Listed("b", "3", "Money man", 209)),
            // Its "Pillow" is four seconds longer than the first one's.
            Release(null, Listed("c", "3", "Money man", 210), Listed("c", "1", "Hot & talking"), Listed("c", "2", "Pillow", 186))));

    [Theory]
    [InlineData("Pillow (Live)", 182, null, null)]
    [InlineData("Pillow", 190, null, null)]
    [InlineData("Pillow", 182, "GBAHS2600999", null)]
    [InlineData("Pillow", 182, null, 1)]
    [InlineData("Pillow (Remix)", 182, null, null)]
    public void ASongThatDiffersBetweenTheReleasesStaysApart(string title, int seconds, string? isrc, int? rating) =>
        Assert.Empty(Copies(Release(null, Listed("a", "1", "Pillow", 182, "GBAHS2600907", 0)), Release(null, Listed("b", "1", title, seconds, isrc, rating))));

    [Theory]
    [InlineData(null, false)]
    [InlineData("GBAHS2600907", true)]
    public void ACleanReleasesSongIsTheExplicitOnesOnlyByItsCode(string? isrc, bool same) =>
        Assert.Equal(same ? ["a1+b1"] : [], Copies(Release(true, Listed("a", "1", "Pillow", 182, isrc)), Release(false, Listed("b", "1", "Pillow", 182, isrc))));

    [Fact]
    public void ASongThatCouldBeTwoOfAnotherReleasesIsPairedWithNeither() =>
        Assert.Equal(["a1+b1"], Copies(
            Release(null, Listed("a", "1", "Pillow", 182), Listed("a", "2", "Interlude", 40)),
            Release(null, Listed("b", "1", "Pillow", 182), Listed("b", "2", "Interlude", 40), Listed("b", "3", "Interlude", 41))));

    // The same album, a bonus edition, and a deluxe with some of its songs on it under other codes.
    [Theory]
    [InlineData(14, 0, 14, 14, true)]
    [InlineData(14, 0, 14, 20, true)]
    [InlineData(14, 0, 20, 14, true)]
    [InlineData(7, 1, 14, 14, true)]
    [InlineData(1, 0, 1, 1, true)]
    // Too few songs, and a single or a short EP named like the album.
    [InlineData(7, 0, 14, 14, false)]
    [InlineData(1, 1, 1, 14, false)]
    [InlineData(1, 1, 14, 1, false)]
    [InlineData(4, 4, 4, 14, false)]
    [InlineData(0, 0, 14, 14, false)]
    public void TwoWholeAlbumsAreOneWhenEnoughOfTheLongerIsShared(int shared, int recorded, int first, int second, bool one) =>
        Assert.Equal(one, AlbumSongs.AreOneRelease(shared, recorded, first, second));

    [Theory]
    [InlineData("Night Drive", 200, 1, 2, 2, true)]
    [InlineData("Night Drive", 207, 1, 2, 2, true)]
    // Too long, another version, another place or disc, and a disc with a song more.
    [InlineData("Night Drive", 210, 1, 2, 2, false)]
    [InlineData("Night Drive (Live)", 200, 1, 2, 2, false)]
    [InlineData("Night Drive", 200, 1, 3, 2, false)]
    [InlineData("Night Drive", 200, 2, 2, 2, false)]
    [InlineData("Night Drive", 200, 1, 2, 3, false)]
    public void ASongUnderAnotherTitleIsKnownByItsPlaceAndLength(string title, int seconds, int disc, int track, int songs, bool same)
    {
        AlbumSongs.LibrarySong[] own = [new("Intro", "Artist", 60_000, "l1", 1, 1), new("Yakou", "Artist", 200_000, "l2", 1, 2)];
        var other = new Song { Title = title, Artist = "Artist", Duration = seconds, DiscNumber = disc, Track = track };
        var release = new Album { Title = "Album", Songs = [new() { Title = "Intro", Duration = 60, Track = 1 }, other] };
        if (songs == 3) release.Songs.Add(new() { Title = "Bonus", Duration = 90, Track = 3 });
        Assert.Equal(same ? [(own[1], other)] : [], AlbumSongs.AtSamePlace(own, "Album", release, [own[1]], [other]));
    }

    [Fact]
    public void TwoAlbumsShareSongsByCodeFirstAndACleanReleaseSharesOnlyTheSameRecordings()
    {
        static Song Track(string title, string? isrc) => new() { Title = title, Artist = "Artist", Duration = 200, Isrc = isrc };
        // The second album names the first song another way and lists a second take of the second one's title.
        var own = new Album { Title = "Album", Songs = [Track("Intro", null), Track("Song", "QZTWN2600002"), Track("Other", "QZTWN2600003")] };
        var other = new Album { Title = "Album", Songs = [Track("Song", null), Track("Song (feat. Somebody)", "QZTWN2600002"), Track("Intro", null)] };
        Assert.Equal((2, 1), AlbumSongs.Shared(own, other));

        own.IsExplicit = true;
        other.IsExplicit = true;
        Assert.Equal((2, 1), AlbumSongs.Shared(own, other));
        other.IsExplicit = false;
        Assert.Equal((1, 1), AlbumSongs.Shared(own, other));
    }

    /// <summary>Releases of the library's "Album" ("Hit" and "Ballad"), in the listener's source order.</summary>
    [Theory]
    // A bonus track, an extra song or a missing song at the first service is outvoted by the others.
    [InlineData("b", "a:Album:Hit,Ballad,Older single", "b:Album:Hit,Ballad", "c:Album:Hit,Ballad")]
    [InlineData("b", "a:Album:Hit,Ballad", "b:Album:Hit,Ballad,Third", "c:Album:Hit,Ballad,Third")]
    // One that has all of the library's songs goes before one that lacks some, however many agree on that.
    [InlineData("c", "a:Album:Hit", "b:Album:Hit", "c:Album:Hit,Ballad,Third")]
    // A deluxe edition isn't the album the library has, even when more services list that one.
    [InlineData("c", "a:Album (Deluxe Edition):Hit,Ballad,Extra", "b:Album (Deluxe Edition):Hit,Ballad,Extra", "c:Album:Hit,Ballad")]
    // Equals go by the listener's order, and guests in a title don't make it another song.
    [InlineData("a", "a:Album:Hit (feat. Someone),Ballad,Third", "b:Album:Hit,Ballad,Third")]
    [InlineData("a", "a:Album:Hit,Ballad,Third", "b:Album:Hit,Ballad")]
    public void TheReleaseTheServicesAgreeOnStandsForTheAlbum(string expected, params string[] releases)
    {
        var albums = releases.Select(release => release.Split(':')).Select(parts => new Album
        {
            ExternalId = parts[0],
            Title = parts[1],
            Songs = [.. parts[2].Split(',').Select(title => new Song { Title = title })]
        }).ToArray();

        Assert.Equal(expected, Chosen(albums)?.ExternalId);
    }

    [Fact]
    public void AListCutShortStandsForTheAlbumOnlyWhenThereIsNoOther()
    {
        var cut = new Album { ExternalId = "cut", Title = "Album", SongCount = 3, Songs = [new() { Title = "Hit" }, new() { Title = "Ballad" }] };
        var other = new Album { ExternalId = "other", Title = "Album", Songs = [new() { Title = "Hit" }] };

        Assert.Equal("other", Chosen(cut, other)?.ExternalId);
        Assert.Equal("cut", Chosen(cut)?.ExternalId);
        Assert.Null(Chosen());
    }

    [Fact]
    public void AnExplicitReleaseGoesBeforeItsCleanTwinWhicheverServiceIsFirst()
    {
        static Album Rated(string id, bool? isExplicit) => new() { ExternalId = id, Title = "Album", IsExplicit = isExplicit, Songs = [new() { Title = "Hit" }] };

        Assert.Equal("explicit", Chosen(Rated("clean", false), Rated("explicit", true))?.ExternalId);
        // "Not explicit" beside a service that says nothing is no reason to pass over the first one.
        Assert.Equal("clean", Chosen(Rated("clean", false), Rated("unsaid", null))?.ExternalId);
    }

    [Theory]
    [InlineData("1", "-,1,2", "1,1,2")]
    [InlineData("-", "-,1", "-,-")]
    [InlineData("-,2", "1,2", "-,2")]
    [InlineData("2", "-,2", "1,2")]
    public void DiscsBeside_FollowTheFilesSoAnAppKeepsTheAlbumTogether(string library, string added, string expected)
    {
        static int?[] Discs(string list) => [.. list.Split(',').Select(disc => disc == "-" ? (int?)null : int.Parse(disc))];
        Assert.Equal(Discs(expected), AlbumSongs.DiscsBeside(Discs(library), Discs(added)));
    }

    private static Album? Chosen(params Album[] releases) => AlbumSongs.MostAgreed(releases, album => album,
        album => new[] { "hit", "ballad" }.Except(album.Songs.Select(song => AlbumSongs.TitleKey(song.Title))).Count(), "Album", cleanOnly: false);
}
