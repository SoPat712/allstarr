using System.Text;
using CsCheck;

namespace allstarr.Tests.PropertyBased;

/// <summary>
/// Generators for the text that reaches Allstarr from tags, services and file names: ordinary titles and names,
/// world scripts, emoji and combining marks, and pieces that look like secrets, paths or reserved names but are
/// only names. Each property samples <see cref="Iterations"/> cases on <see cref="Threads"/> threads. A failure
/// prints the smallest failing case and a seed: set the CsCheck_Seed environment variable to that seed to replay
/// it, or CsCheck_Iter to sample more cases.
/// </summary>
internal static class MusicText
{
    internal static readonly long Iterations =
        long.TryParse(Environment.GetEnvironmentVariable("CsCheck_Iter"), out var iterations) && iterations > 0 ? iterations : 400;

    internal const int Threads = 2;

    internal static readonly string[] Words =
    [
        "Love", "of", "the", "Curse", "Ring", "Garden", "Midnight", "City", "Hey", "Jude", "Don't", "Stop", "Me",
        "Now", "Bohemian", "Rhapsody", "Smells", "Like", "Teen", "Spirit", "Paranoid", "Android", "Tokyo", "Drift",
        "Mr.", "Brightside", "St.", "Elsewhere", "Dr.", "Feelgood", "P.S.", "No.", "Op.", "Vol.", "Pt.", "II", "47",
        "1999", "2011", "Live", "Acoustic", "Remix", "Remastered", "Deluxe", "Edition", "feat.", "ft.", "with",
        "Monkey", "Keys", "Earliest", "Yearly", "Clearly", "Bob", "Marley", "Charlotte", "Early", "Pearl", "Jam",
        "Apple", "Music", "Session", "Private", "Authorization", "Credential", "Cookie", "Monster", "Secret", "Token",
        "Password", "Key", "Bearer", "Passphrase", "Unknown"
    ];

    internal static readonly string[] WorldText =
    [
        "Beyoncé", "Sigur Rós", "Mötley Crüe", "Björk", "Café del Mar", "Señorita", "Ça plane pour moi", "Für Elise",
        "夜に駆ける", "東京", "紅蓮華", "Пачка сигарет", "Кино", "שלום", "مرحبا", "आवारा हूँ", "दिल", "தமிழ்",
        "방탄소년단", "Ελλάδα", "İstanbul", "Straße", "ﬁve", "Ⅻ", "№ 5", "½", "🎵", "❤️", "👩‍👩‍👧", "🇯🇵",
        "e\u0301", "A\u030A", "\u202Eevil", "zero\u200Bwidth", "no\u00A0break", "全角\u3000空白", "𝓑𝓮𝓪𝓻", "𝄞",
        "Ǆemal", "Ωmega", "ǅ", "￾swapped"
    ];

    // Names that look like a secret, a path or a reserved device but are only names.
    internal static readonly string[] Tricky =
    [
        "Bearer of the curse", "Ring Bearer", "Love = Secret", "1 + 1 = 2", "100%", "50% Off", "%20", "%2F", "%",
        "https://music.example.com/us/album/secret-garden/123?i=456", "https://www.example.test/watch?v=dQw4w9WgXcQ",
        "https://open.example.com/playlist/37i9dQZF1DX?si=abc123", "https://www.example.com/@artist", "Live @ Wembley",
        "user@example.com", "C:\\Music", "/etc/passwd", "../..", "..", ".", "...", "trailing.", "trailing ", "CON",
        "NUL", "AUX", "PRN", "COM1", "LPT9", "CON.flac", "nul.txt", "{title}", "%title%", "$if(", "#1", "[Explicit]",
        "(Live)", "- Remastered 2011", "(feat. Someone)", "session key", "api key", "sp dc", "Track 01.flac",
        "01 - Song.mp3", "Cover.jpg", "Who?", "Why*", "<Intro>", "A|B", "\"Quoted\"", "Tab\there", "Line\nbreak"
    ];

    // Glue between pieces: mostly a space, sometimes the punctuation titles use.
    private static readonly Gen<string> Glue = Gen.Frequency<string>(
        (40, Gen.Const(" ")),
        (6, Gen.OneOf(" - ", ": ", " & ", ", ", " (", ") ", " / ", " = ", "! ", "? ", " #", " + ")),
        (1, Gen.OneOf("-", "/", ".", "'", "_", "%", "\t")));

    private static readonly Gen<string> Number = Gen.Int[0, 2030].Select(value => value.ToString(System.Globalization.CultureInfo.InvariantCulture));

    // Any well-formed UTF-16 text: every code point except unpaired surrogates.
    internal static readonly Gen<string> AnyWellFormed = Gen.Int[0, 0x10FFFF]
        .Where(value => value is < 0xD800 or > 0xDFFF)
        .Select(value => new Rune(value).ToString())
        .Array[1, 8]
        .Select(string.Concat);

    // Any UTF-16 text, unpaired surrogates included.
    internal static readonly Gen<string> AnyText = Gen.Char.Array[0, 24].Select(characters => new string(characters));

    private static readonly Gen<string> Piece = Gen.Frequency<string>(
        (12, Gen.OneOf(Words)),
        (4, Gen.OneOf(WorldText)),
        (4, Gen.OneOf(Tricky)),
        (2, Number),
        (1, AnyWellFormed));

    /// <summary>A title, artist or album name: one to eight pieces joined by spaces and title punctuation.</summary>
    internal static readonly Gen<string> Name = Gen.Select(Piece, Gen.Select(Glue, Piece).Array[0, 7],
        (first, rest) => first + string.Concat(rest.Select(item => item.Item1 + item.Item2)));

    /// <summary>A name built only from plain words, short enough that no limit applies.</summary>
    internal static readonly Gen<string> PlainName = Gen.OneOf(Words).Array[1, 6].Select(words => string.Join(' ', words));

    internal static readonly Gen<string> Extension = Gen.OneOf("flac", "mp3", "m4a", "opus", "ogg", "wav", "aac");

    /// <summary>A library file path as a media server reports it.</summary>
    internal static readonly Gen<string> FilePath = Gen.Select(Name, Name, Name, Gen.Int[1, 99], Extension,
        (artist, album, title, track, extension) =>
            $"/music/{artist}/{album}/{track:00} - {title}.{extension}");

    /// <summary>Metadata text with unusual but real shapes, empty and whitespace values included.</summary>
    internal static readonly Gen<string> Metadata = Gen.Frequency<string>(
        (20, Name),
        (2, Gen.OneOf("", " ", "  ", "\t", ".", "..", "...", " .. ", "CON", "nul", "COM1", "LPT¹", "CONIN$")),
        (2, Gen.Select(Name, Gen.Int[2, 12], (name, times) => string.Concat(Enumerable.Repeat(name + " ", times)))),
        (1, Gen.OneOf("東京🎵", "क़ि", "𝓑", "e\u0301", "Ω").Select(piece => string.Concat(Enumerable.Repeat(piece, 150)))),
        (1, AnyWellFormed));

    internal static bool IsWellFormed(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsHighSurrogate(value[index]) && index + 1 < value.Length && char.IsLowSurrogate(value[index + 1]))
            {
                index++;
                continue;
            }

            if (char.IsSurrogate(value[index])) return false;
        }

        return true;
    }
}
