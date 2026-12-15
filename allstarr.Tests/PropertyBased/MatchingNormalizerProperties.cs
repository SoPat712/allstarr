using System.Globalization;
using System.Text;
using allstarr.Core.Matching;
using allstarr.Services.Common;
using CsCheck;

namespace allstarr.Tests.PropertyBased;

public sealed class MatchingNormalizerProperties
{
    private static readonly Gen<string> Input = Gen.Frequency<string>(
        (6, MusicText.Name),
        (2, MusicText.Metadata),
        (2, MusicText.AnyText));

    private static readonly string[] CombiningMarks = ["́", "̀", "̈", "̃", "̊", "̧", "̌"];

    [Fact]
    public void NormalizeForMatching_IsTotalIdempotentAndPlain()
    {
        Input.Sample(value =>
        {
            var normalized = FuzzyMatcher.NormalizeForMatching(value);
            Assert.Equal(normalized, FuzzyMatcher.NormalizeForMatching(normalized));
            Assert.True(MusicText.IsWellFormed(normalized));
            Assert.Equal(normalized.Trim(), normalized);
            Assert.DoesNotContain("  ", normalized, StringComparison.Ordinal);
            Assert.Equal(normalized.ToLowerInvariant(), normalized);
        }, iter: MusicText.Iterations, threads: MusicText.Threads);
    }

    [Fact]
    public void NormalizeForMatching_IgnoresAccentsAndCase()
    {
        // The plain words are ASCII: letters such as the dotless i have no single case partner to compare with.
        Gen.Select(Gen.OneOf(MusicText.Words).Array[1, 5], Gen.OneOf(CombiningMarks), Gen.Int[0, 1000]).Sample((words, mark, pick) =>
        {
            var plain = string.Join(' ', words);
            var letters = Enumerable.Range(0, plain.Length).Where(index => char.IsAsciiLetter(plain[index])).ToArray();
            var accented = letters.Length == 0 ? plain : plain.Insert(letters[pick % letters.Length] + 1, mark);
            Assert.Equal(FuzzyMatcher.NormalizeForMatching(plain), FuzzyMatcher.NormalizeForMatching(accented));
            Assert.Equal(FuzzyMatcher.NormalizeForMatching(plain), FuzzyMatcher.NormalizeForMatching(plain.ToUpperInvariant()));
        }, iter: MusicText.Iterations, threads: MusicText.Threads);
    }

    [Fact]
    public void TitleAndAlbumNormalizers_AreTotalAndAlreadyNormal()
    {
        Gen.Select(Input, Input.Null()).Sample((title, artist) =>
        {
            var normalizedTitle = FuzzyMatcher.NormalizeTitleForMatching(title, artist);
            Assert.Equal(normalizedTitle, FuzzyMatcher.NormalizeForMatching(normalizedTitle));
            var album = FuzzyMatcher.NormalizeAlbumForMatching(title);
            Assert.Equal(album, FuzzyMatcher.NormalizeForMatching(album));
            _ = FuzzyMatcher.SearchQuery(title, artist);
            _ = FuzzyMatcher.RecordingVersionTags(title);
            _ = FuzzyMatcher.TitleAnnotationsMatch(title, artist, title, artist);
            if (!string.IsNullOrWhiteSpace(title)) Assert.Equal(100, FuzzyMatcher.CalculateSimilarity(title, title));
        }, iter: MusicText.Iterations, threads: MusicText.Threads);
    }

    [Fact]
    public void SearchNormalizers_AreTotalIdempotentAndPlain()
    {
        Input.Sample(value =>
        {
            var review = TrackMatchReviewSearch.Normalize(value);
            Assert.Equal(review, TrackMatchReviewSearch.Normalize(review));
            Assert.True(MusicText.IsWellFormed(review));
            var library = MatchLibrarySearch.NormalizeTitle(value);
            Assert.True(MusicText.IsWellFormed(library));
            Assert.All(library.EnumerateRunes(), rune => Assert.True(
                Rune.IsLetter(rune) || Rune.IsNumber(rune) || rune.Value == ' ' ||
                Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark,
                rune.ToString()));
        }, iter: MusicText.Iterations, threads: MusicText.Threads);
    }

    [Theory]
    [InlineData("\uD800")]
    [InlineData("Song \uDC00 Title")]
    [InlineData("Rhapsody ￾")]
    [InlineData("￿﷐ Title")]
    [InlineData("Beyoncé \uD83C")]
    public void InvalidCodePoints_DoNotThrow(string value)
    {
        Assert.Equal(FuzzyMatcher.NormalizeForMatching(value), FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.NormalizeForMatching(value)));
        _ = FuzzyMatcher.NormalizeTitleForMatching(value, value);
        _ = TrackMatchReviewSearch.Normalize(value);
        _ = MatchLibrarySearch.NormalizeTitle(value);
    }

    [Fact]
    public void ShrunkCapitalDottedI_NormalizesToLowercase()
    {
        Assert.Equal("secret tokyo istanbul pt ii", FuzzyMatcher.NormalizeForMatching("Secret Tokyo İstanbul Pt. II"));
        Assert.Equal(FuzzyMatcher.NormalizeForMatching("ISTANBUL"), FuzzyMatcher.NormalizeForMatching("İstanbul"));
    }
}
