using allstarr.Models.Domain;
using allstarr.Services.Common;

namespace allstarr.Tests;

public sealed class SearchRelevanceRankerTests
{
    [Theory]
    [InlineData("blinding lights remix", "Blind")]
    [InlineData("kesha tik tok", "Kesh")]
    [InlineData("arctic monkees", "Monk")]
    [InlineData("adele helo", "Adele H")]
    [InlineData("starboy the weeknd", "Starboy T")]
    public void AnArtistWhoseNameStopsInsideATypedWordIsNotWhatWasTyped(string query, string name) =>
        Assert.True(SearchRelevanceRanker.ScoreArtist(query, name) < 60, $"{name}: {SearchRelevanceRanker.ScoreArtist(query, name)}");

    [Theory]
    [InlineData("blind", "Blind Melon")]
    [InlineData("kesh", "Kesha")]
    [InlineData("the week", "The Weeknd")]
    public void AnArtistWhoseNameIsStillBeingTypedStaysAFit(string query, string name) =>
        Assert.True(SearchRelevanceRanker.ScoreArtist(query, name) >= 90, $"{name}: {SearchRelevanceRanker.ScoreArtist(query, name)}");

    [Theory]
    [InlineData("Get Lucky", "Get Lucky", "Daft Punk", 100)]
    [InlineData("Get Lucky Daft Punk", "Get Lucky", "Daft Punk", 130)]
    [InlineData("Daft Punk Get Lucky", "Get Lucky", "Daft Punk", 130)]
    [InlineData("Live Forever", "Live Forever", null, 100)]
    public void CancellableScoringKeepsOrdinaryFixtureScores(string query, string title, string? artist, double expected)
    {
        using var stop = new CancellationTokenSource();
        Assert.Equal(expected, SearchRelevanceRanker.Score(query, title, artist, cancellationToken: stop.Token));
        Assert.Equal(expected, SearchRelevanceRanker.ScoreSong(query, title, artist, durationSeconds: 240, cancellationToken: stop.Token));
        Assert.Equal(expected, SearchRelevanceRanker.ScoreSong(query,
            new allstarr.Models.Domain.Song { Title = title, Artist = artist ?? "", Duration = 240 }, cancellationToken: stop.Token));
        Assert.Equal(expected, SearchRelevanceRanker.ScoreAlbum(query,
            new allstarr.Models.Domain.Album { Title = title, Artist = artist ?? "" }, cancellationToken: stop.Token));
    }

    [Theory]
    [InlineData("pink so what", "So What", "P!nk")]
    [InlineData("p!nk so what", "So What", "P!nk")]
    [InlineData("hey say jump come on a my house", "Come On A My House", "Hey! Say! JUMP")]
    [InlineData("heysayjump come on a my house", "Come On A My House", "Hey!Say!JUMP")]
    [InlineData("bullshit artist name", "Bullsh!t", "Artist Name")]
    public void ANameWrittenWithSignsIsFoundTheWayItIsTyped(string query, string title, string artist) =>
        Assert.Equal(130, SearchRelevanceRanker.Score(query, title, artist));

    [Theory]
    [InlineData("norman fucking rockwell", "Norman F*****g Rockwell!", 100)]
    [InlineData("norman fucking rockwell artist name", "Norman F*****g Rockwell!", 130)]
    [InlineData("fuckin problems artist name", "F**kin' Problems", 130)]
    [InlineData("fuck love artist name", "F*CK LOVE", 130)]
    [InlineData("life's a bitch artist name", "Life's a B****", 130)]
    public void AWordPrintedWithStarsIsFoundTheWayItIsTyped(string query, string title, double expected)
    {
        Assert.Equal(expected, SearchRelevanceRanker.Score(query, title, "Artist Name"));
        Assert.True(SearchRelevanceRanker.Fits(query, title, "Artist Name"));
    }

    [Theory]
    [InlineData("norman walking rockwell", "Norman F*****g Rockwell", "Norman F*****g Rockwell")] // another word
    [InlineData("fucker", "F**k You", "F**k You")] // another length
    [InlineData("airs", "AIR*", "AIR*")] // a footnote
    [InlineData("flawless", "***Flawless", "***Flawless")]
    [InlineData("fuck you", "F**K You", "fuck You")]
    public void AStarredWordIsReadOnlyAsTheTypedWordItStandsFor(string typed, string text, string expected) =>
        Assert.Equal(expected, FuzzyMatcher.StarsAsTyped(text, typed));

    [Fact]
    public void AnArtistWrittenWithASignIsTheOneWhoseNameWasTyped()
    {
        string[] services = ["deezer", "qobuz"];
        SearchRelevanceRanker.FoundName[] songs = [new("So What", "P!nk", null, services), new("Try", "P!nk", null, services),
            new("Raise Your Glass", "P!nk", null, services), new("Pink", "Aerosmith", null, services)];
        var named = SearchRelevanceRanker.NamedArtist("pink", songs);
        Assert.Equal("pink", named);
        Assert.Equal(90, SearchRelevanceRanker.ForNamedArtist(90, named, "P!nk", null));
        Assert.Equal(70, SearchRelevanceRanker.ForNamedArtist(90, named, "Somebody", null));
        Assert.True(SearchRelevanceRanker.ScoreArtist("pink", "P!nk") >= 100);
    }

    [Fact]
    public void SearchEditDistanceUsesOnlyTheNormalizedPrefixAndGeneralMatchingKeepsTheFullText()
    {
        var query = new string('a', 100) + new string('x', 100);
        var title = new string('a', 100) + new string('y', 100);
        Assert.Equal(37, FuzzyMatcher.CalculateSimilarityAggressive(query, title));
        Assert.Equal(75, FuzzyMatcher.CalculateSearchSimilarityAggressive(query, title));
        Assert.Equal(75, SearchRelevanceRanker.Score(query, title));
        Assert.Equal(95, SearchRelevanceRanker.Score("needle", new string('z', 4000) + " needle"));
    }

    [Fact]
    public void CancelledScoringStopsBeforeInspectingLongMetadata()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        var title = new string('x', 100_000);
        Assert.Throws<OperationCanceledException>(() => SearchRelevanceRanker.Score("query", title, cancellationToken: stop.Token));
        Assert.Throws<OperationCanceledException>(() => SearchRelevanceRanker.ScoreSong("query", title, "artist", cancellationToken: stop.Token));
        Assert.Throws<OperationCanceledException>(() => SearchRelevanceRanker.ScoreSong("query",
            new allstarr.Models.Domain.Song { Title = title, Isrc = title }, cancellationToken: stop.Token));
        Assert.Throws<OperationCanceledException>(() => SearchRelevanceRanker.ScoreAlbum("query",
            new allstarr.Models.Domain.Album { Title = title }, cancellationToken: stop.Token));
        Assert.Throws<OperationCanceledException>(() => FuzzyMatcher.CalculateSearchSimilarityAggressive("query", title, stop.Token));
    }

    [Theory]
    [InlineData("Get Lucky Daft Punk")]
    [InlineData("Daft Punk Get Lucky")]
    [InlineData("Get Lucky")]
    public void GenuineAlternateTitleImprovesFitWithoutReplacingTheDisplayedTitle(string query)
    {
        var song = System.Text.Json.JsonSerializer.Deserialize<allstarr.Models.Domain.Song>("""
            {"Title":"Renamed","Artist":"Daft Punk","Duration":156,"AlternateTitles":["Get Lucky"]}
            """)!;

        Assert.Equal(SearchRelevanceRanker.ScoreSong(query, "Get Lucky", "Daft Punk", durationSeconds: 156),
            SearchRelevanceRanker.ScoreSong(query, song));
        Assert.Equal("Renamed", song.Title);
        Assert.True(SearchRelevanceRanker.ScoreSong(query, song) >
            SearchRelevanceRanker.ScoreSong(query, song.Title, song.Artist, durationSeconds: song.Duration));
    }

    [Theory]
    [InlineData("Live", null)]
    [InlineData("Other Artist Remix", null)]
    [InlineData("Music Box Version", null)]
    [InlineData("Instrumental", null)]
    [InlineData("Mixed", null)]
    [InlineData("", "Continuous Mix")]
    public void AlternateTitleRetainsTheRealRecordingPenalties(string label, string? album)
    {
        var title = label.Length == 0 ? "Renamed" : $"Renamed ({label})";
        var song = System.Text.Json.JsonSerializer.Deserialize<allstarr.Models.Domain.Song>(
            System.Text.Json.JsonSerializer.Serialize(new
            {
                Title = title,
                Artist = "Daft Punk",
                Album = album,
                Duration = 240,
                AlternateTitles = new[] { "Get Lucky" }
            }))!;
        var expectedTitle = label.Length == 0 ? "Get Lucky" : $"Get Lucky ({label})";
        var expected = SearchRelevanceRanker.ScoreSong("Get Lucky Daft Punk", expectedTitle, "Daft Punk", album,
            durationSeconds: 240);

        Assert.Equal(expected, SearchRelevanceRanker.ScoreSong("Get Lucky Daft Punk", song));
        Assert.True(expected < SearchRelevanceRanker.ScoreSong("Get Lucky Daft Punk", "Get Lucky", "Daft Punk",
            durationSeconds: 240));
    }

    [Theory]
    [InlineData(15, false, false)]
    [InlineData(null, true, false)]
    [InlineData(240, false, true)]
    public void AlternateTitleRetainsActualDurationAndRecordingEvidence(int? duration, bool knownDuration, bool proven)
    {
        var song = new allstarr.Models.Domain.Song
        {
            Title = "Renamed",
            Artist = "Daft Punk",
            Duration = duration,
            AlternateTitles = ["Get Lucky"],
            Isrc = proven ? "USAA12345678" : null
        };
        Assert.Equal(SearchRelevanceRanker.ScoreSong("Get Lucky Daft Punk", "Get Lucky", "Daft Punk",
                durationSeconds: duration, provenRecording: proven, hasKnownDurationVersion: knownDuration),
            SearchRelevanceRanker.ScoreSong("Get Lucky Daft Punk", song, knownDuration));
        Assert.Equal(SearchRelevanceRanker.RecordingTitle("Renamed", "Daft Punk"),
            SearchRelevanceRanker.RecordingTitle(song.Title, song.Artist));
    }

    [Fact]
    public void MissingInvalidExcessAndLocalAlternateTitlesDoNotAffectRelevance()
    {
        var song = new allstarr.Models.Domain.Song { Title = "Renamed", Artist = "Daft Punk", Duration = 240 };
        var expected = SearchRelevanceRanker.ScoreSong("Get Lucky Daft Punk", song.Title, song.Artist, durationSeconds: 240);
        Assert.Equal(expected, SearchRelevanceRanker.ScoreSong("Get Lucky Daft Punk", song));
        song.AlternateTitles = null!;
        Assert.Equal(expected, SearchRelevanceRanker.ScoreSong("Get Lucky Daft Punk", song));
        song.AlternateTitles = ["", "Untrimmed ", "Control\u0001Alias", new string('a', 501), null!, "\n", "\t", "   ", "Get Lucky"];
        Assert.Equal(expected, SearchRelevanceRanker.ScoreSong("Get Lucky Daft Punk", song));
        song.AlternateTitles = ["Get Lucky"];
        song.IsLocal = true;
        Assert.Equal(expected, SearchRelevanceRanker.ScoreSong("Get Lucky Daft Punk", song));
    }

    [Fact]
    public void AnAliasDoesNotSupplyAnotherArtistsCreditsOrEraseRequestedVersionIntent()
    {
        var song = new allstarr.Models.Domain.Song
        {
            Title = "Renamed (Other Artist Remix)",
            Artist = "Someone Else",
            Duration = 240,
            AlternateTitles = ["Get Lucky Daft Punk"]
        };
        Assert.True(SearchRelevanceRanker.ScoreSong("Get Lucky Daft Punk", song) <
            SearchRelevanceRanker.ScoreSong("Get Lucky Daft Punk", "Get Lucky", "Daft Punk", durationSeconds: 240));
        song.Artist = "Daft Punk";
        song.AlternateTitles = ["Get Lucky"];
        var requested = SearchRelevanceRanker.ScoreSong("Get Lucky Daft Punk Other Artist Remix", song);
        song.Title = "Renamed";
        Assert.True(requested > SearchRelevanceRanker.ScoreSong("Get Lucky Daft Punk Other Artist Remix", song));
    }

    [Theory]
    [InlineData("Get Lucky (Daft Punk)", "Charlie Parra Del Riego")]
    [InlineData("Daft Punk - Get Lucky", "Various Artists")]
    [InlineData("Get Lucky - Daft Punk", "Teenage Kicks.")]
    [InlineData("Get Lucky", "Daft Punk Experience")]
    public void MainArtistMatchOutranksArtistTokensInTheTitleOrALongerArtistName(string title, string artist)
    {
        Assert.True(SearchRelevanceRanker.Score("Get Lucky Daft Punk", "Get Lucky", "Daft Punk") >
                    SearchRelevanceRanker.Score("Get Lucky Daft Punk", title, artist));
    }

    [Theory]
    [InlineData("Originally by Daft Punk")]
    [InlineData("Originally performed by Daft Punk")]
    [InlineData("In the style of Daft Punk")]
    [InlineData("Made famous by Daft Punk")]
    [InlineData("Lullaby Version")]
    [InlineData("Music Box Version")]
    [InlineData("Bossa Nova Version")]
    [InlineData("8-bit Version")]
    [InlineData("8-bit")]
    [InlineData("Piano Cover")]
    [InlineData("Fortnight (MR)")]
    [InlineData("Fortnight (-1키)")]
    [InlineData("Fortnight [+2 Key]")]
    [InlineData("Fortnight (여자키)")]
    [InlineData("Fortnight (Off Vocal)")]
    [InlineData("Fortnight (カラオケ)")]
    public void SharedClassifiersRecognizeDerivativeRecordings(string label)
    {
        Assert.True(FuzzyMatcher.HasCoverRecordingLabel(label) || FuzzyMatcher.BackingRecordingTags(label).Count > 0);
    }

    [Theory]
    [InlineData("Mr. Brightside")]
    [InlineData("Alive (Mr. Somebody Remix)")]
    [InlineData("Songs in the Key of Life (2 Key Tracks)")]
    [InlineData("Low Key (+1)")]
    public void WordsThatOnlyLookLikeAKaraokeMarkAreNone(string title) => Assert.Empty(FuzzyMatcher.BackingRecordingTags(title));

    [Fact]
    public void AKaraokeCopyRanksBelowTheSongTypedWithItsGuest() =>
        Assert.True(SearchRelevanceRanker.Score("fortnight post malone", "Fortnight (feat. Post Malone)", "Taylor Swift") >
                    SearchRelevanceRanker.Score("fortnight post malone", "Fortnight (Feat. Post Malone) (MR) (-1키)", "Backing Tracks"));

    [Theory]
    [InlineData("Drumless Edition")]
    [InlineData("Instrumental")]
    [InlineData("Acapella")]
    [InlineData("A cappella")]
    [InlineData("Karaoke")]
    [InlineData("Sped Up")]
    [InlineData("Slowed + Reverb")]
    [InlineData("8D")]
    [InlineData("Nightcore")]
    [InlineData("Extended Mix")]
    [InlineData("Extended Version")]
    [InlineData("Club Mix")]
    [InlineData("Other Artist Remix")]
    public void SpecialEditionsRankBelowGenuineVersionsUnlessRequested(string label)
    {
        var title = $"Get Lucky ({label}) (feat. Pharrell Williams and Nile Rodgers)";
        Assert.NotEmpty(FuzzyMatcher.SemanticVersionTags(title));
        Assert.True(SearchRelevanceRanker.Score("Get Lucky Daft Punk", "Get Lucky (Radio Edit)", "Daft Punk") >
                    SearchRelevanceRanker.Score("Get Lucky Daft Punk", title, "Daft Punk"));
        Assert.True(SearchRelevanceRanker.Score($"Get Lucky Daft Punk {label}", title, "Daft Punk") >
                    SearchRelevanceRanker.Score($"Get Lucky Daft Punk {label}", "Get Lucky", "Daft Punk"));
    }

    [Theory]
    [InlineData("Remastered")]
    [InlineData("2013 Remaster")]
    [InlineData("Daft Punk Remix")]
    public void GenuineAnnotationsDoNotReceiveSpecialEditionPenalties(string label)
    {
        Assert.Equal(SearchRelevanceRanker.Score("Get Lucky Daft Punk", "Get Lucky", "Daft Punk"),
            SearchRelevanceRanker.Score("Get Lucky Daft Punk", $"Get Lucky ({label})", "Daft Punk"));
    }

    [Fact]
    public void OriginalAlbumVersionOutranksRadioEditUnlessRequested()
    {
        Assert.True(SearchRelevanceRanker.Score("Get Lucky", "Get Lucky", "Daft Punk") >
                    SearchRelevanceRanker.Score("Get Lucky", "Get Lucky (Radio Edit)", "Daft Punk"));
        Assert.True(SearchRelevanceRanker.Score("Get Lucky radio edit", "Get Lucky (Radio Edit)", "Daft Punk") >
                    SearchRelevanceRanker.Score("Get Lucky radio edit", "Get Lucky", "Daft Punk"));
    }

    [Theory]
    [InlineData("Album Version")]
    [InlineData("Original Mix")]
    public void OriginalReleaseLabelsKeepThePreferenceOverRadioEdits(string label)
    {
        Assert.True(SearchRelevanceRanker.Score("Get Lucky Daft Punk", $"Get Lucky ({label})", "Daft Punk") >
                    SearchRelevanceRanker.Score("Get Lucky Daft Punk", "Get Lucky (Radio Edit)", "Daft Punk"));
    }

    [Theory]
    [InlineData("Music Box Version")]
    [InlineData("Lullaby Version")]
    [InlineData("Piano Cover")]
    public void DerivativeLabelsRemainBelowGenuineVersionsEvenWithMatchingArtistCredits(string label)
    {
        Assert.True(SearchRelevanceRanker.Score("Get Lucky Daft Punk", "Get Lucky (Radio Edit)", "Daft Punk") >
                    SearchRelevanceRanker.Score("Get Lucky Daft Punk", $"Get Lucky ({label})", "Daft Punk"));
    }

    [Theory]
    [InlineData("Daft Punk Get Lucky")]
    [InlineData("Get Lucky")]
    public void OriginalRecordingOutranksAnUnrequestedUploadVariant(string query)
    {
        Assert.True(SearchRelevanceRanker.Score(query, "Get Lucky", "Daft Punk") >
                    SearchRelevanceRanker.Score(query,
                        "Daft Punk - Get Lucky #nightcore #bassboosted", "999333"));
    }

    [Theory]
    [InlineData("Mixed")]
    [InlineData("DJ Mix")]
    public void MixQueriesKeepTheRequestedMixVisible(string label)
    {
        Assert.True(SearchRelevanceRanker.Score($"Espresso {label}", $"Espresso ({label})", "Sabrina Carpenter") >
                    SearchRelevanceRanker.Score($"Espresso {label}", "Espresso", "Sabrina Carpenter"));
    }

    [Theory]
    [InlineData("currents tame impala", "Eventually", "Tame Impala", "Currents", "Tame Impala - Currents (Full)", "Night Uploads")]
    [InlineData("tame impala currents", "Eventually", "Tame Impala", "Currents", "Tame Impala - Powerlines (Currents Collector's Edition)", "Night Uploads")]
    [InlineData("taylor swift 1989", "Style", "Taylor Swift", "1989 (Deluxe)", "1989 full album - taylor swift", "Night Uploads")]
    [InlineData("beatles abbey road", "Something", "The Beatles", "Abbey Road (Remastered)", "Beatles-Abbey Road (side 2)", "Night Guitar")]
    [InlineData("lana del rey norman rockwell", "Mariners Apartment Complex", "Lana Del Rey", "Norman F*****g Rockwell!", "Lana Del Rey - Norman Rockwell full", "Night Uploads")]
    public void SongsOfANamedAlbumComeBeforeUploadsThatOnlyCarryBothNames(string query, string title, string artist, string album, string upload, string uploader)
    {
        var song = SearchRelevanceRanker.ScoreSong(query, title, artist, album, artist, 240);
        Assert.True(song > SearchRelevanceRanker.ScoreSong(query, upload, uploader, durationSeconds: 240));
        Assert.True(song > SearchRelevanceRanker.ScoreSong(query, title, artist, "Another Record", artist, 240));
        Assert.True(song > SearchRelevanceRanker.ScoreSong(query, title, "Night Tributes", album, "Night Tributes", 240));
    }

    [Fact]
    public void TheSongThatWasTypedComesBeforeTheAlbumOfThatNameAndLongerTitles()
    {
        var typed = SearchRelevanceRanker.ScoreSong("drake views", "Views", "Drake", "Views", durationSeconds: 240);
        var album = SearchRelevanceRanker.ScoreSong("drake views", "Childs Play", "Drake", "Views", durationSeconds: 240);
        var longer = SearchRelevanceRanker.ScoreSong("drake views", "Views From the 6", "Drake", durationSeconds: 240);
        Assert.True(typed > album);
        Assert.True(typed > longer);
        // A label isn't part of the title.
        Assert.Equal(typed, SearchRelevanceRanker.ScoreSong("drake views", "Views (Remastered)", "Drake", durationSeconds: 240));
    }

    [Fact]
    public void SongsOfANamedAlbumComeBeforeConcertRecordingsNamedAfterIt()
    {
        var album = SearchRelevanceRanker.ScoreSong("taylor swift 1989", "Style", "Taylor Swift", "1989", durationSeconds: 240, provenRecording: true);
        Assert.True(album > SearchRelevanceRanker.ScoreSong("taylor swift 1989", "Welcome To New York - Taylor Swift - 1989 Tour", "Taylor Swift", durationSeconds: 240));
    }

    [Theory]
    [InlineData("beatles come together", "Come Together", "The Beatles")]
    [InlineData("the beatles come together", "Come Together", "The Beatles")]
    [InlineData("weeknd blinding lights", "Blinding Lights", "The Weeknd")]
    public void TheMayBeLeftOutOfAnArtistsName(string query, string title, string artist) =>
        Assert.Equal(130, SearchRelevanceRanker.Score(query, title, artist));

    [Theory]
    [InlineData("beatles", "The Beatles", 100)]
    [InlineData("The Beatles", "The Beatles", 100)]
    [InlineData("the the", "The The", 100)]
    public void AnArtistFitsWithoutTheAsWell(string query, string name, double expected) =>
        Assert.Equal(expected, SearchRelevanceRanker.ScoreArtist(query, name));

    [Theory]
    [InlineData("beatles")]
    [InlineData("the beatles")]
    public void AnArtistIsNamedWithoutTheAsWell(string query) =>
        Assert.Equal("the beatles", SearchRelevanceRanker.NamedArtist(query,
            new[] { "Something", "Help!", "Yesterday" }.Select(title => new Song { Title = title, Artist = "The Beatles" })
                .Append(new Song { Title = "Beatles", Artist = "Night Guitar" })));

    [Fact]
    public void ArtistAndTitleAreMatchedTogetherRegardlessOfQueryOrder()
    {
        var expected = SearchRelevanceRanker.Score("Get Lucky Daft Punk", "Get Lucky", "Daft Punk");
        Assert.Equal(expected, SearchRelevanceRanker.Score("Daft Punk Get Lucky", "Get Lucky", "Daft Punk"));
        Assert.True(expected > SearchRelevanceRanker.Score("Daft Punk Get Lucky", "Get Lucky", "Someone Else"));
    }

    [Fact]
    public void AdditionalCreditsKeepArtistContextStrongerThanATitleOnlyMatch()
    {
        var credited = SearchRelevanceRanker.Score("Daft Punk Get Lucky", "Get Lucky",
            "Daft Punk, Pharrell Williams, Nile Rodgers");
        Assert.True(credited > SearchRelevanceRanker.Score("Daft Punk Get Lucky", "Get Lucky"));
        Assert.True(credited > SearchRelevanceRanker.Score("Daft Punk Get Lucky", "Get Lucky", "Someone Else"));
    }

    [Fact]
    public void PartialTokenOverlapStillAllowsFuzzyTitleMatching()
    {
        Assert.True(SearchRelevanceRanker.Score("Get Lucki", "Get Lucky") >
                    SearchRelevanceRanker.Score("Get Lucki", "Get Ready"));
    }

    [Theory]
    [InlineData("Nightcore")]
    [InlineData("Bass Boosted")]
    [InlineData("Sped Up")]
    [InlineData("Slowed + Reverb")]
    [InlineData("Remix")]
    [InlineData("Live")]
    [InlineData("Cover")]
    [InlineData("8D")]
    [InlineData("Tribute")]
    [InlineData("Karaoke")]
    public void ExplicitVariantQueryPrefersTheRequestedVersion(string variant)
    {
        var title = $"Get Lucky ({variant})";
        Assert.True(SearchRelevanceRanker.Score($"Get Lucky {variant}", title, "Daft Punk") >
                    SearchRelevanceRanker.Score($"Get Lucky {variant}", "Get Lucky", "Daft Punk"));
        Assert.True(SearchRelevanceRanker.Score("Get Lucky", "Get Lucky", "Daft Punk") >
                    SearchRelevanceRanker.Score("Get Lucky", title, "Daft Punk"));
    }

    [Theory]
    [InlineData("Live Forever")]
    [InlineData("Cover Me")]
    [InlineData("Long Live")]
    public void OrdinaryTitleWordsDoNotBecomeVersionPenalties(string title)
    {
        Assert.Equal(100, SearchRelevanceRanker.Score(title, title));
    }

    [Theory]
    [InlineData("Karaoke Get Lucky")]
    [InlineData("Get Lucky - Tribute to Daft Punk")]
    [InlineData("Get Lucky 8D Audio")]
    public void UploadVersionLabelsDoNotRequireBrackets(string title)
    {
        Assert.True(SearchRelevanceRanker.Score("Get Lucky", "Get Lucky", "Daft Punk") >
                    SearchRelevanceRanker.Score("Get Lucky", title, "Daft Punk"));
    }

    [Theory]
    [InlineData("hovvdy true love", "True Love", "Hovvdy", null, true)]
    [InlineData("true love hov", "True Love", "Hovvdy", null, true)]
    [InlineData("hovvdy true love", "Can't Take My Eyes Off You", "Hovvdy", null, false)]
    [InlineData("phoebe bridgers motion sickness", "Motion Sickness", "Midnite String Quartet", "MSQ Performs Phoebe Bridgers", false)]
    [InlineData("aldous harding the barrel", "The Barrel (Edit)", "Aldous Harding", null, false)]
    [InlineData("motion sickness", "Motion Sickness (Demo)", "Phoebe Bridgers", null, false)]
    [InlineData("motion sickness demo", "Motion Sickness (Demo)", "Phoebe Bridgers", null, true)]
    [InlineData("motoin sickness", "Motion Sickness", "Phoebe Bridgers", null, false)]
    [InlineData("phoebe bridgers", "Motion Sickness", "Phoebe Bridgers", null, true)]
    [InlineData("", "Motion Sickness", "Phoebe Bridgers", null, false)]
    public void Fits_IsWhatWasTypedAndNoOtherVersion(string query, string title, string artist, string? album, bool fits) =>
        Assert.Equal(fits, SearchRelevanceRanker.Fits(query, new Song { Title = title, Artist = artist, Album = album ?? "" }));

    [Theory]
    [InlineData("The Barrel (Edit)", "edit")]
    [InlineData("The Barrel (Demo - Bonus Track)", "demo")]
    public void AnEditOrDemoComesAfterTheSongItselfUnlessItWasAskedFor(string version, string asking)
    {
        const string song = "aldous harding the barrel";
        Assert.True(SearchRelevanceRanker.Score(song, "The Barrel", "Aldous Harding") > SearchRelevanceRanker.Score(song, version, "Aldous Harding"));
        Assert.True(SearchRelevanceRanker.Score($"{song} {asking}", version, "Aldous Harding") >=
            SearchRelevanceRanker.Score($"{song} {asking}", "The Barrel", "Aldous Harding"));
    }

    [Fact]
    public void Fits_CountsATitleTheServiceAlsoGivesTheSong() =>
        Assert.True(SearchRelevanceRanker.Fits("night flower", new Song { Title = "夜の花", Artist = "Artist", AlternateTitles = ["Night Flower"] }));

    private static readonly Song[] QueenResults =
    [
        new() { Title = "Queen", Artist = "Loren Gray" },
        new() { Title = "Queen", Artist = "Perfume Genius" },
        new() { Title = "Another One Bites The Dust (Remastered 2011)", Artist = "Queen" },
        new() { Title = "Dancing Queen", Artist = "ABBA" },
        new() { Title = "Bohemian Rhapsody", Artist = "Queen" },
        new() { Title = "Under Pressure", Artist = "Queen & David Bowie" }
    ];

    [Fact]
    public void AnArtistsNameListsTheArtistsSongsBeforeSongsTitledLikeIt()
    {
        var named = SearchRelevanceRanker.NamedArtist("queen", QueenResults);
        Assert.Equal("queen", named);

        var ranked = QueenResults.OrderByDescending(song => SearchRelevanceRanker.ForNamedArtist(
            SearchRelevanceRanker.ScoreSong("queen", song), named, song.Artist, song.AlbumArtist)).ToArray();

        Assert.All(ranked.Take(3), song => Assert.StartsWith("Queen", song.Artist, StringComparison.Ordinal));
        // They don't pass the artist in a list that has both.
        Assert.All(ranked.Take(3), song => Assert.True(SearchRelevanceRanker.ScoreSong("queen", song) < SearchRelevanceRanker.Score("queen", "Queen")));
    }

    [Theory]
    [InlineData("halo", "1999 (Alphalove remix)", "Halo Infinite")]
    [InlineData("art", "Heartbeat", "Artificial")]
    [InlineData("heart attack", "Art", "Heart")]
    [InlineData("99", "1999", "99 Problems")]
    [InlineData("лет", "Билет", "Летом")]
    public void LettersInTheMiddleOfAWordAreAPoorFit(string query, string inside, string beginning)
    {
        Assert.InRange(SearchRelevanceRanker.Score(query, inside), 0, 50);
        Assert.InRange(SearchRelevanceRanker.Score(query, inside, "Somebody"), 0, 50);
        Assert.True(SearchRelevanceRanker.Score(query, beginning) > SearchRelevanceRanker.Score(query, inside));
    }

    [Theory]
    [InlineData("queen", "Queen Lizzy")]
    [InlineData("kill", "The Killers")]
    [InlineData("東京", "大東京")]
    [InlineData("حب", "الحب")]
    public void TheBeginningOfAWordAndScriptsWrittenTogetherStayAGoodFit(string query, string name) =>
        Assert.Equal(95, SearchRelevanceRanker.Score(query, name));

    [Fact]
    public void AWordStaysATitleWhenFewOfTheSongsFoundAreByAnArtistOfThatName()
    {
        // Two songs, one of them listed twice, don't make the word a name.
        Song[] results = [new() { Title = "Hello", Artist = "Adele" }, new() { Title = "Hello", Artist = "Lionel Richie" },
            new() { Title = "Morning", Artist = "Hello" }, new() { Title = "Morning", Artist = "Hello" }, new() { Title = "Evening", Artist = "Hello" }];
        Assert.Null(SearchRelevanceRanker.NamedArtist("hello", results));
        Assert.Equal(100, SearchRelevanceRanker.ForNamedArtist(100, null, "Adele", null));
    }

    [Theory]
    [InlineData(5, 10, "halo")]
    [InlineData(5, 11, null)]
    public void ATitleManyArtistsShareOutweighsTheFewSongsOfAnArtistOfThatName(int own, int others, string? expected) =>
        Assert.Equal(expected, SearchRelevanceRanker.NamedArtist("Halo", Enumerable.Range(1, own)
            .Select(number => new Song { Title = $"Song {(char)('a' + number)}", Artist = "Halo" })
            .Concat(Enumerable.Range(1, others).Select(number => new Song { Title = "Halo", Artist = $"Band {(char)('a' + number)}" }))));

    [Theory]
    [InlineData(3, 3, "charli xcx")]
    [InlineData(3, 9, null)]
    public void TheBeginningOfANameNeedsMostSongsToBeByThatArtist(int own, int others, string? expected) =>
        Assert.Equal(expected, SearchRelevanceRanker.NamedArtist("charli", Enumerable.Range(1, own)
            .Select(number => new Song { Title = $"Song {(char)('a' + number)}", Artist = number == 1 ? "Charli XCX" : "Charli xcx" })
            .Concat(Enumerable.Range(1, others).Select(number => new Song { Title = "Charli", Artist = $"Band {(char)('a' + number)}" }))));

    [Theory]
    [InlineData("harry sty", "harry styles")]
    [InlineData("har", null)]
    public void ANameStillBeingTypedIsTheArtistWhoseSongsAreFound(string query, string? expected) =>
        Assert.Equal(expected, SearchRelevanceRanker.NamedArtist(query, new[] { "As It Was", "Watermelon Sugar", "Adore You" }
            .Select(title => new Song { Title = title, Artist = "Harry Styles" }).Append(new Song { Title = "Harry Sty", Artist = "Somebody" })));

    // Counts from real searches: many artists have an album called "Queen", and few have one called "News of the World".
    [Theory]
    [InlineData(6, 14, "queen")]
    [InlineData(4, 15, "queen")]
    [InlineData(10, 61, null)]
    [InlineData(2, 2, null)]
    public void AlbumsAloneNameAnArtistWithFewerOfTheirOwn(int own, int others, string? expected)
    {
        static string Name(int number) => $"{(char)('a' + number % 26)}{(char)('a' + number / 26)}";
        Assert.Equal(expected, SearchRelevanceRanker.ArtistNamedByAlbums("Queen", Enumerable.Range(1, own)
            .Select(number => new Album { Title = $"Album {Name(number)}", Artist = "Queen" })
            .Concat(Enumerable.Range(1, others).Select(number => new Album { Title = "Queen", Artist = $"Band {Name(number)}" })).Select(SearchRelevanceRanker.Found)));
    }

    private static Song Credited(string title, params string[] artists) =>
        new() { Title = title, Artist = artists[0], Artists = [.. artists], Duration = 200 };

    [Theory]
    [InlineData("levitating dababy", "Levitating (feat. DaBaby)", new[] { "Dua Lipa" }, "Dua Lipa, DaBaby - Levitating (Lyrics)", "Night Uploads")]
    [InlineData("umbrella jay z", "Umbrella", new[] { "Rihanna", "JAY-Z" }, "Rihanna - Umbrella [V2]", "Jay-Z")]
    [InlineData("fortnight post malone", "Fortnight", new[] { "Taylor Swift", "Post Malone" }, "Taylor Swift, Post Malone - Fortnight (Night Remix)", "Night Uploads")]
    [InlineData("luther sza", "luther", new[] { "Kendrick Lamar", "SZA" }, "luther sza (sped up)", "Night Uploads")]
    [InlineData("rihanna jay z umbrella", "Umbrella", new[] { "Rihanna", "JAY-Z" }, "Umbrella Rihanna Jay Z", "Night Uploads")]
    public void ASongTypedWithItsGuestComesBeforeUploadsThatOnlyCarryTheNames(string query, string title, string[] artists, string upload, string uploader) =>
        Assert.True(SearchRelevanceRanker.ScoreSong(query, Credited(title, artists)) > SearchRelevanceRanker.ScoreSong(query, Credited(upload, uploader)));

    [Fact]
    public void ASongsOwnArtistCountsForMoreThanAGuest()
    {
        Assert.True(SearchRelevanceRanker.ScoreSong("sza", Credited("Kill Bill", "SZA")) >
            SearchRelevanceRanker.ScoreSong("sza", Credited("luther", "Kendrick Lamar", "SZA")));
        Assert.True(SearchRelevanceRanker.ScoreSong("work drake", Credited("Work", "Drake")) >
            SearchRelevanceRanker.ScoreSong("work drake", Credited("Work", "Rihanna", "Drake")));
        // A song they sing on isn't somebody else's when their name was typed.
        Assert.Equal(90, SearchRelevanceRanker.ForNamedArtist(90, "sza", SearchRelevanceRanker.Credits(Credited("luther", "Kendrick Lamar", "SZA")), null));
    }

    [Theory]
    [InlineData("bad habits acoustic", "Bad Habits (Acoustic)", "Ed Sheeran", "Motormouth (Acoustic)", "Bad Habits")]
    [InlineData("hurt live", "Hurt (Live)", "Johnny Cash", "Morning (Live)", "Hurt")]
    public void AVersionTypedBesideANameIsNotTheTitleOfEverySongByIt(string query, string title, string artist, string other, string named) =>
        Assert.True(SearchRelevanceRanker.Score(query, title, artist) > SearchRelevanceRanker.Score(query, other, named));

    [Theory]
    [InlineData("dancing queen", "Dancing Queen", "King & Queen")]
    [InlineData("somebody that i used to know", "Somebody That I Used to Know", "Somebody")]
    public void ATitleThatIsAllThatWasTypedGainsNothingFromAnArtistNamedLikeAPartOfIt(string query, string title, string artist) =>
        Assert.Equal(100, SearchRelevanceRanker.Score(query, title, artist));

    [Fact]
    public void ASongIsFoundByTheFilmItIsFrom()
    {
        var song = SearchRelevanceRanker.Score("let it go frozen", "Let It Go", "Idina Menzel", "Frozen (Original Motion Picture Soundtrack)");
        Assert.Equal(100, song);
        Assert.True(song > SearchRelevanceRanker.Score("let it go frozen", "Let It Go", "James Bay", "Chaos and the Calm"));
    }

    [Fact]
    public void ALeaksNumberAndItsKindOfFileAreOneLabel()
    {
        double Score(string title) => SearchRelevanceRanker.Score("communicate", title, "Ariana Grande");
        Assert.True(Score("Communicate") > Score("Communicate [V2]"));
        Assert.True(Score("Communicate") > Score("Communicate [OG File]"));
        Assert.Equal(Score("Communicate [V2]"), Score("Communicate [V3] [OG File]"));
    }

    /// <summary>"You for me" is a name. A longer title with those words somewhere in it isn't what was typed.</summary>
    [Theory]
    [InlineData("You Never Do a Thing for Me")]
    [InlineData("Don't Hate Me for Loving You")]
    [InlineData("What You Came For, Tell Me")]
    public void LittleWordsScatteredOverATitleComeAfterTheSongOfThatName(string other)
    {
        var named = SearchRelevanceRanker.Score("you for me", "You For Me [V1]", "Charli XCX");
        Assert.True(named > SearchRelevanceRanker.Score("you for me", other, "Somebody"));
        Assert.True(named > SearchRelevanceRanker.ScoreSong("you for me",
            new allstarr.Models.Domain.Song { Title = "Something Else", Artist = "Somebody", AlternateTitles = [other] }));
    }

    /// <summary>A title half remembered is still found by the words that say something, and "and" or "the" may be left out.</summary>
    [Theory]
    [InlineData("thinking loud", "Thinking Out Loud")]
    [InlineData("somebody used to know", "Somebody That I Used to Know")]
    [InlineData("way make me feel", "The Way You Make Me Feel")]
    [InlineData("사랑 노래", "사랑 그리고 노래")]
    public void WordsLeftOutOfATitleCostNothing(string query, string title) =>
        Assert.True(SearchRelevanceRanker.Score(query, title, "Somebody") >= 90);

    [Theory]
    [InlineData("you me", "You & Me")]
    [InlineData("me and you", "Me & You")]
    [InlineData("let it be", "Let It Be")]
    [InlineData("it let be", "Let It Be")]
    [InlineData("all of me", "All of Me (Love Song)")]
    [InlineData("you me", "You and Me Forever")]
    public void LittleWordsThatStandTogetherAreTheTitle(string query, string title) =>
        Assert.True(SearchRelevanceRanker.Score(query, title, "Somebody") >= 90);

    [Fact]
    public void ASongThatIsOnlyAlsoCalledThatComesAfterTheLeaksOfThatName() =>
        Assert.True(SearchRelevanceRanker.Score("communicate", "Communicate [V2]", "Ariana Grande") >=
            SearchRelevanceRanker.ScoreSong("communicate", new allstarr.Models.Domain.Song
            { Title = "Diva Shit [V1]", Artist = "Ariana Grande", AlternateTitles = ["So Crazy", "Communicate"] }));

    [Fact]
    public void ASongThatIsCalledLikeAVersionIsStillFoundByItsArtist() =>
        Assert.Equal(130, SearchRelevanceRanker.Score("night uploads live", "Live", "Night Uploads"));

    [Theory]
    [InlineData("Blinding Lights (Somebody Flip)")]
    [InlineData("Blinding Lights [Somebody Bootleg]")]
    [InlineData("Blinding Lights (Mashup)")]
    public void AnUploadersOwnVersionComesAfterTheSong(string upload) =>
        Assert.True(SearchRelevanceRanker.Score("blinding lights", "Blinding Lights", "The Weeknd") >
            SearchRelevanceRanker.Score("blinding lights", upload, "Somebody"));

    [Theory]
    [InlineData("earth wind and fire september", "September", "Earth, Wind & Fire")]
    [InlineData("tyler the creator earfquake", "EARFQUAKE", "Tyler, The Creator")]
    public void ABandsNameMayHoldACommaOrAnAnd(string query, string title, string artist) =>
        Assert.Equal(130, SearchRelevanceRanker.Score(query, title, artist));

    [Fact]
    public void EachServiceHasOneVoteOnWhetherAnArtistWasNamed()
    {
        static Song At(string service, string title, string artist) => new() { Title = title, Artist = artist, ExternalProvider = service };
        IEnumerable<Song> Page(string service, string artist) => Enumerable.Range(1, 10).Select(number => At(service, "Song " + number, artist));
        // One service has a page of songs by a little-known artist called Redbone; the others list the song.
        var results = Page("soundcloud", "Redbone").Concat(new[] { "deezer", "qobuz" }.SelectMany(service =>
            new[] { At(service, "Redbone", "Childish Gambino"), At(service, "Come and Get Your Love", "Redbone") })).ToArray();
        Assert.Null(SearchRelevanceRanker.NamedArtist("redbone", results));

        Assert.Equal("queen", SearchRelevanceRanker.NamedArtist("queen", Page("deezer", "Queen").Concat(Page("qobuz", "Queen")).Append(At("soundcloud", "Queen", "Somebody"))));
        // Two sources of one service are one voice.
        Assert.Null(SearchRelevanceRanker.NamedArtist("igor", Page("deezer", "Igor").Concat(Page("spotiflac-deezer", "Igor"))
            .Append(At("qobuz", "EARFQUAKE", "Tyler, The Creator")).Append(At("soundcloud", "Igor's Theme", "Tyler, The Creator"))));
    }
}
