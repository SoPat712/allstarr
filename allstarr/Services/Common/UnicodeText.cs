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
}
