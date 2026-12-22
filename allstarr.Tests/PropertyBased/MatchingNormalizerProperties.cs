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

    // Plain ASCII text takes a shorter way through the same rules.
    [Fact]
    public void NormalizeForMatching_GivesAsciiTextTheSameAnswerOnBothWays()
    {
        var ascii = Gen.Char['\0', '\x7F'].Array[0, 40].Select(characters => new string(characters));
        var wordy = Gen.OneOf("a", "B", "4", "0", "7", "$", "&", "-", "_", " ", "  ", "'", "(", ".", "K1ng", "Ke$ha", "AC/DC", "1975")
            .Array[0, 14].Select(string.Concat);
        Gen.Frequency<string>((2, wordy), (1, ascii), (2, MusicText.Name)).Sample(value =>
        {
            var plain = new string(value.Where(char.IsAscii).ToArray());
            if (string.IsNullOrWhiteSpace(plain)) return;
            Assert.Equal(FuzzyMatcher.NormalizeAnyForMatching(plain), FuzzyMatcher.NormalizeForMatching(plain));
        }, iter: MusicText.Iterations, threads: MusicText.Threads);
        var longText = string.Join('&', Enumerable.Repeat("Sm00th - 0perator_", 60));
        Assert.Equal(FuzzyMatcher.NormalizeAnyForMatching(longText), FuzzyMatcher.NormalizeForMatching(longText));
    }

    // A title without a note or credit skips the expressions that look for one. A star in front is dropped before
    // anything else and isn't ASCII, so a starred title goes the whole way.
    [Fact]
    public void TitlesWithoutNotes_GetTheAnswerTheWholeWayGives()
    {
        var title = Gen.OneOf(MusicText.Words).Array[1, 5].Select(words => string.Join(' ', words));
        var noted = Gen.Select(title, Gen.OneOf(" (Live)", " - Remastered 2011", " feat. Garden", " with Jude", " [Deluxe]", " (from Ring)", "", "", ""),
            (name, note) => name + note);
        Gen.Select(Gen.OneOf(noted, Input), Gen.OneOf(noted, Input), title, title).Sample((left, right, artist, other) =>
        {
            var (plain, second) = (left.Trim(), right.Trim());
            if (plain.Length == 0 || second.Length == 0) return;
            Assert.Equal(FuzzyMatcher.StripDecorators("⭐" + plain), FuzzyMatcher.StripDecorators(plain));
            Assert.Equal(FuzzyMatcher.StripDecorators("⭐" + plain, artist, true), FuzzyMatcher.StripDecorators(plain, artist, true));
            Assert.Equal(FuzzyMatcher.NormalizeTitleForMatching("⭐" + plain, artist, other), FuzzyMatcher.NormalizeTitleForMatching(plain, artist, other));
            Assert.Equal(FuzzyMatcher.TitleAnnotationsMatch("⭐" + plain, artist, "⭐" + second, other),
                FuzzyMatcher.TitleAnnotationsMatch(plain, artist, second, other));
        }, iter: MusicText.Iterations, threads: MusicText.Threads);
    }

    [Theory]
    [InlineData("Simon", "Simon")]
    [InlineData(" Alexandra ", "Alexandra")]
    [InlineData("Lil Nas X", "Lil Nas")]
    [InlineData("Florence AND The Machine", "Florence|The Machine")]
    [InlineData("Jay-Z × Linkin Park;Dre", "Jay-Z|Linkin Park|Dre")]
    [InlineData("Swifty Withers", "Swifty Withers")]
    public void CreditsAreSplitOnlyAtSeparators(string credit, string expected) =>
        Assert.Equal(expected.Split('|'), FuzzyMatcher.SplitCredits(credit));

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
