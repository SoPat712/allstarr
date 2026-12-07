using allstarr.Core.Music;
using allstarr.Models.Domain;

namespace allstarr.Tests;

public sealed class HolidaySongsTests
{
    private static Song Song(string title, string artist = "Someone", string album = "Album") =>
        new() { Id = "song-" + title, Title = title, Artist = artist, Album = album };

    [Theory]
    [InlineData("Last Christmas", "Wham!", "Album", true)]
    [InlineData("Jingle Bell Rock", "Bobby Helms", "Album", true)]
    [InlineData("Feliz Navidad", "José Feliciano", "Album", true)]
    [InlineData("Silent Night", "Someone", "Album", true)]
    [InlineData("Song", "Someone", "A Very Special Christmas", true)]
    [InlineData("Holiday", "Madonna", "Album", false)]
    [InlineData("Strange Fruit", "Billie Holiday", "Album", false)]
    [InlineData("Song (feat. Mike Christmas)", "Someone", "Album", false)]
    [InlineData("Wonderwall", "Oasis", "Album", false)]
    public void Seasonal_songs_are_found_by_a_whole_phrase_in_the_title_or_album(string title, string artist, string album, bool seasonal) =>
        Assert.Equal(seasonal, HolidaySongs.Seasonal(Song(title, artist, album), []));

    [Fact]
    public void A_holiday_style_marks_a_song_seasonal_unless_it_only_names_the_artist()
    {
        Assert.True(HolidaySongs.Seasonal(Song("Song"), ["christmas"]));
        Assert.False(HolidaySongs.Seasonal(Song("Song", "Christmas"), ["christmas"]));
        Assert.False(HolidaySongs.Seasonal(Song("Song"), ["rock"]));
    }

    [Fact]
    public void The_listeners_own_mark_comes_before_the_rules()
    {
        var christmas = Song("Christmas Kids");
        var ordinary = Song("Snow Day");
        var marks = new Dictionary<string, bool> { [christmas.Id] = false, [ordinary.Id] = true };
        Assert.False(HolidaySongs.Seasonal(christmas, [], marks));
        Assert.True(HolidaySongs.Seasonal(ordinary, [], marks));
    }

    [Theory]
    [InlineData("2026-11-14T23:00:00Z", "UTC", false)]
    [InlineData("2026-11-15T00:00:00Z", "UTC", true)]
    [InlineData("2026-12-25T12:00:00Z", "UTC", true)]
    [InlineData("2027-01-06T23:59:00Z", "UTC", true)]
    [InlineData("2027-01-07T00:00:00Z", "UTC", false)]
    [InlineData("2027-01-07T03:00:00Z", "America/New_York", true)]
    [InlineData("2026-07-01T12:00:00Z", "UTC", false)]
    public void The_season_runs_from_15_November_to_6_January_in_the_listeners_time_zone(string now, string zone, bool inSeason) =>
        Assert.Equal(inSeason, HolidaySongs.InSeason(DateTimeOffset.Parse(now), zone));
}
