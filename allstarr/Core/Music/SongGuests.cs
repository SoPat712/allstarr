using allstarr.Models.Domain;
using allstarr.Providers.Contracts;
using allstarr.Services.Common;

namespace allstarr.Core.Music;

public sealed record SongGuest(string Name, string? Id);

/// <summary>
/// Files often name only a song's main artist, where the services name the guests too: "Eminem" is "Eminem, Dido" on "Stan".
/// </summary>
public static class SongGuests
{
    /// <summary>The artists the services credit beside the file's own. None when they don't credit that artist at all.</summary>
    /// <param name="artist">The artist as the file writes it.</param>
    /// <param name="described">The same song as the services it's linked to describe it.</param>
    public static IReadOnlyList<SongGuest> MissingFrom(string? artist, IEnumerable<Song> described)
    {
        var own = Key(artist);
        if (own.Length == 0) return [];
        var credits = described.Select(Credits).ToArray();
        var credit = credits
            .Where(names => names.Length > 1 && names.Any(name => Key(name.Name) == own))
            .GroupBy(names => string.Join('\n', names.Select(name => Key(name.Name)).Order(StringComparer.Ordinal)))
            .OrderByDescending(same => same.Count()).ThenByDescending(same => same.First().Length)
            .FirstOrDefault()?.First();
        if (credit == null) return [];
        // One service may name a guest without an id where another has the page to open.
        var ids = credits.SelectMany(names => names).Where(name => name.Id != null).ToLookup(name => Key(name.Name), name => name.Id);
        return credit.Where(name => Key(name.Name) != own).Select(name => name with { Id = name.Id ?? ids[Key(name.Name)].FirstOrDefault() }).ToArray();
    }

    private static SongGuest[] Credits(Song song)
    {
        var paired = song.Artists.Count == song.ArtistIds.Count;
        string? IdAt(int index) => paired && song.ArtistIds[index] is { } id && !ProviderArtistCreditId.IsStandIn(id) ? id : null;
        return song.Artists.Select((name, index) => new SongGuest(name?.Trim() ?? "", IdAt(index)))
            .Where(credit => Key(credit.Name).Length > 0).DistinctBy(credit => Key(credit.Name)).ToArray();
    }

    private static string Key(string? name) => FuzzyMatcher.NormalizeForMatching(name ?? "");
}
