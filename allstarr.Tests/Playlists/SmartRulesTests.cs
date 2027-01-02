using System.Text.Json;
using allstarr.Core.Playlists.Smart;
using allstarr.Models.Domain;

namespace allstarr.Tests;

public sealed class SmartRulesTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-07T12:00:00Z");

    private static SmartCriteria Parse(string json) => SmartRules.Parse(JsonDocument.Parse(json).RootElement);

    private static SmartSong Song(string title = "Song", string artist = "Artist", int plays = 0, DateTimeOffset? lastPlayed = null,
        bool loved = false, int? year = null, string[]? genres = null, DateTimeOffset? added = null, string source = "library", string album = "Album") =>
        new(new Song { Id = title, Title = title, Artist = artist, Album = album, Duration = 200, IsLocal = source == "library" }, source, null,
            genres ?? [], year, added, plays, lastPlayed, loved, loved ? Now.AddDays(-1) : null, null,
            allstarr.Services.Common.FuzzyMatcher.RecordingVersionTags(title).ToArray())
        { Keys = [title] };

    private static bool Matches(string rules, SmartSong song) =>
        SmartRuleEvaluator.Matches(Parse(rules), song, new(Now, new Dictionary<string, IReadOnlySet<string>>()));

    [Fact]
    public void NavidromeRulesReadWithItsFieldSpellingsAndWriteBackInOneShape()
    {
        var criteria = Parse("""{"all":[{"is":{"loved":true}},{"notInTheLast":{"lastplayed":90}},{"any":[{"contains":{"albumartist":"Bowie"}},{"gt":{"playcount":3}}]}]}""");

        var written = SmartRules.ToJson(criteria).ToJsonString();

        Assert.Equal("""{"all":[{"is":{"loved":true}},{"notInTheLast":{"lastPlayed":90}},{"any":[{"contains":{"albumArtist":"Bowie"}},{"gt":{"playCount":3}}]}]}""", written);
        Assert.Equal(written, SmartRules.ToJson(Parse(written)).ToJsonString());
    }

    [Theory]
    [InlineData("""{"is":{"loved":true}}""", "Rules start with")]
    [InlineData("""{"all":[]}""", "Add at least one rule")]
    [InlineData("""{"all":[{"is":{"mood":"happy"}}]}""", "Unknown field")]
    [InlineData("""{"all":[{"gt":{"title":"a"}}]}""", "can't use")]
    [InlineData("""{"all":[{"inTheLast":{"lastPlayed":1.5}}]}""", "whole number of days")]
    [InlineData("""{"all":[{"before":{"dateAdded":"last week"}}]}""", "YYYY-MM-DD")]
    [InlineData("""{"all":[{"after":{"dateAdded":"9999-12-31"}}]}""", "YYYY-MM-DD")]
    [InlineData("""{"all":[{"inPlaylist":{"name":"x"}}]}""", "names a playlist")]
    [InlineData("""{"all":[{"is":{"loved":true},"isNot":{"loved":false}}]}""", "exactly one")]
    public void InvalidRulesAreRefusedWithAReasonAListenerCanAct(string rules, string reason)
    {
        var error = Assert.Throws<ArgumentException>(() => Parse(rules));
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RulesBeyondTheLimitsAreRefused()
    {
        var many = string.Join(',', Enumerable.Repeat("""{"gt":{"year":1}}""", SmartRules.MaximumConditions + 1));
        Assert.Throws<ArgumentException>(() => Parse($$"""{"all":[{{many}}]}"""));
        var deep = string.Concat(Enumerable.Repeat("""{"all":[""", SmartRules.MaximumDepth + 1)) + """{"gt":{"year":1}}""" +
            string.Concat(Enumerable.Repeat("]}", SmartRules.MaximumDepth + 1));
        Assert.Throws<ArgumentException>(() => Parse(deep));
    }

    [Fact]
    public void ASongNeverPlayedCountsAsNotPlayedLatelyButNotAsPlayedLately()
    {
        const string forgotten = """{"all":[{"is":{"loved":true}},{"notInTheLast":{"lastPlayed":90}}]}""";
        Assert.True(Matches(forgotten, Song(loved: true)));
        Assert.True(Matches(forgotten, Song(loved: true, plays: 4, lastPlayed: Now.AddDays(-120))));
        Assert.False(Matches(forgotten, Song(loved: true, plays: 4, lastPlayed: Now.AddDays(-10))));
        Assert.False(Matches(forgotten, Song(plays: 4, lastPlayed: Now.AddDays(-120))));
        Assert.False(Matches("""{"all":[{"inTheLast":{"lastPlayed":30}}]}""", Song()));
    }

    [Fact]
    public void GenreYearAndVersionRulesTestEachGenreAndLeaveSongsWithoutTheFactOut()
    {
        const string oldRock = """{"all":[{"is":{"genre":"rock"}},{"lt":{"year":1990}},{"isNot":{"version":"live"}}]}""";
        Assert.True(Matches(oldRock, Song(year: 1979, genres: ["Punk", "Rock"])));
        Assert.False(Matches(oldRock, Song(year: 1991, genres: ["Rock"])));
        Assert.False(Matches(oldRock, Song(year: null, genres: ["Rock"])));
        Assert.False(Matches(oldRock, Song(title: "Heroes (Live at the Hall)", year: 1979, genres: ["Rock"])));
        Assert.True(Matches("""{"all":[{"isNot":{"genre":"jazz"}}]}""", Song()));
        Assert.True(Matches("""{"all":[{"inTheRange":{"year":[1990,1980]}}]}""", Song(year: 1985)));
    }

    [Fact]
    public void DatesCountWholeDaysAndAddedThisMonthUsesTheLastDays()
    {
        Assert.True(Matches("""{"all":[{"after":{"dateAdded":"2026-12-01"}}]}""", Song(added: DateTimeOffset.Parse("2026-12-02T00:00:00Z"))));
        Assert.False(Matches("""{"all":[{"after":{"dateAdded":"2026-12-01"}}]}""", Song(added: DateTimeOffset.Parse("2026-12-01T23:00:00Z"))));
        Assert.True(Matches("""{"all":[{"inTheRange":{"dateAdded":["2026-12-01","2026-12-01"]}}]}""", Song(added: DateTimeOffset.Parse("2026-12-01T23:00:00Z"))));
        Assert.True(Matches("""{"all":[{"inTheLast":{"dateAdded":30}}]}""", Song(added: Now.AddDays(-6))));
    }

    [Fact]
    public void ArtistAndSourceRulesCombineInAnyGroups()
    {
        const string rules = """{"all":[{"any":[{"is":{"artist":"Nina Simone"}},{"is":{"artist":"Miles Davis"}}]},{"is":{"source":"library"}}]}""";
        Assert.True(Matches(rules, Song(artist: "Miles Davis")));
        Assert.False(Matches(rules, Song(artist: "Miles Davis", source: "deezer")));
        Assert.False(Matches(rules, Song(artist: "Chet Baker")));
    }

    [Theory]
    [InlineData("Drake feat. Rihanna", "Drake", true)]
    [InlineData("Drake feat. Rihanna", "rihanna", true)]
    [InlineData("Drake feat. Rihanna", "Drake feat. Rihanna", true)]
    [InlineData("Earth, Wind & Fire", "Earth, Wind & Fire", true)]
    [InlineData("Drake Bell", "Drake", false)]
    public void AnArtistRuleCountsTheSongsTheyAreAGuestOn(string credit, string artist, bool counts)
    {
        Assert.Equal(counts, Matches($$$"""{"all":[{"is":{"artist":"{{{artist}}}"}}]}""", Song(artist: credit)));
        Assert.Equal(!counts, Matches($$$"""{"all":[{"isNot":{"artist":"{{{artist}}}"}}]}""", Song(artist: credit)));
    }

    [Fact]
    public void PlaylistRulesUseTheNamedPlaylistsSongs()
    {
        var criteria = Parse("""{"all":[{"notInPlaylist":{"id":"sp_00000000000000000000000000000001"}}]}""");
        var evaluation = new SmartEvaluation(Now, new Dictionary<string, IReadOnlySet<string>>
        { ["sp_00000000000000000000000000000001"] = new HashSet<string> { "Kept" } });
        Assert.False(SmartRuleEvaluator.Matches(criteria, Song(title: "Kept"), evaluation));
        Assert.True(SmartRuleEvaluator.Matches(criteria, Song(title: "Other"), evaluation));
    }

    [Fact]
    public void SortsPutMissingValuesLastAndRandomStaysTheSameForOneSeed()
    {
        var songs = new[] { Song(title: "A", plays: 2), Song(title: "B", plays: 9), Song(title: "C", year: 2001), Song(title: "D", year: 1999) };
        Assert.Equal(["B", "A", "C", "D"], SmartRuleEvaluator.Order(songs, SmartRules.Sort("-playCount", null), "x").Select(song => song.Song.Id));
        Assert.Equal(["D", "C", "A", "B"], SmartRuleEvaluator.Order(songs, SmartRules.Sort("year", "asc"), "x").Select(song => song.Song.Id));
        var once = SmartRuleEvaluator.Order(songs, SmartRules.Sort("random", null), "day-1").Select(song => song.Song.Id).ToArray();
        Assert.Equal(once, SmartRuleEvaluator.Order(songs.Reverse(), SmartRules.Sort("random", null), "day-1").Select(song => song.Song.Id));
        Assert.Throws<ArgumentException>(() => SmartRules.Sort("genre", null));
        Assert.Throws<ArgumentException>(() => SmartRules.Sort("title", "sideways"));
    }

    [Fact]
    public void DescriptionsReadAsASentence()
    {
        Assert.Equal("Hearted, and last played not in the last 90 days",
            SmartRules.Describe(Parse("""{"all":[{"is":{"loved":true}},{"notInTheLast":{"lastPlayed":90}}]}""")));
        Assert.Equal("Genre is \"rock\", and year under 1990, and (artist is \"Nina Simone\", or from your library)",
            SmartRules.Describe(Parse("""{"all":[{"is":{"genre":"rock"}},{"lt":{"year":1990}},{"any":[{"is":{"artist":"Nina Simone"}},{"is":{"source":"library"}}]}]}""")));
    }
}
