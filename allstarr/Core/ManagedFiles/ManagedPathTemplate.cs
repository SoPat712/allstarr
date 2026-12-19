using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using allstarr.Services.Common;

namespace allstarr.Core.ManagedFiles;

public static partial class ManagedPathTemplate
{
    private static readonly HashSet<string> Supported = new(StringComparer.OrdinalIgnoreCase)
    {
        "title", "artist", "album", "albumArtist", "genre", "year", "track", "extension"
    };

    public static string Render(string template, ManagedTrackPathValues values)
    {
        if (string.IsNullOrWhiteSpace(template) || Path.IsPathRooted(template))
            throw new ArgumentException("The managed-file path template must be relative.", nameof(template));

        // Each token is replaced once, so a title that itself reads like a token ("{Intro}") stays text.
        var rendered = TokenRegex().Replace(template, match => RenderToken(match, values));

        var segments = rendered.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is "." or ".."))
            throw new ArgumentException("The managed-file path template contains an unsafe segment.", nameof(template));

        var safe = segments.Select(Clean).ToArray();
        var extension = NormalizeExtension(values.Extension);
        // The extension is added to the file name rather than swapped for whatever follows its last dot, so
        // "Mr. Brightside" keeps its whole title. Names fit the 255-byte limit of common file systems.
        var name = safe[^1];
        var stem = name.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? name[..^extension.Length] : name;
        for (var index = 0; index < safe.Length - 1; index++)
            safe[index] = Fit(ReservedFileNames.Avoid(safe[index]), MaxCharacters, MaxNameBytes);
        safe[^1] = Fit(ReservedFileNames.Avoid(stem), MaxCharacters - extension.Length, MaxNameBytes - extension.Length) + extension;
        return Path.Combine(safe);
    }

    private const int MaxCharacters = 180;
    private const int MaxNameBytes = 255;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2208:Instantiate argument exceptions correctly", Justification = "RenderToken renders part of Render's template argument, which the error names.")]
    private static string RenderToken(Match match, ManagedTrackPathValues values)
    {
        var name = match.Groups[1].Value;
        if (!Supported.Contains(name))
            throw new ArgumentException($"Unsupported managed-file template token '{name}'.", "template");

        var format = match.Groups[2].Success ? match.Groups[2].Value : null;
        object? value = name.ToLowerInvariant() switch
        {
            "title" => values.Title,
            "artist" => values.Artist,
            "album" => values.Album,
            "albumartist" => values.AlbumArtist ?? values.Artist,
            "genre" => values.Genre,
            "year" => values.Year,
            "track" => values.Track,
            "extension" => NormalizeExtension(values.Extension),
            _ => null
        };

        var rendered = value switch
        {
            null => "Unknown",
            IFormattable formattable when format is not null => formattable.ToString(format, CultureInfo.InvariantCulture),
            _ when format is not null => throw new ArgumentException($"Token '{name}' does not accept a format.", "template"),
            _ => value.ToString()!
        };
        return SanitizeSegment(rendered);
    }

    private static string SanitizeSegment(string value) => Fit(Clean(value), MaxCharacters, int.MaxValue);

    private static string Clean(string value)
    {
        var normalized = UnicodeText.Normalize(value, NormalizationForm.FormKC, "_").Trim();
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        invalid.UnionWith(['/', '\\', ':', '\0']);
        var safe = new string(normalized.Select(character => invalid.Contains(character) || char.IsControl(character) ? '_' : character).ToArray())
            .Trim().TrimEnd('.');
        return safe is "" or "." or ".." ? "Unknown" : safe;
    }

    // Cuts on whole code points, so an emoji is never split into half a surrogate pair.
    private static string Fit(string value, int maxCharacters, int maxBytes)
    {
        var builder = new StringBuilder();
        var bytes = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (builder.Length + rune.Utf16SequenceLength > maxCharacters || bytes + rune.Utf8SequenceLength > maxBytes) break;
            builder.Append(rune.ToString());
            bytes += rune.Utf8SequenceLength;
        }

        var fitted = builder.ToString().TrimEnd(' ', '.');
        return fitted.Length == 0 ? "Unknown" : fitted;
    }

    private static string NormalizeExtension(string extension)
    {
        var value = extension.StartsWith('.') ? extension : $".{extension}";
        if (value.Length is < 2 or > 16 || value.Skip(1).Any(character => !char.IsAsciiLetterOrDigit(character)))
            throw new ArgumentException("The managed-file extension is invalid.", nameof(extension));
        return value.ToLowerInvariant();
    }

    [GeneratedRegex("\\{([A-Za-z]+)(?::([^{}]+))?\\}", RegexOptions.CultureInvariant)]
    private static partial Regex TokenRegex();
}
