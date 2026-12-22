using System.Globalization;
using System.Text;

namespace allstarr.Services.Common;

public static class UnicodeText
{
    /// <summary>
    /// Normalizes text that may not be valid Unicode. string.Normalize refuses a whole string for one code point it
    /// cannot normalize, such as the U+FFFE a UTF-16 tag read with the wrong byte order begins with, or an unpaired
    /// surrogate. Such text is normalized a code point at a time and each refused code point becomes
    /// <paramref name="replacement"/>.
    /// </summary>
    public static string Normalize(string value, NormalizationForm form, string replacement = "�")
    {
        try
        {
            return value.Normalize(form);
        }
        catch (ArgumentException)
        {
            var builder = new StringBuilder(value.Length);
            foreach (var rune in value.EnumerateRunes())
            {
                try
                {
                    builder.Append(rune.ToString().Normalize(form));
                }
                catch (ArgumentException)
                {
                    builder.Append(replacement);
                }
            }

            return builder.ToString();
        }
    }

    /// <summary>
    /// Removes the accents that ordinary spelling may leave out, so "Beyoncé" and "Beyonce" fold together: the combining
    /// diacritics of Latin, Greek and Cyrillic letters, and the optional vowel points of Hebrew and Arabic. Marks that
    /// are letters of their script stay, such as Devanagari, Bengali and Tamil vowel signs, Thai vowels and tone
    /// marks and the kana voicing marks, so "कम" and "कमी" or "か" and "が" stay different. The result is composed (NFC).
    /// </summary>
    public static string FoldAccents(string value)
    {
        if (Ascii.IsValid(value)) return value;
        var decomposed = Normalize(value, NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var rune in decomposed.EnumerateRunes())
            if (!IsOptionalMark(rune)) builder.Append(rune.ToString());
        return Normalize(builder.ToString(), NormalizationForm.FormC);
    }

    /// <summary>A combining mark <see cref="FoldAccents"/> removes.</summary>
    public static bool IsOptionalMark(Rune rune) =>
        Rune.GetUnicodeCategory(rune) == UnicodeCategory.NonSpacingMark && rune.Value is
            >= 0x0300 and <= 0x036F or // combining diacritical marks
            >= 0x0483 and <= 0x0487 or // Cyrillic titlo and breathings
            >= 0x0591 and <= 0x05C7 or // Hebrew cantillation and vowel points
            >= 0x0610 and <= 0x061A or >= 0x064B and <= 0x065F or 0x0670 or // Arabic vowel marks
            >= 0x1AB0 and <= 0x1AFF or // combining diacritical marks extended
            >= 0x1DC0 and <= 0x1DFF or // combining diacritical marks supplement
            >= 0x20D0 and <= 0x20FF or // combining marks for symbols
            >= 0xFE20 and <= 0xFE2F; // combining half marks

    /// <summary>
    /// A letter, a digit, or a mark that belongs to the word it follows (a vowel sign), as opposed to the spaces and
    /// punctuation that separate words.
    /// </summary>
    public static bool IsWordRune(Rune rune) => Rune.IsLetterOrDigit(rune) ||
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;

    /// <summary>
    /// Only the letters, digits and vowel signs of <paramref name="value"/>, with no spaces, punctuation or optional
    /// accents left as separate marks; for comparing names that may be spaced or punctuated differently.
    /// </summary>
    public static string LettersAndSigns(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
            if (IsWordRune(rune) && !IsOptionalMark(rune)) builder.Append(rune.ToString());
        return builder.ToString();
    }

    /// <summary>
    /// Search text folded for comparison: accents removed (<see cref="FoldAccents"/>), lowercase, and every run of
    /// characters that is not part of a word turned into one space. With <paramref name="ampersandAsAnd"/>, "&amp;"
    /// reads as the word "and".
    /// </summary>
    public static string FoldWords(string value, bool ampersandAsAnd = false)
    {
        var builder = new StringBuilder(value.Length);
        var space = false;
        foreach (var rune in FoldAccents(value).EnumerateRunes())
        {
            if (ampersandAsAnd && rune.Value == '&')
            {
                space = true;
                AppendWord(builder, "and", ref space);
                space = true;
            }
            else if (IsWordRune(rune)) AppendWord(builder, Rune.ToLowerInvariant(rune).ToString(), ref space);
            else space = true;
        }
        return builder.ToString();
    }

    private static void AppendWord(StringBuilder builder, string text, ref bool space)
    {
        if (space && builder.Length > 0) builder.Append(' ');
        space = false;
        builder.Append(text);
    }
}
