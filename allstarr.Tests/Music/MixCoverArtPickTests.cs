using allstarr.Core.Music;
using allstarr.Models.Domain;

namespace allstarr.Tests;

public sealed class MixCoverArtPickTests
{
    [Fact]
    public void A_cover_leads_with_albums_another_cover_does_not_show()
    {
        var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var song in new[] { Song("a1", "A"), Song("b1", "B") }) MixCoverArt.Show(song, shown);
        var picks = MixCoverArt.Pick([Song("a2", "A"), Song("b2", "B"), Song("c", "C"), Song("d", "D"), Song("e", "E"), Song("f", "F")], shown);
        Assert.Equal(["c", "d", "e", "f"], picks.Select(song => song.Id));
    }

    [Fact]
    public void A_cover_uses_shown_albums_only_to_fill_its_four_tiles()
    {
        var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var song in new[] { Song("a", "A"), Song("b", "B") }) MixCoverArt.Show(song, shown);
        var picks = MixCoverArt.Pick([Song("a", "A"), Song("b", "B"), Song("c", "C"), Song("d", "D")], shown);
        Assert.Equal(["c", "d", "a", "b"], picks.Select(song => song.Id));
    }

    [Fact]
    public void A_mix_shows_its_chosen_songs_while_all_of_them_are_still_in_it()
    {
        var mix = Mix("daily-2", ["a", "b", "c", "d", "e", "f"]) with { CoverSongIds = ["c", "d", "e", "f"] };
        Assert.Equal(["c", "d", "e", "f"], MixCoverArt.Pick(mix).Select(song => song.Id));
        var changed = mix with { Songs = mix.Songs.Where(item => item.Song.Id != "e").ToArray() };
        Assert.Equal(["a", "b", "c", "d"], MixCoverArt.Pick(changed).Select(song => song.Id));
    }

    [Fact]
    public void New_daily_mixes_get_covers_that_do_not_repeat_the_daily_mixes_before_them()
    {
        var document = new PersonalMixDocument();
        document.Mixes["daily-1"] = Mix("daily-1", ["shared-1", "shared-2", "hiphop-1", "hiphop-2", "hiphop-3"]);
        document.Mixes["daily-2"] = Mix("daily-2", ["shared-1", "shared-2", "pop-1", "pop-2", "pop-3", "pop-4"]);
        document.Mixes["daily-3"] = Mix("daily-3", ["shared-1", "rock-1", "rock-2"]);
        typeof(PersonalMixService).GetMethod("ChooseDailyCovers", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .Invoke(null, [document, new[] { "daily-1", "daily-2", "daily-3", "daily-4" }]);

        Assert.Equal(["shared-1", "shared-2", "hiphop-1", "hiphop-2"], MixCoverArt.Pick(document.Mixes["daily-1"]).Select(song => song.Id));
        Assert.Equal(["pop-1", "pop-2", "pop-3", "pop-4"], MixCoverArt.Pick(document.Mixes["daily-2"]).Select(song => song.Id));
        // Too few songs for four tiles: the cover stays its first song's picture and nothing is saved for it.
        Assert.Null(document.Mixes["daily-3"].CoverSongIds);
        Assert.Equal(["shared-1"], MixCoverArt.Pick(document.Mixes["daily-3"]).Select(song => song.Id));
    }

    [Fact]
    public void A_daily_mix_made_again_on_its_own_avoids_the_covers_the_others_keep()
    {
        var document = new PersonalMixDocument();
        document.Mixes["daily-1"] = Mix("daily-1", ["shared-1", "shared-2", "hiphop-1", "hiphop-2"]);
        document.Mixes["daily-2"] = Mix("daily-2", ["shared-1", "shared-2", "pop-1", "pop-2", "pop-3", "pop-4"]);
        typeof(PersonalMixService).GetMethod("ChooseDailyCovers", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .Invoke(null, [document, new[] { "daily-2" }]);

        Assert.Null(document.Mixes["daily-1"].CoverSongIds);
        Assert.Equal(["pop-1", "pop-2", "pop-3", "pop-4"], MixCoverArt.Pick(document.Mixes["daily-2"]).Select(song => song.Id));
    }

    private static Song Song(string id, string? album = null) => new()
    {
        Id = id,
        Title = id,
        Artist = "Artist",
        Album = album ?? id,
        AlbumId = "album-" + (album ?? id),
        IsLocal = true
    };

    private static PersonalMix Mix(string kind, string[] ids)
    {
        var id = Guid.NewGuid();
        return new(id, kind, kind, "", 1, DateTimeOffset.UnixEpoch, new(true, "Ready"), false,
            ids.Select(song => new PersonalMixItem(id, 1, Song(song), "library", "", 0)).ToArray());
    }
}
