using allstarr.Core.Music;

namespace allstarr.Tests;

public sealed class ArtistSpreadTests
{
    private static string Order(string ranked, params string[] before) =>
        string.Concat(ArtistSpread.Order(ranked.Select(letter => letter.ToString()).ToArray(), item => item, before));

    [Theory]
    [InlineData("abcabc", "abcabc")]
    [InlineData("aabbcc", "abacbc")]
    [InlineData("aaab", "abaa")]
    [InlineData("aaaa", "aaaa")]
    [InlineData("", "")]
    public void Moves_songs_only_as_far_as_the_next_artist(string ranked, string expected) => Assert.Equal(expected, Order(ranked));

    [Fact]
    public void Goes_on_after_the_songs_already_played()
    {
        Assert.Equal("bacd", Order("abcd", "a"));
        Assert.Equal("bcdea", Order("abcde", "a", "a", "a"));
    }

    [Fact]
    public void Guests_and_spelling_do_not_make_another_artist() =>
        Assert.Equal(["Artist", "Other", "ARTIST feat. Guest", "Third"],
            ArtistSpread.Order(["Artist", "ARTIST feat. Guest", "Other", "Third"], item => item));

    [Fact]
    public void A_favourite_does_not_pile_up_at_the_end()
    {
        var ranked = Enumerable.Repeat("a", 20).Concat(Enumerable.Range(0, 30).Select(index => "artist " + index)).ToArray();
        var order = ArtistSpread.Order(ranked, item => item);
        Assert.Equal(ranked.Order(), order.Order());
        Assert.DoesNotContain(order.Zip(order.Skip(1)), pair => pair.First == pair.Second);
    }
}
