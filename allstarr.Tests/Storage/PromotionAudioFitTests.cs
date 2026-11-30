using allstarr.Core.Enrichment;
using allstarr.Models.Domain;

namespace allstarr.Tests;

public sealed class PromotionAudioFitTests
{
    private static readonly TimeSpan Measured = TimeSpan.FromSeconds(200.4);

    [Theory]
    [InlineData("apple-download", "apple-musickit", true)]
    [InlineData("deezer", "deezer", true)]
    [InlineData("qobuz", "deezer", false)]
    // A song named by MusicBrainz alone belongs to no service, so every copy is checked against it.
    [InlineData("deezer", null, false)]
    public void TheSameServiceIsToldApartFromAnother(string audio, string? song, bool same) =>
        Assert.Equal(same, PromotionAudioFit.SameService(audio, song));

    [Fact]
    public void WithoutTheCopysOwnFactsOnlyTheLengthDecides()
    {
        Assert.Null(PromotionAudioFit.Mismatch(new Song { Title = "Song", Duration = 203 }, null, Measured));
        Assert.Equal("length differs by 4.6 seconds", PromotionAudioFit.Mismatch(new Song { Title = "Song", Duration = 205 }, null, Measured));
        Assert.Null(PromotionAudioFit.Mismatch(new Song { Title = "Song" }, null, Measured));
        Assert.Null(PromotionAudioFit.Mismatch(new Song { Title = "Song", Duration = 205 }, null, null));
    }

    [Fact]
    public void OneIsrcOnBothSidesOutweighsHowTheTitlesSpellTheVersion() =>
        Assert.Null(PromotionAudioFit.Mismatch(new Song { Title = "Song", Isrc = "GBUM71029604" },
            new Song { Title = "Song - Remastered 2009", Isrc = "GBUM71029604" }, Measured));

    [Fact]
    public void KnownRatingsThatAgreeIgnoreARatingWordInTheTitle() =>
        Assert.Null(PromotionAudioFit.Mismatch(new Song { Title = "Song", ExplicitContentLyrics = 1 },
            new Song { Title = "Song (Explicit)", ExplicitContentLyrics = 1 }, Measured));

    [Theory]
    [InlineData("Song (Clean)", "Song", "its title does not say \"clean\"")]
    [InlineData("Song", "Song (Acoustic)", "its title says \"acoustic\"")]
    public void WithoutIsrcsTheTitlesVersionMarkersMustAgree(string title, string copyTitle, string why) =>
        Assert.Equal(why, PromotionAudioFit.Mismatch(new Song { Title = title }, new Song { Title = copyTitle }, Measured));

    [Fact]
    public void ADifferentIsrcOrARemasterNoteAloneDoesNotTurnACopyAway()
    {
        Assert.Null(PromotionAudioFit.Mismatch(new Song { Title = "Song", Duration = 203, Isrc = "USRC17607839" },
            new Song { Title = "Song", Isrc = "GBUM71029604" }, Measured));
        Assert.Null(PromotionAudioFit.Mismatch(new Song { Title = "Song - 2011 Remaster", Duration = 203 }, new Song { Title = "Song" }, Measured));
    }

    [Fact]
    public void OneIsrcOnBothSidesAllowsDifferentPaddingButNotACutCopy()
    {
        var song = new Song { Title = "Song", Duration = 205, Isrc = "GBUM71029604" };
        var copy = new Song { Title = "Song", Isrc = "GB-UM7-10-29604" };
        Assert.Null(PromotionAudioFit.Mismatch(song, copy, Measured));
        Assert.Null(PromotionAudioFit.FarOff(song, Measured));
        Assert.Equal("length differs by 4.6 seconds", PromotionAudioFit.Mismatch(song, new Song { Title = "Song", Isrc = "USRC17607839" }, Measured));
        song.Duration = 230;
        Assert.Equal("length differs by 29.6 seconds", PromotionAudioFit.Mismatch(song, copy, Measured));
        Assert.Equal("length differs by 29.6 seconds", PromotionAudioFit.FarOff(song, Measured));
    }

    [Fact]
    public void ACopyRatedTheOtherWayIsAnotherVersion() =>
        Assert.Equal("it is explicit and the song is clean", PromotionAudioFit.Mismatch(
            new Song { Title = "Song", ExplicitContentLyrics = 3 }, new Song { Title = "Song", ExplicitContentLyrics = 1 }, Measured));
}
