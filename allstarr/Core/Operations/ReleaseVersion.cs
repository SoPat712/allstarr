using System.Globalization;
using System.Numerics;

namespace allstarr.Core.Operations;

/// <summary>
/// A version as releases and extensions name it, such as "3.0.0" or "v3.0.0-beta.10". Numbers compare as numbers, and
/// every pre-release comes before its finished version: beta.9, beta.10, rc.1, then the release itself.
/// </summary>
public sealed class ReleaseVersion : IComparable<ReleaseVersion>
{
    private readonly Version _numbers;
    private readonly string[] _preRelease;

    private ReleaseVersion(string text, Version numbers, string[] preRelease) =>
        (Text, _numbers, _preRelease) = (text, numbers, preRelease);

    /// <summary>The version alone, without a tag's leading "v" and without build metadata.</summary>
    public string Text { get; }

    public bool IsPreRelease => _preRelease.Length > 0;

    /// <summary>The version this text names, or null when it names none.</summary>
    public static ReleaseVersion? Parse(string? value)
    {
        var text = value?.Trim() ?? "";
        if (text.StartsWith('v') || text.StartsWith('V')) text = text[1..];
        text = text.Split('+', 2)[0];
        if (text.Length > 100) return null;
        var parts = text.Split('-', 2);
        if (parts[0].Split('.').Any(item => item.Length == 0 || !item.All(char.IsAsciiDigit)) ||
            !Version.TryParse(parts[0], out var numbers))
            return null;
        string[] preRelease = parts.Length == 1 ? [] : parts[1].Split('.');
        if (preRelease.Any(item => item.Length == 0 || !item.All(character => char.IsAsciiLetterOrDigit(character) || character == '-')))
            return null;
        return new(text, new(numbers.Major, numbers.Minor, Math.Max(0, numbers.Build), Math.Max(0, numbers.Revision)), preRelease);
    }

    /// <summary>Whether <paramref name="current"/> is a later version than <paramref name="previous"/>.</summary>
    public static bool IsNewer(string? current, string? previous) =>
        Parse(current) is { } left && Parse(previous) is { } right && left.CompareTo(right) > 0;

    public int CompareTo(ReleaseVersion? other)
    {
        if (other == null) return 1;
        var comparison = _numbers.CompareTo(other._numbers);
        if (comparison != 0) return comparison;
        if (IsPreRelease != other.IsPreRelease) return IsPreRelease ? -1 : 1;
        for (var index = 0; index < Math.Min(_preRelease.Length, other._preRelease.Length); index++)
        {
            comparison = CompareIdentifiers(_preRelease[index], other._preRelease[index]);
            if (comparison != 0) return comparison;
        }
        return _preRelease.Length.CompareTo(other._preRelease.Length);
    }

    public override string ToString() => Text;

    private static int CompareIdentifiers(string left, string right)
    {
        var leftNumeric = BigInteger.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out var leftNumber);
        var rightNumeric = BigInteger.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out var rightNumber);
        return leftNumeric && rightNumeric ? leftNumber.CompareTo(rightNumber)
            : leftNumeric != rightNumeric ? leftNumeric ? -1 : 1
            : string.CompareOrdinal(left, right);
    }
}
