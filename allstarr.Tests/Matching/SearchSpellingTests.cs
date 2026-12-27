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
