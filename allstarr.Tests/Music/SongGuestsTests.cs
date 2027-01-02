using allstarr.Core.Music;
using allstarr.Models.Domain;
using allstarr.Providers.Contracts;

namespace allstarr.Tests;

public sealed class SongGuestsTests
{
    [Theory]
    [InlineData("Eminem", "Eminem, Dido", "Dido")]
    [InlineData("S1MBA", "S1mba, DTG", "DTG")]
    [InlineData("Logic", "KYLE, Kehlani, Logic", "KYLE, Kehlani")]
    [InlineData("Eminem", "Eminem", "")]
    [InlineData("Eminem feat. Dido", "Eminem, Dido", "")]
    [InlineData("Various Artists", "Blackway, Black Caviar", "")]
    [InlineData("", "Eminem, Dido", "")]
    public void NamesTheGuestsOfTheFilesOwnArtist(string file, string credited, string expected) =>
        Assert.Equal(expected, Names(file, credited));

    [Fact]
    public void TheCreditMostServicesGiveWins() =>
        Assert.Equal("Dido", Names("Eminem", "Eminem", "Eminem, Dido, The 45 King", "Dido, Eminem", "Eminem, Dido"));

    [Fact]
    public void AGuestHasTheIdOfAServiceWithAPageForThem() =>
        Assert.Equal(new SongGuest("Dido", "ext-deezer-artist-2"), Assert.Single(SongGuests.MissingFrom("Eminem",
        [
            new() { Artists = ["Eminem", "Dido"], ArtistIds = ["ext-other-artist-1", "ext-other-artist-" + ProviderArtistCreditId.For("Dido")] },
            new() { Artists = ["Eminem", "Dido"], ArtistIds = ["ext-deezer-artist-1", "ext-deezer-artist-2"] }
        ])));

    private static string Names(string file, params string[] credits) => string.Join(", ", SongGuests.MissingFrom(file,
        credits.Select(credit => new Song { Artists = [.. credit.Split(", ")] })).Select(guest => guest.Name));
}
