using System.Text;
using System.Text.RegularExpressions;
using allstarr.Core.ManagedFiles;
using IOFile = System.IO.File;

namespace allstarr.Core.Playback;

public static class PathHelper
{
    public static string BuildTrackPath(
        string downloadPath,
        string artist,
        string album,
        string title,
        int? trackNumber,
        string extension,
        string? provider = null,
        string? externalId = null)
    {
        var prefix = trackNumber is { } number ? $"{number:D2} - " : string.Empty;
        var suffix = string.IsNullOrEmpty(provider) || string.IsNullOrEmpty(externalId)
            ? string.Empty
            : $" [{SanitizePathSegment(provider, MaxIdBytes)}-{SanitizePathSegment(externalId, MaxIdBytes)}]";
        // The title gives way so the whole file name fits the 255-byte limit of common file systems: a long
        // Japanese title is 3 bytes a character.
        var titleBytes = MaxNameBytes - Encoding.UTF8.GetByteCount(prefix + suffix + extension);
        return Path.Combine(
            downloadPath,
            SanitizeFolderName(artist),
            SanitizeFolderName(album),
            ReservedFileNames.Avoid($"{prefix}{SanitizePathSegment(title, Math.Max(1, titleBytes))}{suffix}{extension}"));
    }

    private const int MaxSegmentCharacters = 100;
    private const int MaxNameBytes = 255;
    private const int MaxIdBytes = 100;

    public static string SanitizeFileName(string fileName) => SanitizePathSegment(fileName);

    public static string SanitizeFolderName(string folderName) => ReservedFileNames.Avoid(SanitizePathSegment(folderName));

    public static string ResolveUniquePath(string basePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(basePath);
        if (!IOFile.Exists(basePath)) return basePath;

        var directory = Path.GetDirectoryName(basePath);
        if (string.IsNullOrEmpty(directory)) directory = Directory.GetCurrentDirectory();
        var extension = Path.GetExtension(basePath);
        var fileName = Path.GetFileNameWithoutExtension(basePath);
        for (var counter = 1; counter < 10_000; counter++)
        {
            var candidate = Path.Combine(directory, $"{fileName} ({counter}){extension}");
            if (!IOFile.Exists(candidate)) return candidate;
        }

        throw new IOException("Unable to determine a unique file path after 9,999 attempts.");
    }

    private static string SanitizePathSegment(string value, int maxBytes = MaxNameBytes)
    {
        if (string.IsNullOrWhiteSpace(value)) return "Unknown";

        var invalid = Path.GetInvalidFileNameChars()
            .Concat(Path.GetInvalidPathChars())
            .Append('/')
            .Append('\\')
            .ToHashSet();
        // Tags can carry tabs and line breaks, which Linux allows in a name but tools and shares handle badly.
        var sanitized = new string(value.Select(character =>
            invalid.Contains(character) || char.IsControl(character) ? '_' : character).ToArray());
        sanitized = Regex.Replace(sanitized.Trim().Trim('.'), "\\.{2,}", "_");
        // Cut on whole code points within both limits, so an emoji is never split into half a surrogate pair.
        var builder = new StringBuilder();
        var bytes = 0;
        foreach (var rune in sanitized.EnumerateRunes())
        {
            if (builder.Length + rune.Utf16SequenceLength > MaxSegmentCharacters || bytes + rune.Utf8SequenceLength > maxBytes) break;
            builder.Append(rune.ToString());
            bytes += rune.Utf8SequenceLength;
        }

        sanitized = builder.ToString().TrimEnd('.');
        return string.IsNullOrWhiteSpace(sanitized) ? "Unknown" : sanitized;
    }
}
