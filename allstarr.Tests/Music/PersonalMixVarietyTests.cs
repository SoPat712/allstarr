using allstarr.Core.Music;
using allstarr.Models.Domain;

namespace allstarr.Tests;

public sealed class PersonalMixVarietyTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-01T12:00:00Z");

    private static MixCandidate Row(int id, int plays = 0, string? artist = null, int age = 240, bool local = false) => new(
        new Song { Id = id.ToString("D3"), Title = "Song " + id, Artist = artist ?? "Artist " + id, IsLocal = local },
        new Dictionary<string, double> { ["rock"] = 1 }, plays, plays, plays > 0 ? Now.AddDays(-age) : null, false, "library", 0);

    private static MixDraw Draw(string day = "2026-11-01", int week = 0, Dictionary<string, DateTimeOffset>? offered = null, string[]? keep = null) =>
        new(day, week, offered ?? [], keep ?? []);

    private static string[] Ids(IEnumerable<MixCandidate> rows) => rows.Select(row => row.Song.Id).ToArray();

    [Theory]
    [InlineData("on-repeat", 6)]
    [InlineData("rewind", 6)]
    [InlineData("release-radar", 0)]
    [InlineData("discover-weekly", 0)]
    [InlineData("chill", 2)]
    [InlineData("daily-1", 2)]
    public void Taste_decides_between_songs_that_are_otherwise_equal(string kind, int plays)
    {
        var rows = new[] { Row(1, plays) with { Score = -.5 }, Row(2, plays), Row(3, plays) with { Score = .5 } }
            .Select(row => row with { ReleasedAt = Now.AddDays(-1) }).ToArray();
        Assert.Equal(["003", "002", "001"], Ids(PersonalMixRules.Select(kind, rows, Now, [])));
    }

    [Theory]
    [InlineData("rewind")]
    [InlineData("chill")]
    [InlineData("daily-1")]
    public void Songs_like_the_ones_asked_for_come_before_more_played_ones(string kind)
    {
        var rows = new[] { Row(1, 50), Row(2, 6) with { More = true }, Row(3, 90) with { Less = true } };
        Assert.Equal(["002", "001", "003"], Ids(PersonalMixRules.Select(kind, rows, Now, [])));
        Assert.Equal(["003", "001", "002"], Ids(PersonalMixRules.Select("on-repeat", rows.Select(row => row with { Less = false }).ToArray(), Now, [])));
    }

    [Fact]
    public void Blend_changes_from_day_to_day_and_stays_the_same_within_one()
    {
        var rows = Enumerable.Range(1, 200).Select(id => Row(id, id <= 100 ? 101 - id : 0)).ToArray();
        var today = PersonalMixRules.Select("daily-1", rows, Now, [], draw: Draw());
        Assert.Equal(Ids(today), Ids(PersonalMixRules.Select("daily-1", rows, Now.AddHours(3), [], draw: Draw())));

        var tomorrow = PersonalMixRules.Select("daily-1", rows, Now.AddDays(1), [], draw: Draw("2026-11-02"));
        Assert.InRange(Ids(today).Intersect(Ids(tomorrow)).Count(), 0, 35);
        // The songs played most still come up more often than the others.
        var days = Enumerable.Range(1, 30).SelectMany(day => PersonalMixRules.Select("daily-1", rows, Now, [], draw: Draw("day " + day))).ToArray();
        Assert.True(days.Count(row => row.Plays > 75) > days.Count(row => row.Plays is > 0 and <= 25) * 5 / 4);
    }

    [Fact]
    public void Blend_takes_familiar_and_unplayed_songs_in_turn()
    {
        var rows = Enumerable.Range(1, 200).Select(id => Row(id, id <= 100 ? 5 : 0)).ToArray();
        var selected = PersonalMixRules.Select("daily-1", rows, Now, [], draw: Draw());
        Assert.Equal(50, selected.Count);
        Assert.All(selected.Select((row, index) => (row, index)), item => Assert.Equal(item.index % 2 == 0, item.row.Plays > 0));

        var few = PersonalMixRules.Select("daily-1", rows.Take(100).Concat(rows.TakeLast(5)).ToArray(), Now, [], draw: Draw());
        Assert.Equal(30, few.Count);
        var places = few.Select((row, index) => (row, index)).Where(item => item.row.Plays == 0).Select(item => item.index).ToArray();
        Assert.All(places.Zip(places.Skip(1)), pair => Assert.InRange(pair.Second - pair.First, 5, 7));
    }

    [Fact]
    public void Blend_rests_songs_played_in_the_last_days_until_nothing_else_is_left()
    {
        var recent = Enumerable.Range(1, 30).Select(id => Row(id, 500, age: 1)).ToArray();
        var rested = Enumerable.Range(100, 30).Select(id => Row(id, 1, age: 20)).ToArray();
        Assert.All(PersonalMixRules.Select("daily-1", [.. recent, .. rested], Now, [], draw: Draw()), row => Assert.Equal(1, row.Plays));
        var partial = PersonalMixRules.Select("daily-1", [.. recent, .. rested.Take(5)], Now, [], draw: Draw());
        Assert.Equal(25, partial.Count);
        Assert.Equal(5, partial.Count(row => row.Plays == 1));
    }

    [Fact]
    public void Blend_made_again_on_its_day_keeps_its_songs_and_fills_the_gaps()
    {
        var rows = Enumerable.Range(1, 200).Select(id => Row(id, id <= 100 ? 5 : 0)).ToArray();
        var made = Ids(PersonalMixRules.Select("daily-1", rows, Now, [], draw: Draw()));
        // Two of them have been played since, and one was marked Less.
        var later = rows.Select(row => row.Song.Id == made[0] ? row with { Less = true }
            : row.Song.Id == made[1] || row.Song.Id == made[2] ? row with { Plays = row.Plays + 1, LastPlayed = Now } : row).ToArray();
        var again = Ids(PersonalMixRules.Select("daily-1", later, Now.AddHours(4), [], draw: Draw(keep: made)));
        Assert.Equal(made[1..], again[..49]);
        Assert.Equal(50, again.Length);
        Assert.DoesNotContain(made[0], again);
    }

    [Fact]
    public void Uncharted_lets_the_played_artists_take_turns_and_another_one_starts_each_week()
    {
        var rows = Enumerable.Range(0, 60).Select(id => Row(id) with { RelatedTo = "Big" })
            .Concat(Enumerable.Range(100, 60).Select(id => Row(id) with { RelatedTo = "Seed " + id % 6 })).ToArray();
        var first = PersonalMixRules.Select("discover-weekly", rows, Now, [], draw: Draw(week: 0));
        Assert.Equal(50, first.Count);
        Assert.All(first.GroupBy(row => row.RelatedTo), group => Assert.InRange(group.Count(), 5, PersonalMixRules.SeedShare));
        Assert.Equal(7, first.Take(7).Select(row => row.RelatedTo).Distinct().Count());
        Assert.Equal(7, Enumerable.Range(0, 7).Select(week => PersonalMixRules.Select("discover-weekly", rows, Now, [], draw: Draw(week: week))[0].RelatedTo).Distinct().Count());
        // One played artist alone still fills the mix.
        Assert.Equal(50, PersonalMixRules.Select("discover-weekly", rows.Take(60).ToArray(), Now, [], draw: Draw()).Count);
    }

    [Fact]
    public void Uncharted_repeats_an_older_pick_only_to_fill_a_gap_the_oldest_first()
    {
        var rows = Enumerable.Range(1, 60).Select(id => Row(id) with { RelatedTo = "Seed" }).ToArray();
        var offered = Enumerable.Range(1, 20).ToDictionary(id => id.ToString("D3"), id => Now.AddDays(-20 - id));
        var selected = Ids(PersonalMixRules.Select("discover-weekly", rows, Now, [], draw: Draw(offered: offered)));
        Assert.Equal(50, selected.Length);
        Assert.DoesNotContain(selected[..40], offered.ContainsKey);
        Assert.Equal(["020", "019", "018", "017", "016", "015", "014", "013", "012", "011"], selected[40..]);
    }

    [Fact]
    public void Moods_put_songs_that_carry_the_mood_before_songs_that_only_share_a_style()
    {
        MixCandidate Tagged(int id, string tag, double weight, int plays, bool local) =>
            Row(id, plays, local: local) with { Tags = new Dictionary<string, double> { [tag] = weight } };
        var rows = new[] { Tagged(1, "folk", 1, 90, true), Tagged(2, "mellow", .4, 2, false), Tagged(3, "chill", .4, 8, false), Tagged(4, "calm", 1, 1, true) };
        var pool = PersonalMixMoods.Qualify("chill", rows, new Dictionary<string, allstarr.Core.AudioMuse.AudioMuseScores>());
        Assert.Equal(["004", "003", "002", "001"], Ids(PersonalMixRules.Select("chill", pool, Now, [])));
    }
}
