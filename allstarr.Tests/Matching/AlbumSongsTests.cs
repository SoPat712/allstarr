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
}
