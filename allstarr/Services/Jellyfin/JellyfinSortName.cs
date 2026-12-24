using System.Globalization;

namespace allstarr.Services.Jellyfin;

/// <summary>
/// The name Jellyfin files a song under: its disc and track number come first ("0001 - 0010 - In Your Eyes"). Apps rely
/// on it, asking for an album's songs by <c>SortName</c> and playing them in that order.
/// </summary>
internal static class JellyfinSortName
{
    public static string Song(long? disc, long? track, string? name) => Number(disc) + Number(track) + name;

    private static string Number(long? value) => value?.ToString("0000 - ", CultureInfo.InvariantCulture) ?? "";
}
