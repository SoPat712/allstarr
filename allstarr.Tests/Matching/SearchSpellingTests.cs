using allstarr.Services.Common;

namespace allstarr.Tests;

public sealed class SearchSpellingTests
{
    private static (string, IReadOnlyList<string>) Answer(string service, params string[] names) => (service, names);

    [Theory]
    [InlineData("olivia rodrgio", "olivia rodrigo", "Drop Dead Olivia Rodrigo")]
    [InlineData("hozier take me to chruch", "hozier take me to church", "Take Me to Church Hozier")]
    [InlineData("smels like teen spirit", "smells like teen spirit", "Smells Like Teen Spirit Nirvana")]
    [InlineData("charli xcs", "charli xcx", "360 Charli xcx")]
    [InlineData("Beyonse Halo", "beyonce halo", "Halo Beyoncé")]
    public void AMisspeltWordIsCorrectedToTheOneTheServicesAnswerWith(string typed, string meant, string found) =>
        Assert.Equal(meant, SearchSpelling.Agreed(typed, [Answer("deezer", found), Answer("qobuz", found), Answer("tidal", "Something Else")]));

    [Theory]
    // Every service has the word as it was typed, and most of them another one a letter away as well.
    [InlineData("halo", "Halo Beyoncé", "Hallo Rammstein")]
    [InlineData("midnights", "Midnights Taylor Swift", "Midnight Coldplay")]
    // Numbers are never misspelt words, and neither is one that is two letters long.
    [InlineData("1998", "Song 1999", "Song 1999")]
    [InlineData("u2", "U3 Somebody", "U3 Somebody")]
    // "P!nk" is typed "pink".
    [InlineData("pink so what", "So What P!nk", "So What Bimbo Jones Mix P!nk")]
    public void AWordThatWasTypedRightStays(string typed, string first, string second) =>
        Assert.Null(SearchSpelling.Agreed(typed, [Answer("deezer", first, second), Answer("qobuz", first, second)]));

    [Fact]
    public void AWordSomebodyElseMisspeltTooIsCorrectedToTheOneTheServicesPutFirst()
    {
        string[] meant = ["Blinding Lights The Weeknd", "Blinding Lights Remix The Weekend", "Save Your Tears The Weeknd"];
        string[] uploads = ["Blinding Lights Remix The Weekend", "Blinding Lights The Weeknd"];
        Assert.Equal("weeknd blinding lights", SearchSpelling.Agreed("weekend blinding lights",
            [Answer("deezer", meant), Answer("qobuz", meant), Answer("soundcloud", uploads)]));
        // As many services put the typed word first, so it stays.
        Assert.Null(SearchSpelling.Agreed("weekend blinding lights",
            [Answer("deezer", meant), Answer("qobuz", meant), Answer("soundcloud", uploads), Answer("tidal", uploads)]));
        // Another ending is another word when there is music with the one that was typed.
        Assert.Null(SearchSpelling.Agreed("midnights", [Answer("deezer", "Midnight Sun Zara Larsson", "Midnights Taylor Swift"),
            Answer("qobuz", "Midnight City M83", "Midnights Taylor Swift")]));
    }

    [Fact]
    public void AnEndingLeftOutBesideOtherWordsIsTheOneMostServicesPutBack()
    {
        string[] meant = ["drivers license Olivia Rodrigo", "Driver License Adam Moore"];
        string[] uploads = ["Driver License Olivia Rodrigo lofi Topher", "drivers license Olivia Rodrigo"];
        foreach (var typed in new[] { "driver", "drive" })
            Assert.Equal("drivers license olivia", SearchSpelling.Agreed(typed + " license olivia",
                [Answer("deezer", meant), Answer("qobuz", meant), Answer("soundcloud", uploads)]));
        Assert.Null(SearchSpelling.Agreed("driver license olivia", [Answer("deezer", meant), Answer("soundcloud", uploads)]));
        // "-bank" is no ending.
        string[] riverbank = ["Silver Riverbank Nova", "Silver River Nova"];
        Assert.Null(SearchSpelling.Agreed("silver river", [Answer("deezer", riverbank), Answer("qobuz", riverbank)]));
        // A word on its own is a title as it stands.
        Assert.Null(SearchSpelling.Agreed("driver", [Answer("deezer", meant), Answer("qobuz", meant), Answer("soundcloud", uploads)]));
    }

    [Fact]
    public void CoversThatMisspellATitleDoNotOutvoteTheSongSeveralServicesHave()
    {
        const string Meant = "Bohemian Rhapsody Queen";
        (string, IReadOnlyList<string>)[] covers = [Answer("soundcloud", "Bohemian Rapsody One"), Answer("beatport", "Bohemian Rapsody Two"),
            Answer("qobuz", "Bohemian Rapsody Three"), Answer("tidal", "Bohemian Rapsody Four", Meant)];

        Assert.Equal("bohemian rhapsody", SearchSpelling.Agreed("bohemian rapsody", [.. covers, Answer("deezer", Meant), Answer("apple", Meant)]));
        Assert.Null(SearchSpelling.Agreed("bohemian rapsody", [.. covers, Answer("deezer", Meant)]));
    }

    [Fact]
    public void AWordTypedInTwoIsWrittenTheWayMostServicesDo()
    {
        string[] found = ["Starboy The Weeknd Daft Punk", "Lonely Star The Weeknd"];
        Assert.Equal("starboy weeknd", SearchSpelling.Agreed("star boy weeknd",
            [Answer("deezer", found), Answer("qobuz", found), Answer("soundcloud", "Weekend Star Boy Og")]));
        Assert.Null(SearchSpelling.Agreed("star boy weeknd", [Answer("deezer", found), Answer("soundcloud", "Weekend Star Boy Og")]));
    }

    [Fact]
    public void OneServiceAloneIsBelievedOnlyWhenItsWholeAnswerSaysSo()
    {
        Assert.Equal("metallica", SearchSpelling.Agreed("metalica",
            [Answer("deezer", "One Metallica", "Fuel Metallica", "Enter Sandman Metallica", "Unforgiven Metallica")]));
        Assert.Null(SearchSpelling.Agreed("metalica", [Answer("deezer", "One Metallica", "Fuel Somebody", "Sandman Somebody")]));
        // Two sources that read one service's catalogue are one service.
        Assert.Null(SearchSpelling.Agreed("metalica", [Answer("deezer", "One Metallica"), Answer("deezer", "One Metallica")]));
        Assert.Null(SearchSpelling.Agreed("metalica", []));
    }

    [Theory]
    [InlineData("chruch", "church", 1)]
    [InlineData("kendrik", "kendrick", 1)]
    [InlineData("bohemain", "bohemian", 1)]
    [InlineData("rihana", "madonna", 3)]
    [InlineData("a", "abcdef", 3)]
    public void SwappedLettersAreOneEdit(string left, string right, int edits) =>
        Assert.Equal(edits, SearchSpelling.Edits(left, right, 2));
}
