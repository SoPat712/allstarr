using System.Text;
using allstarr.Core.ClientApi;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Matching;
using allstarr.Services.Common;
using CsCheck;

namespace allstarr.Tests.PropertyBased;

public sealed class TextFoldingProperties
{
    // Every normalizer that folds accents for comparison or search.
    private static readonly string[] Normalizers =
    [
        nameof(FuzzyMatcher.NormalizeForMatching), "TrackMatchReview", "ServiceLyrics", "LibraryTitle", "LyricsMatcher",
        nameof(UnicodeText.FoldWords)
    ];

    private static string Fold(string normalizer, string value) => normalizer switch
    {
        nameof(FuzzyMatcher.NormalizeForMatching) => FuzzyMatcher.NormalizeForMatching(value),
        "TrackMatchReview" => TrackMatchReviewSearch.Normalize(value),
        "ServiceLyrics" => V2ServiceLyricsSearch.Normalize(value),
        "LibraryTitle" => MatchLibrarySearch.NormalizeTitle(value),
        "LyricsMatcher" => LyricsSearchMatcher.Normalize(value),
        nameof(UnicodeText.FoldWords) => UnicodeText.FoldWords(value),
        _ => throw new ArgumentOutOfRangeException(nameof(normalizer))
    };

    [Theory]
    [InlineData("Beyoncé", "beyonce")]
    [InlineData("Mötley Crüe", "motley crue")]
    [InlineData("Simon & Garfunkel", "simon and garfunkel")]
    [InlineData("AC/DC", "acdc")]
    [InlineData("Guns N' Roses", "guns n roses")]
    [InlineData("Spider‐Man", "spider man")]
    [InlineData("Ελλάδα", "ελλαδα")]
    [InlineData("Пачка сигарет", "пачка сигарет")]
    public void NormalizeForMatching_KeepsItsLatinGreekAndCyrillicResults(string value, string expected) =>
        Assert.Equal(expected, FuzzyMatcher.NormalizeForMatching(value));

    [Fact]
    public void SearchNormalizers_KeepTheirLatinResults()
    {
        Assert.Equal("simon and garfunkel mrs robinson", TrackMatchReviewSearch.Normalize("Simon & Garfunkel: Mrs. Robinson"));
        Assert.Equal("beyonce", TrackMatchReviewSearch.Normalize("Beyoncé"));
        Assert.Equal("cafe del mar", V2ServiceLyricsSearch.Normalize("Café del Mar!"));
        Assert.Equal("don t stop me now", V2ServiceLyricsSearch.Normalize("Don't Stop Me Now"));
        Assert.Equal("Senorita", MatchLibrarySearch.NormalizeTitle("Señorita"));
        Assert.Equal("Simon and Garfunkel", MatchLibrarySearch.NormalizeTitle("Simon & Garfunkel"));
        Assert.Equal("ca plane pour moi", LyricsSearchMatcher.Normalize("Ça plane pour moi"));
        Assert.Equal("dont stop", LyricsSearchMatcher.Normalize("Don't Stop"));
        Assert.Equal("istanbul", UnicodeText.FoldWords("İstanbul"));
        Assert.Equal("a and b", UnicodeText.FoldWords("a&b", ampersandAsAnd: true));
    }

    // Each pair differs only by a vowel sign, a virama, a tone mark or a voicing mark, which are letters of their
    // script rather than optional accents.
    [Theory]
    [InlineData("कम", "कमी")] // Hindi: less / shortage (spacing vowel sign)
    [InlineData("कल", "कुल")] // Hindi: tomorrow / total (non-spacing vowel sign)
    [InlineData("दिल", "दल")] // Hindi: heart / party
    [InlineData("কল", "কুল")] // Bengali
    [InlineData("কম", "কমে")] // Bengali
    [InlineData("கல்", "கல")] // Tamil: virama
    [InlineData("கிளி", "களி")] // Tamil
    [InlineData("ไก่", "ไก")] // Thai: tone mark
    [InlineData("ป่า", "ปา")] // Thai: forest / throw
    [InlineData("ดี", "ด")] // Thai: vowel above
    [InlineData("が", "か")] // Japanese: voicing mark
    public void ScriptVowelSigns_KeepWordsApart(string left, string right)
    {
        foreach (var normalizer in Normalizers)
        {
            var (a, b) = (Fold(normalizer, left), Fold(normalizer, right));
            Assert.NotEqual(a, b);
            Assert.NotEqual("", a);
            Assert.Equal(a, Fold(normalizer, a));
        }
    }

    [Fact]
    public void LettersAndSigns_KeepsVowelSignsAndDropsAccentsAndPunctuation()
    {
        Assert.Equal("कमी", UnicodeText.LettersAndSigns("कमी!"));
        Assert.NotEqual(UnicodeText.LettersAndSigns("कम"), UnicodeText.LettersAndSigns("कमी"));
        Assert.Equal("Beyonce", UnicodeText.LettersAndSigns("Beyonce\u0301 "));
        Assert.Equal("ACDC", UnicodeText.LettersAndSigns("AC/DC"));
    }

    private static readonly (string Consonants, int[] Signs)[] Scripts =
    [
        ("कखगघचछजझटठडढणतथदधनपफबभमयरलवशषसह", [0x093E, 0x093F, 0x0940, 0x0941, 0x0942, 0x0947, 0x0948, 0x094B, 0x094C, 0x0902, 0x094D]),
        ("কখগঘচছজঝটঠডঢণতথদধনপফবভমযরলশষসহ", [0x09BE, 0x09BF, 0x09C0, 0x09C1, 0x09C2, 0x09C7, 0x09C8, 0x09CB, 0x09CC, 0x09CD, 0x0982]),
        ("கஙசஞடணதநபமயரலவழளறன", [0x0BBE, 0x0BBF, 0x0BC0, 0x0BC1, 0x0BC2, 0x0BC6, 0x0BC7, 0x0BC8, 0x0BCA, 0x0BCB, 0x0BCC, 0x0BCD]),
        ("กขคงจฉชซญดตถทธนบปผพฟภมยรลวศษสหอฮ", [0x0E31, 0x0E34, 0x0E35, 0x0E36, 0x0E37, 0x0E38, 0x0E39, 0x0E48, 0x0E49, 0x0E4A, 0x0E4B])
    ];

    // Syllables of one consonant and at most one sign; the word without one of its signs is a different word.
    private static readonly Gen<(string Word, string Without)> SignedWords =
        Gen.Int[0, Scripts.Length - 1].SelectMany(script =>
            Gen.Select(Gen.Int[0, Scripts[script].Consonants.Length - 1], Gen.Int[-1, Scripts[script].Signs.Length - 1]).Array[1, 4]
                .SelectMany(syllables => Gen.Int[0, syllables.Length - 1].Select(pick =>
                {
                    // The picked syllable always carries a sign, which the second word leaves out.
                    int SignOf(int index) => index == pick ? Math.Max(0, syllables[index].Item2) : syllables[index].Item2;
                    string Build(bool dropPicked) => string.Concat(syllables.Select((syllable, index) =>
                        Scripts[script].Consonants[syllable.Item1] +
                        (SignOf(index) < 0 || dropPicked && index == pick ? "" : char.ConvertFromUtf32(Scripts[script].Signs[SignOf(index)]))));
                    return (Build(false), Build(true));
                })));

    [Fact]
    public void GeneratedVowelSigns_KeepWordsApart()
    {
        SignedWords.Sample(pair =>
        {
            foreach (var normalizer in Normalizers)
                Assert.NotEqual(Fold(normalizer, pair.Word), Fold(normalizer, pair.Without));
        }, iter: MusicText.Iterations, threads: MusicText.Threads, print: pair => Escape(pair.Word) + " / " + Escape(pair.Without));
    }

    private static readonly string[] CombiningMarks = ["́", "̀", "̈", "̃", "̊", "̧", "̌"];

    [Fact]
    public void AccentedLatin_StillFolds()
    {
        var words = MusicText.Words.Where(word => word.All(char.IsAsciiLetter)).ToArray();
        Gen.Select(Gen.OneOf(words).Array[1, 5], Gen.OneOf(CombiningMarks), Gen.Int[0, 1000]).Sample((picked, mark, pick) =>
        {
            var plain = string.Join(' ', picked);
            var letters = Enumerable.Range(0, plain.Length).Where(index => char.IsAsciiLetter(plain[index])).ToArray();
            var accented = plain.Insert(letters[pick % letters.Length] + 1, mark);
            foreach (var normalizer in new[] { "TrackMatchReview", "ServiceLyrics", "LyricsMatcher", nameof(UnicodeText.FoldWords) })
                Assert.Equal(Fold(normalizer, plain), Fold(normalizer, accented));
            Assert.Equal(plain, UnicodeText.FoldAccents(UnicodeText.Normalize(accented, NormalizationForm.FormC)));
        }, iter: MusicText.Iterations, threads: MusicText.Threads);
    }

    [Fact]
    public void FoldWords_IsTotalIdempotentAndPlain()
    {
        Gen.Frequency<string>((6, MusicText.Name), (2, MusicText.Metadata), (2, MusicText.AnyText)).Sample(value =>
        {
            var folded = UnicodeText.FoldWords(value, ampersandAsAnd: true);
            Assert.Equal(folded, UnicodeText.FoldWords(folded, ampersandAsAnd: true));
            Assert.True(MusicText.IsWellFormed(folded));
            Assert.Equal(folded.Trim(), folded);
            Assert.DoesNotContain("  ", folded, StringComparison.Ordinal);
        }, iter: MusicText.Iterations, threads: MusicText.Threads);
    }

    private static string Escape(string value) => string.Concat(value.EnumerateRunes().Select(rune => $"\\u{rune.Value:X4}"));
}
