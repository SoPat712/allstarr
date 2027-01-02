using allstarr.Services.Common;

namespace allstarr.Tests;

public sealed class SearchTopResultTests
{
    private static SearchTopCandidate Song(string title, string artist, int services = 1, string? album = null, bool own = false) =>
        new(SearchTopKind.Song, new(title, artist, album), own, services, Row: $"{title} - {artist}");

    private static SearchTopCandidate Album(string title, string artist, int services = 1, int? songs = null, bool own = false) =>
        new(SearchTopKind.Album, new(title, artist), own, services, songs, $"{title} - {artist}");

    private static SearchTopCandidate Artist(string name, int services = 1, bool own = false) =>
        new(SearchTopKind.Artist, new(name), own, services, Row: name);

    // Most services have it at the top of their answer, and so many of them start with it.
    private static SearchTopCandidate Agreed(SearchTopCandidate entry, int starts = 0) => entry with { Agreed = true, Starts = starts };

    private static string? Pick(string query, SearchTopCandidate? proposed, SearchTopCandidate[]? songs = null,
        SearchTopCandidate[]? albums = null, SearchTopCandidate[]? artists = null) =>
        SearchTopResult.Pick(query, proposed, songs ?? [], albums ?? [], artists ?? [])?.Row as string;

    [Fact]
    public void AnArtistOnlyCalledWhatWasTypedDoesNotLeadOverTheSongPeopleKnow()
    {
        var stranger = Artist("Hotel California");
        SearchTopCandidate[] songs =
        [
            Song("Hotel California - 2013 Remaster", "Eagles", 5, "Hotel California"),
            Song("Hotel California (Live)", "Eagles", 3),
            Song("Hotel California", "Gipsy Kings", 2),
            Song("New Kid in Town", "Eagles", 4),
        ];

        Assert.Equal("Hotel California - 2013 Remaster - Eagles", Pick("hotel california", stranger, songs, artists: [stranger]));
    }

    [Fact]
    public void AnArtistLeadsWhenMostOfTheSongsFoundAreTheirs()
    {
        var queen = Artist("Queen", 5);
        SearchTopCandidate[] songs =
        [
            Song("Bohemian Rhapsody", "Queen", 5), Song("Don't Stop Me Now", "Queen", 5), Song("Under Pressure", "Queen, David Bowie", 4),
            Song("Queen", "Perfume Genius", 3),
        ];

        Assert.Equal("Queen", Pick("queen", queen, songs, artists: [queen, Artist("Queen Latifah", 4)]));
    }

    [Fact]
    public void TheListenersOwnArtistNeedsNoProofAndTheirOwnSongComesBeforeAStrangersName()
    {
        var own = Artist("Ivy", own: true);
        Assert.Equal("Ivy", Pick("ivy", Artist("Ivy", 3), [Song("ivy", "Taylor Swift", 4)], artists: [Artist("Ivy", 3), own]));

        var library = Song("ivy", "Taylor Swift", 4, own: true);
        Assert.Equal("ivy - Taylor Swift", Pick("ivy", Artist("Ivy", 3), [Song("Ivy", "Frank Ocean", 5), library], artists: [Artist("Ivy", 3)]));
    }

    [Fact]
    public void AnAlbumNamedAfterItsBandMeansTheBand()
    {
        SearchTopCandidate[] songs = [Song("Blur", "Britney Spears", 3), Song("Blur", "Imagine Dragons", 3), Song("Song 2", "Blur", 3)];
        Assert.Equal("Blur", Pick("blur", null, songs, [Album("Blur", "Blur", 3, 14)], [Artist("Blur", 7)]));
        // Without the band in the answer its album stands, and an album by somebody else says nothing about a band.
        Assert.Equal("Blur - Blur", Pick("blur", null, [Song("Song 2", "Blur", 3)], [Album("Blur", "Blur", 3, 14)]));
    }

    [Fact]
    public void TheListenersOwnAlbumComesBeforeAStrangersSongOfThatTitle() =>
        Assert.Equal("25 - Adele", Pick("adele 25", null, [Song("25.", "nino. adele.")], [Album("25", "Adele", 1, 11, own: true)], [Artist("Adele", 5)]));

    [Fact]
    public void AnArtistWhoseNameIsOnlyTheStartOfWhatWasTypedDoesNotLead()
    {
        var fragment = Artist("Blind");
        SearchTopCandidate[] songs =
        [
            Song("Blinding Lights (Remix)", "The Weeknd, ROSALÍA", 4, "Blinding Lights (Remix)"),
            Song("Blinding Lights", "The Weeknd", 5, "After Hours"),
        ];

        Assert.Equal("Blinding Lights (Remix) - The Weeknd, ROSALÍA", Pick("blinding lights remix", fragment, songs, artists: [fragment]));
    }

    [Fact]
    public void ATitleTypedWithAGuestFindsTheSongOnMostServicesNotAnImitation()
    {
        SearchTopCandidate[] songs =
        [
            Song("Fortnight (Piano Rendition of Taylor Swift, Post Malone)", "The Lullabeats"),
            Song("Fortnight (feat. Post Malone) [Karaoke Version]", "Sing Along Band", 7),
            Song("Fortnight (Feat. Post Malone) (MR) (-1키)", "Backing Tracks", 6),
            Song("Fortnight (feat. Post Malone)", "Taylor Swift", 5, "THE TORTURED POETS DEPARTMENT"),
            Song("Fortnight (feat. Post Malone) [Live]", "Taylor Swift", 5),
        ];

        Assert.Equal("Fortnight (feat. Post Malone) - Taylor Swift", Pick("fortnight post malone", songs[0], songs));
    }

    [Fact]
    public void WhatTheServicesAgreeOnLeadsWhenNothingHasEveryTypedWord()
    {
        var song = Song("good 4 u", "Olivia Rodrigo", 5);
        var agreed = Agreed(song);
        Assert.Equal("good 4 u - Olivia Rodrigo", Pick("good for u olivia", agreed, [agreed]));
        Assert.Null(Pick("good for u olivia", song, [song]));
    }

    [Fact]
    public void ATitleTypedWithItsArtistMayLeaveOutTheArticle()
    {
        var upload = Song("Christina Perri - A Thousand Years (ost)", "Perri Fans");
        Assert.Equal("A Thousand Years - Christina Perri",
            Pick("thousand years christina perri", upload, [upload, Song("A Thousand Years", "Christina Perri", 4)]));
    }

    [Fact]
    public void ATitleTypedWithItsArtistTakesTheListenersOwnCopy()
    {
        SearchTopCandidate[] songs =
        [
            Song("Espresso", "Sabrina Carpenter", 5, "Short n' Sweet"),
            Song("Espresso", "Sabrina Carpenter", 1, "Short n' Sweet", own: true),
        ];

        Assert.Same(songs[1], SearchTopResult.Pick("espresso sabrina carpenter", songs[0], songs, [], []));
    }

    [Fact]
    public void AWholeAlbumPeopleKnowLeadsOverAStrangersSongOfItsTitle()
    {
        var rumours = Album("Rumours", "Fleetwood Mac", 5, 11);
        SearchTopCandidate[] songs = [Song("Rumours", "Gwen Bunn"), Song("Dreams", "Fleetwood Mac", 5, "Rumours")];
        SearchTopCandidate[] albums = [Album("Rumours", "Gwen Bunn", 1, 1), rumours];

        Assert.Equal("Rumours - Fleetwood Mac", Pick("rumours", Artist("Rumours"), songs, albums, [Artist("Rumours")]));
    }

    [Fact]
    public void WhatTheServicesAgreeOnLeadsOverWhatIsOnlyCalledSo()
    {
        static SearchTopCandidate Of(SearchTopKind kind, string title, string? artist, int services, bool agreed = false, int? songs = null) =>
            new(kind, new(title, artist), false, services, songs, Agreed: agreed);
        var (stranger, album) = (Of(SearchTopKind.Song, "Midnights", "Sparta", 5), Of(SearchTopKind.Album, "Midnights", "Taylor Swift", 3, agreed: true, songs: 13));
        Assert.Same(album, SearchTopResult.Pick("midnights", stranger, [stranger], [Of(SearchTopKind.Album, "Midnights", "Somebody", 6, songs: 10), album], []));

        var (song, record) = (Of(SearchTopKind.Song, "Africa", "Toto", 4, agreed: true), Of(SearchTopKind.Album, "Africa", "Amanaz", 6, songs: 12));
        Assert.Same(song, SearchTopResult.Pick("africa", record, [song], [record, Of(SearchTopKind.Album, "Sunrise", "Amanaz", 2)], []));

        // An artist with a page of songs is still not what "windowlicker" means, and the one whose songs the services answer with is.
        var (namesake, wanted) = (Of(SearchTopKind.Artist, "Windowlicker", null, 9), Of(SearchTopKind.Song, "Windowlicker", "Aphex Twin", 3, agreed: true));
        Assert.Same(wanted, SearchTopResult.Pick("windowlicker", namesake,
            [wanted, .. Enumerable.Range(1, 5).Select(number => Of(SearchTopKind.Song, "Song " + number, "Windowlicker", 3))], [], [namesake]));
        var band = Of(SearchTopKind.Artist, "Harry Styles", null, 5, agreed: true);
        Assert.Same(band, SearchTopResult.Pick("harry sty", null, [], [], [Of(SearchTopKind.Artist, "Harry Sty", null, 1), band]));

        // The edition typed in full, though a cover that says more is on more services; and a title written with signs.
        var (edition, cover) = (Of(SearchTopKind.Album, "Midnights (3am Edition)", "Taylor Swift", 3, agreed: true, songs: 20),
            Of(SearchTopKind.Album, "midnights (3am edition), but synthwave", "Somebody", 5, agreed: true, songs: 20));
        Assert.Same(edition, SearchTopResult.Pick("midnights 3am edition", cover, [], [edition, cover], []));
        var (city, whole) = (Of(SearchTopKind.Song, "m.A.A.d city (feat. MC Eiht)", "Kendrick Lamar", 3),
            Of(SearchTopKind.Album, "good kid, m.A.A.d city", "Kendrick Lamar", 5, agreed: true, songs: 12));
        Assert.Same(whole, SearchTopResult.Pick("good kid maad city", city, [city], [whole], []));

        // "album" says which of the two is meant.
        var (magic, record24) = (Of(SearchTopKind.Song, "24K Magic", "Bruno Mars", 3, agreed: true), Of(SearchTopKind.Album, "24K Magic", "Bruno Mars", 5, agreed: true, songs: 9));
        Assert.Same(record24, SearchTopResult.Pick("24k magic album", magic, [magic], [record24], []));

        // The guest's version every service has, though somebody's upload is called exactly what was typed.
        var (known, upload) = (Of(SearchTopKind.Song, "Girl, so confusing featuring lorde", "Charli xcx & Lorde", 4, agreed: true),
            Of(SearchTopKind.Song, "girl, so confusing [featuring lorde]", "Night Uploads", 5));
        Assert.Same(known, SearchTopResult.Pick("girl so confusing lorde", upload, [upload, known], [], []));
    }

    [Fact]
    public void WhatTheServicesStartWithLeadsOverWhatIsOnlyNearTheTop()
    {
        Assert.Equal("Discovery - Daft Punk", Pick("discovery", null,
            [Agreed(Song("DISCOVERY", "Tony Ann", 3)), Song("Discovery", "AK", 4)],
            [Agreed(Album("Discovery", "Electric Light Orchestra", 4, 9)), Agreed(Album("Discovery", "Daft Punk", 4, 14), 4)], [Artist("Discovery", 5)]));
        Assert.Equal("The Dark Side of the Moon - Pink Floyd", Pick("the dark side of the moon", null,
            [Agreed(Song("Dark Side of the Moon", "suisside", 4))], [Agreed(Album("The Dark Side of the Moon", "Pink Floyd", 5, 10), 5)]));
        Assert.Equal("Parachutes - Coldplay", Pick("parachutes", null, [Song("Parachutes", "Pearl Jam", 5), Song("Parachutes", "Balance and Composure", 5)],
            [Agreed(Album("parachutes", "Frank Iero", 7, 12)), Album("Parachutes", "Field Guide", 7, 10), Agreed(Album("Parachutes", "Coldplay", 6, 10), 4)]));
        // Its title song is there too, as sure as the album, and 46 seconds long.
        var album = Agreed(Album("Parachutes", "Coldplay", 4, 10), 4);
        Assert.Equal("Parachutes - Coldplay", Pick("parachutes", null, [Agreed(Song("Parachutes", "Coldplay", 5), 4) with { Seconds = 46, Row = "the interlude" }], [album]));
        Assert.Equal("the song", Pick("parachutes", null, [Agreed(Song("Parachutes", "Coldplay", 5), 4) with { Seconds = 246, Row = "the song" }], [album]));
        Assert.Equal("A Night At The Opera - Queen", Pick("a night at the opera", null, [Agreed(Song("A Night at the Opera", "Royal Philharmonic Orchestra", 6))],
            [Agreed(Album("A Night At The Opera", "Queen", 4, 12), 4), Agreed(Album("A Night at the Opera (Remastered 2017)", "Blind Guardian", 4, 10))]));
        Assert.Equal("Trilogy - The Weeknd", Pick("trilogy", null, [Agreed(Song("Trilogy", "Emerson, Lake & Palmer", 5), 1)],
            [Agreed(Album("Trilogy", "Emerson, Lake & Palmer", 5, 9), 1), Agreed(Album("Trilogy", "The Weeknd", 5, 30), 4)]));
        Assert.Equal("Rumours - Fleetwood Mac", Pick("rumours", null, [Agreed(Song("Rumours", "Chinna, Manni Sandhu", 5), 2)],
            [Agreed(Album("Rumours", "Fleetwood Mac", 4, 11), 4)], [Artist("Rumours", 5)]));
        // Of two songs too, though it is the one that fewer services have.
        Assert.Equal("Hurt - Johnny Cash", Pick("hurt", null, [Song("Hurt", "NewJeans", 7) with { Starts = 2 }, Song("Hurt", "Johnny Cash", 6) with { Starts = 4 }]));
    }

    [Fact]
    public void ASongTheServicesAgreeOnStaysBeforeAnAlbumOfItsNameThatIsNoSurer()
    {
        // The film's soundtrack is by the same band as its title song.
        Assert.Equal("Bohemian Rhapsody - Queen", Pick("bohemian rhapsody", null, [Agreed(Song("Bohemian Rhapsody", "Queen", 6), 2)],
            [Agreed(Album("Bohemian Rhapsody (The Original Soundtrack)", "Queen", 5, 22), 4)]));
        // As many services start with one as with the other.
        Assert.Equal("Issues - Julia Michaels", Pick("issues", null, [Agreed(Song("Issues", "Julia Michaels", 6), 4), Song("Trash", "Korn", 2)],
            [Agreed(Album("Issues", "Korn", 4, 16), 4)]));
    }

    [Fact]
    public void ATitleThatNeedsItsVersionNoteToReadAsTypedIsATitleAndMore()
    {
        // The composer, though many have recorded a "Clair de lune (Debussy)" and an album is called that.
        var recorded = Enumerable.Range(1, 12).Select(number => Song("Clair de lune (Debussy)", "Pianist " + number)).ToArray();
        Assert.Equal("Clair De Lune - Debussy", Pick("clair de lune debussy", null, [Song("Clair De Lune", "Debussy", 2), .. recorded],
            [Album("Clair de lune (Debussy)", "Alexandre Tharaud", 4, 1)], [Artist("Clair de lune (moonlight) Debussy", 5)]));
        // The film's own song says "From", and covers have only the film in their note.
        Assert.Equal("Let It Go (From \"Frozen\"/Soundtrack Version) - Idina Menzel", Pick("let it go frozen", null,
            [Agreed(Song("Let It Go (From \"Frozen\"/Soundtrack Version)", "Idina Menzel", 5), 3), Song("Let It Go (Frozen)", "Music Falcon", 2), Song("let it go frozen", "Aiden Yoo", 2)],
            [Album("Let It Go (Frozen)", "Fly By Nightcore", 6, 1)]));
        // A remix has every typed word too, and one nobody typed.
        var remix = Agreed(Song("Love Story (Taylor's Version) (Elvira Remix)", "Taylor Swift", 5));
        Assert.Equal("Love Story (Taylor’s Version) - Taylor Swift", Pick("love story taylors version", remix,
            [remix, Agreed(Song("Love Story (Taylor’s Version)", "Taylor Swift", 5), 5), Song("Love Story (Taylor's Version)", "Tanner Patrick", 2)]));
    }

    [Fact]
    public void AVersionIsByTheArtistWhoseSongItIs()
    {
        // Covers of it start the answer of several services.
        SearchTopCandidate[] songs =
        [
            Agreed(Song("Bad Habits (Acoustic)", "Nerv", 4), 3), Agreed(Song("Bad Habits (Acoustic Version)", "Ed Sheeran", 5)),
            Song("Bad Habits (Acoustic)", "Matt Johnson & Tiffany Alvord", 4), Song("Bad Habits", "Acoustic Guitar Revival"), Song("Bad Habits", "Ed Sheeran", 5),
        ];
        Assert.Equal("Bad Habits (Acoustic Version) - Ed Sheeran", Pick("bad habits acoustic", songs[0], songs));

        // Nor is the typed version the name of who plays it.
        Assert.Equal("Thriller (Instrumental) - Michael Jackson", Pick("thriller instrumental", null,
            [Song("Thriller (Instrumental)", "Estro Kara", 5) with { Starts = 2 }, Song("Thriller (Instrumental)", "Michael Jackson"), Song("Thriller", "Michael Jackson", 4)],
            [Album("Thriller (Instrumental)", "Dance Instrumental Beat", 5, 15)]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PartOfAnAlbumsNameTypedWithItsArtistIsTheAlbum(bool agreed)
    {
        // Everything on the album carries the typed words too, and so does somebody's upload named after the artist.
        var album = Album("Racine Carrée (Standard US Version)", "Stromae", 6, 13);
        var song = Song("Formidable", "Stromae", 2, "Racine carrée");
        SearchTopCandidate[] songs = [agreed ? Agreed(song, 2) : song, Song("Papaoutai", "Stromae", 2, "Racine carrée"),
            Song("Stromae - Racine Carrée Live (Full Concert) 2", "Somebody")];

        Assert.Equal(album.Row, Pick("stromae racine", album, songs, [album], [Artist("Stromae", 5)]));
        // Without the album in the answer, a song on it is the best there is.
        Assert.Equal(song.Row, Pick("stromae racine", song, songs, [], [Artist("Stromae", 5)]));
        // A dash before a version is still a version.
        Assert.Equal("Thriller - Live - Michael Jackson", Pick("thriller live", null,
            [Song("Thriller - Live", "Michael Jackson", 3), Song("Thriller", "Michael Jackson", 5), Song("Night Drive", "Thriller")]));
    }

    [Fact]
    public void ACoverOneServiceListsWithoutItsNoteIsNotTheOriginal()
    {
        var original = Agreed(Song("All Too Well (10 Minute Version) [Taylor's Version] [From The Vault]", "Taylor Swift", 3) with { Seconds = 613 }, 1);
        var cover = Song("All Too Well (10 Minute Version - Unplugged)", "Two Strings", 3) with { Seconds = 613 };
        var bare = Song("All Too Well", "Two Strings") with { Seconds = 612 };

        Assert.Equal(original.Row, Pick("all too well 10 minute version", original, [original, bare, cover]));
        // At its own length it is the song, and the version belongs to whoever sings it.
        Assert.Equal(cover.Row, Pick("all too well 10 minute version", original, [original, bare with { Seconds = 329, Services = 4 }, cover]));
    }

    [Fact]
    public void AGuestNamedOnAnotherCopyOfTheSongCounts()
    {
        var upload = Song("Monster (ft. Nicki Minaj, Jay-Z, Rick Ross, Bon Iver)", "MIXTAPES");
        var song = Agreed(Song("Monster (Album Version (Edited))", "Kanye West, Jay-Z, Rick Ross", 6), 6);
        Assert.Equal("Monster (Album Version (Edited)) - Kanye West, Jay-Z, Rick Ross",
            Pick("monster nicki minaj", upload, [upload, song, Song("Monster (feat. JAŸ-Z, Rick Ross, Nicki Minaj & Bon Iver)", "Kanye West")]));
        // The same when the copy is joined in the one result.
        Assert.Equal("Monster (Album Version (Edited)) - Kanye West, Jay-Z, Rick Ross", Pick("monster nicki minaj", upload,
            [upload, song with { OtherNames = [new("Monster (feat. JAŸ-Z, Rick Ross, Nicki Minaj & Bon Iver)", "Kanye West")] }]));
    }

    [Fact]
    public void AnAlbumTheListenerHasOneSongOfIsStillAWholeAlbum() =>
        Assert.Equal("25 - Adele", Pick("adele 25", null, [Song("25.", "nino. adele."), Song("Hello", "Adele", 5, "25")],
            [Agreed(Album("25", "Adele", 1, 1, own: true), 4), Agreed(Album("25", "Adele", 5, 11), 4)], [Artist("Adele", 5)]));

    [Fact]
    public void ABandIsKnownByTheNameMostServicesHaveAndByAnAlbumCalledAfterIt()
    {
        // Both names read the same, and the services' answers are full of the band's songs.
        Assert.Equal("Genesis", Pick("genesis", null, [Song("Land of Confusion", "Genesis", 4)], [Album("Genesis", "Genesis", 6, 10)],
            [Agreed(Artist("Genes!s", 3)), Agreed(Artist("Genesis", 8))]));
        Assert.Equal("Daryl Hall & John Oates", Pick("hall and oates", null, [Song("Out of Touch", "Hall & Oates", 2)],
            [Agreed(Album("Hall and Oates", "Daryl Hall & John Oates", 5, 15))], [Artist("Hall And Oates", 4), Artist("Daryl Hall & John Oates", 7)]));
    }

    [Fact]
    public void APlaylistIsNotMeantByOneWordInItsName()
    {
        var playlist = new SearchTopCandidate(SearchTopKind.Playlist, new("Deezer Top Asian Music"), false, 1, Row: "Deezer Top Asian Music");
        Assert.Null(Pick("asia", playlist));
        Assert.Equal("Deezer Top Asian Music", Pick("top asian music", playlist));
    }

    [Fact]
    public void AMisspelledArtistIsTheOneWhoseSongsWereFound()
    {
        var meant = Artist("Olivia Rodrigo", 5);
        SearchTopCandidate[] songs =
        [
            Song("drivers license", "Olivia Rodrigo", 5), Song("good 4 u", "Olivia Rodrigo", 5), Song("vampire", "Olivia Rodrigo", 5),
        ];

        Assert.Equal("Olivia Rodrigo", Pick("olivia rodrgio", Artist("Olivia Rodrgo"), songs, artists: [Artist("Olivia Rodrgo"), meant]));
    }

    [Theory]
    [InlineData("qwzxkjv plmokn")]
    [InlineData("zzxq")]
    public void LettersThatAreInNoNameHaveNoTopResult(string query) =>
        Assert.Null(Pick(query, Song("Q-Dogz", "Key Glock"), [Song("Q-Dogz", "Key Glock"), Song("Zzz", "Qveen Herby")]));

    [Fact]
    public void APastedLinkKeepsWhatItNames()
    {
        var named = Song("Dreams", "Fleetwood Mac");
        Assert.Same(named, SearchTopResult.Pick("https://music.example.com/track/42", named, [Song("Track", "Example")], [], []));
    }

    [Theory]
    [InlineData("P!nk", "pink")]
    [InlineData("A$AP Rocky", "asap rocky")]
    [InlineData("Beyoncé", "beyonce")]
    [InlineData("Don’t Stop Believin'", "dont stop believin")]
    [InlineData("AC/DC", "ac dc")]
    [InlineData("夜に駆ける", "夜に駆ける")]
    public void WordsReadSignsAndAccentsAsTheyAreTyped(string text, string words) =>
        Assert.Equal(words, string.Join(' ', SearchTopResult.Words(text)));

    [Fact]
    public void ATitlePrintedWithStarsReadsAsItWasTyped() =>
        Assert.Equal("norman fucking rockwell", new SearchTopName("Norman F*****g Rockwell!", "Lana Del Rey", typed: "norman fucking rockwell").Title);

    [Fact]
    public void AVersionNoteIsReadApartFromTheTitle()
    {
        var name = new SearchTopName("Smooth Criminal - 2012 Remaster", "Michael Jackson");
        Assert.Equal(("smooth criminal 2012 remaster", "smooth criminal", true), (name.Title, name.BaseTitle, name.IsPlainVersion));
        Assert.Empty(name.VersionWords);

        var live = new SearchTopName("Under Pressure (Live at Wembley) [feat. David Bowie]", "Queen");
        Assert.False(live.IsPlainVersion);
        Assert.Equal(["david", "bowie"], live.Guests);
        Assert.True(new SearchTopName("Umbrella (In the Style of Rihanna)", "Karaoke Stars").IsImitation);
    }
}
