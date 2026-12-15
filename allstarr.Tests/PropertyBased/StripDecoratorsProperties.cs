using allstarr.Services.Common;
using CsCheck;

namespace allstarr.Tests.PropertyBased;

public sealed class StripDecoratorsProperties
{
    private static readonly Gen<string> Input = Gen.Frequency<string>(
        (6, MusicText.Name),
        (2, MusicText.Metadata),
        (2, MusicText.AnyText));

    [Fact]
    public void StripDecorators_NeverEmptiesATitleWithWords()
    {
        Gen.Select(Input, Input.Null()).Sample((title, artist) =>
        {
            var hasWords = title.EnumerateRunes().Any(System.Text.Rune.IsLetterOrDigit);
            foreach (var stripped in new[] { FuzzyMatcher.StripDecorators(title), FuzzyMatcher.StripDecorators(title, artist) })
            {
                Assert.Equal(stripped.Trim(), stripped);
                Assert.True(MusicText.IsWellFormed(stripped));
                if (hasWords) Assert.Contains(stripped.EnumerateRunes(), System.Text.Rune.IsLetterOrDigit);
            }
        }, iter: MusicText.Iterations, threads: MusicText.Threads);
    }

    [Fact]
    public void PlainTitles_KeepEveryWord()
    {
        // Words that are no decorator on their own; "with" only marks a credit inside brackets or after a dash.
        var words = MusicText.Words.Where(word => word is not ("feat." or "ft.")).ToArray();
        Gen.OneOf(words).Array[1, 6].Select(picked => string.Join(' ', picked)).Sample(title =>
            Assert.Equal(title, FuzzyMatcher.StripDecorators(title)),
            iter: MusicText.Iterations, threads: MusicText.Threads);
    }

    [Theory]
    [InlineData("Stay With Me")]
    [InlineData("Dancing With A Stranger")]
    [InlineData("Dancing with the Devil")]
    [InlineData("(Remastered)")]
    [InlineData("[Bonus Track]")]
    [InlineData("- Remastered 2011")]
    public void ShrunkTitles_KeepTheirWords(string title) => Assert.Equal(title, FuzzyMatcher.StripDecorators(title));

    [Theory]
    [InlineData("Song (feat. Guest)", "Song")]
    [InlineData("Song feat. Guest", "Song")]
    [InlineData("Song ft. Guest", "Song")]
    [InlineData("Song featuring Guest", "Song")]
    [InlineData("Song (with Guest)", "Song")]
    [InlineData("Song [with Guest]", "Song")]
    [InlineData("Song - with Guest", "Song")]
    [InlineData("Song - Remastered 2011", "Song")]
    [InlineData("Song (Remastered 2011)", "Song")]
    [InlineData("Song [Bonus Track]", "Song")]
    public void Decorators_AreStillRemoved(string title, string expected) => Assert.Equal(expected, FuzzyMatcher.StripDecorators(title));

    [Fact]
    public void AllDecoratorTitles_KeepDistinctKeys() =>
        Assert.NotEqual(
            FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.StripDecorators("(Remastered)")),
            FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.StripDecorators("[Bonus Track]")));

    [Fact]
    public void CreditedWith_IsStillRemovedWhenItNamesTheArtists()
    {
        Assert.Equal("Song", FuzzyMatcher.StripDecorators("Song with Guest", "Artist, Guest"));
        Assert.Equal("Stay With Me", FuzzyMatcher.StripDecorators("Stay With Me", "Sam Smith"));
    }
}
