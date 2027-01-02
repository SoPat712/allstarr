using allstarr.Core.Music;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using allstarr.Services.Common;

namespace allstarr.Tests;

public sealed class SearchResultOrderTests
{
    private static Song Song(string provider, string title, string artist, int seconds = 200, string album = "", string? isrc = null) => new()
    {
        Id = $"{provider}-{title}-{artist}-{album}",
        ExternalProvider = provider,
        ExternalId = $"{title}-{artist}-{album}",
        Title = title,
        Artist = artist,
        Artists = [artist],
        Album = album,
        Duration = seconds,
        Isrc = isrc
    };

    private static List<Song> Order(string query, params SearchResult[] answers)
    {
        var reader = new SearchReader(query);
        foreach (var answer in answers) reader.Add(answer.Songs[0].ExternalProvider!, SearchListing.Of(answer));
        var songs = answers.SelectMany(answer => answer.Songs).ToArray();
        var services = answers.Select(answer => answer.Songs[0].ExternalProvider).ToList();
        return new SearchAnswerOrder(reader.Read()).Songs(songs, (song, index) => (services.IndexOf(song.ExternalProvider), index));
    }

    [Fact]
    public void OfSongsWithOneTitleTheOneTheServicesAgreeOnComesFirst()
    {
        var ranked = Order("hello",
            new() { Songs = [Song("deezer", "Hello", "Night Uploads"), Song("deezer", "Hello", "Somebody Else"), Song("deezer", "Hello", "Adele")] },
            new() { Songs = [Song("qobuz", "Hello", "Adele"), Song("qobuz", "Hello", "Another Band")] },
            new() { Songs = [Song("tidal", "Hello", "Martin Solveig"), Song("tidal", "Hello", "Adele")] });

        Assert.Equal("Adele", ranked[0].Artist);
        // What only one service has stays in the listener's order of services.
        Assert.Equal(["Night Uploads", "Somebody Else", "Another Band", "Martin Solveig"],
            ranked.Skip(1).Where(song => song.Artist != "Adele").Select(song => song.Artist));
    }

    [Fact]
    public void AgreementNeverOutranksABetterFit()
    {
        var ranked = Order("yellow river",
            new() { Songs = [Song("deezer", "Yellow", "Coldplay"), Song("deezer", "Yellow River", "Christie")] },
            new() { Songs = [Song("qobuz", "Yellow", "Coldplay")] },
            new() { Songs = [Song("tidal", "Yellow", "Coldplay")] });

        Assert.Equal("Yellow River", ranked[0].Title);
    }

    [Fact]
    public void OfTheLibrarysSongsThatFitEquallyWellTheOneTheListenerPlaysComesFirst()
    {
        var rows = new[]
        {
            (Name: "service", At: new SearchStanding(100, false, Votes: 0.2, Plays: 90)),
            (Name: "played once", At: new SearchStanding(100, true, Votes: 0.05, Plays: 1)),
            (Name: "services agree on", At: new SearchStanding(100, true, Votes: 0.1)),
            (Name: "played a lot", At: new SearchStanding(100, true, Plays: 40)),
            (Name: "played a lot, hardly fits", At: new SearchStanding(80, true, Plays: 400))
        };
        Assert.Equal(["played a lot", "services agree on", "played once", "service", "played a lot, hardly fits"],
            SearchResultOrder.Arrange(rows, row => row.At).Select(row => row.Name));
    }

    [Fact]
    public void WhatMostServicesPutAtTheTopCountsForOneStepOfFit()
    {
        var votes = new SearchVotes();
        votes.Add("deezer", ["wanted", "b", "c", "low"]);
        votes.Add("qobuz", ["b", "wanted", "d", "low"]);
        votes.Add("tidal", ["x", "y", "z", "wanted"]);
        votes.Add("soundcloud", []);
        Assert.True(votes.Agreed("wanted"));
        // Listed by every service that has it, but at the top of none.
        Assert.False(votes.Agreed("low"));
        Assert.False(votes.Agreed("x"));
        Assert.False(votes.Agreed(null));
        // The two sources of one service start with it once.
        votes.Add("deezer", ["wanted"]);
        Assert.Equal((1, 1, 0, 0), (votes.Starts("wanted"), votes.Starts("b"), votes.Starts("low"), votes.Starts(null)));

        var rows = new[]
        {
            (Name: "called exactly that", At: new SearchStanding(100, false)),
            (Name: "agreed, says more", At: new SearchStanding(95, false, Votes: 0.1, Agreed: true)),
            (Name: "agreed, hardly fits", At: new SearchStanding(90, false, Votes: 0.1, Agreed: true))
        };
        Assert.Equal(["agreed, says more", "called exactly that", "agreed, hardly fits"],
            SearchResultOrder.Arrange(rows, row => row.At).Select(row => row.Name));
    }

    [Fact]
    public void ASongCalledJustWhatWasTypedGoesFirstWhenTheServicesAgreeOnIt()
    {
        static SearchResult Answer(string service, params (string Title, string Artist)[] songs) =>
            new() { Songs = [.. songs.Select(song => Song(service, song.Title, song.Artist, 240))] };
        (string, string) band = ("City Dreams", "The Midnight"), wanted = ("Midnight City", "M83");

        Assert.Equal("M83", Order("midnight city", Answer("deezer", wanted, band), Answer("qobuz", band, wanted), Answer("tidal", wanted, band))[0].Artist);
        // One service alone may have put it there for any reason.
        Assert.Equal("The Midnight", Order("midnight city", Answer("deezer", wanted, band), Answer("qobuz", band), Answer("tidal", band))[0].Artist);
    }

    [Fact]
    public void AgreementNeverPutsAServicesSongBeforeTheListenersOwnThatFitsAsWell()
    {
        var own = (Name: "own", At: new SearchStanding(95, true));
        var agreed = (Name: "agreed", At: new SearchStanding(95, false, Votes: 0.1, Agreed: true));
        var exact = (Name: "called exactly that", At: new SearchStanding(100, false));
        var poor = (Name: "own, hardly fits", At: new SearchStanding(80, true));

        Assert.Equal(["own", "agreed", "own, hardly fits"], SearchResultOrder.Arrange([poor, agreed, own], row => row.At).Select(row => row.Name));
        Assert.Equal(["own", "agreed", "called exactly that", "own, hardly fits"],
            SearchResultOrder.Arrange([exact, poor, agreed, own], row => row.At).Select(row => row.Name));
    }

    [Fact]
    public void AnAlbumMostServicesStartWithIsMeantRatherThanTheBandOfThatName()
    {
        static Album Album(string service, string title, string artist) =>
            new() { Id = $"{service}-{title}-{artist}", Title = title, Artist = artist, ExternalProvider = service, ExternalId = title + artist };
        static SearchReading Read(params (string Service, Album[] Albums)[] answers)
        {
            var reader = new SearchReader("currents");
            foreach (var (service, albums) in answers) reader.Add(service, SearchListing.Of(new SearchResult { Albums = [.. albums] }));
            return reader.Read();
        }
        Album[] Band(string service) => [Album(service, "The Way It Ends", "Currents"), Album(service, "The Death We Seek", "Currents"), Album(service, "I Let the Devil In", "Currents")];
        var wanted = (string service) => Band(service).Prepend(Album(service, "Currents", "Tame Impala")).ToArray();

        var meant = Read(("deezer", wanted("deezer")), ("qobuz", wanted("qobuz")), ("tidal", Band("tidal")));
        Assert.Equal("currents", meant.Artist);
        Assert.True(meant.AlbumMeant);
        Assert.True(meant.Score(Album("deezer", "Currents", "Tame Impala")) >= meant.Score(Band("deezer")[0]));

        Assert.False(Read(("deezer", wanted("deezer")), ("qobuz", Band("qobuz")), ("tidal", Band("tidal"))).AlbumMeant);
    }

    [Fact]
    public void TwoSourcesOfOneServiceHaveOneVote()
    {
        var votes = new SearchVotes();
        votes.Add("deezer", ["a", "b"]);
        votes.Add("deezer", ["b"]);
        Assert.Equal(0, votes.For("b"));

        votes.Add("qobuz", ["b"]);
        Assert.True(votes.For("b") > 0);
        Assert.Equal(0, votes.For("a"));
        Assert.Equal(0, votes.For(null));
    }

    [Fact]
    public void AnotherAlbumsCopyOfAListedSongComesAfterTheOtherSongsThatFitAsWell()
    {
        var ranked = Order("halo",
            new SearchResult
            {
                Songs = [Song("deezer", "Halo", "Beyoncé", 261, "I Am… Sasha Fierce", "USSM10804556"), Song("deezer", "Halo", "Beyoncé", 262, "Halo", "USSM10804557"),
                    Song("deezer", "Halo", "Beyoncé", 224, "Live From Somewhere"), Song("deezer", "Halo", "Depeche Mode", 270, "Violator")]
            });

        // The one that is a different length is another recording and keeps its place.
        Assert.Equal(["I Am… Sasha Fierce", "Live From Somewhere", "Violator", "Halo"], ranked.OrderBy(song => song.Album == "Halo").Select(song => song.Album));
        Assert.Equal("Halo", ranked[^1].Album);
    }

    [Fact]
    public void AnUploadOfASongARegularServiceHasComesAfterTheRestOfTheAlbum()
    {
        const string query = "save rock and roll fall out boy";
        Song[] album =
        [
            Song("deezer", "Save Rock And Roll (feat. Elton John)", "Fall Out Boy", 281, "Save Rock And Roll", "USUM71302719"),
            Song("deezer", "The Phoenix", "Fall Out Boy", 245, "Save Rock And Roll", "USUM71302711"),
            Song("deezer", "Alone Together", "Fall Out Boy", 203, "Save Rock And Roll", "USUM71302713")
        ];
        Song[] uploads =
        [
            Song("soundcloud", "Save Rock And Roll (feat. Elton John)", "Fall Out Boy", 252),
            Song("soundcloud", "Save Rock And Roll (Live)", "Fall Out Boy", 260)
        ];
        string[] Titles(IEnumerable<Song> songs) => songs.Select(song => $"{song.ExternalProvider} {song.Title}").ToArray();

        var ranked = Titles(Order(query, new SearchResult { Songs = [.. uploads] }, new SearchResult { Songs = [.. album] }));
        Assert.Equal("deezer Save Rock And Roll (feat. Elton John)", ranked[0]);
        Assert.True(Array.IndexOf(ranked, "soundcloud Save Rock And Roll (feat. Elton John)") > Array.IndexOf(ranked, "deezer Alone Together"));

        var rows = MusicSearchService.RankTogether(query, new MusicSearchResult<object>([.. uploads.Concat(album).Select(song => new MusicSearchEntry<object> { Song = song })], [], []));
        Assert.Equal(ranked, Titles(rows.Select(entry => entry.Song!)));

        // The live take is no service's, and without the album the upload is the song.
        Assert.Equal(Titles(uploads), Titles(Order(query, new SearchResult { Songs = [.. uploads] })));
    }

    [Fact]
    public void LibrarySongsStayFirstAndAreNeverPushedBackAsRepeats()
    {
        var rows = new[]
        {
            (Name: "service", At: new SearchStanding(101, false, Votes: 0.1, Song: "halo", Seconds: 261)),
            (Name: "library single", At: new SearchStanding(100, true, Place: (-1, 1), Song: "halo", Seconds: 261)),
            (Name: "library album", At: new SearchStanding(100, true, Place: (-1, 0), Song: "halo", Seconds: 261)),
            (Name: "other", At: new SearchStanding(100, false, Song: "halo by others", Seconds: 180))
        };

        Assert.Equal(["library album", "library single", "other", "service"], SearchResultOrder.Arrange(rows, row => row.At).Select(row => row.Name));
    }
}
