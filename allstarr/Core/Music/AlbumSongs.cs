using allstarr.Core.Matching;
using allstarr.Models.Domain;
using allstarr.Services.Common;

namespace allstarr.Core.Music;

/// <summary>
/// Whether a library album and a service album of one name and artist are the same album, told by their songs. A page
/// opened from either side goes by <see cref="AreOne"/>, so an album never counts as the same on one and not on the other.
/// </summary>
internal static class AlbumSongs
{
    // Copies of one song differ by seconds between pressings and services, as the matcher allows for library copies.
    private const int SameSongSeconds = 12;

    internal sealed record LibrarySong(string Title, string Artist, long? Milliseconds, string? Id = null, int? Disc = null, int? Track = null);

    // Both titles without the rating, and with a word either side prints with stars written out as the other has it. A
    // library that files a soundtrack's songs under "Various Artists" doesn't say who sings them, so the names in the
    // service's title don't count either.
    private static (string Own, string OwnArtist, string Other) Titles(LibrarySong own, Song song)
    {
        var (left, right) = (FuzzyMatcher.WithoutRating(own.Title), FuzzyMatcher.WithoutRating(song.Title));
        var unnamed = FuzzyMatcher.NormalizeForMatching(own.Artist) == "various artists";
        if (unnamed) (left, right) = (FuzzyMatcher.WithoutCreditNotes(left), FuzzyMatcher.WithoutCreditNotes(right));
        return (FuzzyMatcher.StarsAsTyped(left, right), unnamed ? song.Artist : own.Artist, FuzzyMatcher.StarsAsTyped(right, left));
    }

    // The same title and the same version of it, on albums already of one name and artist: a live take, a remix or a
    // re-recording is another song. Lengths must be close where both are stated; where one is not, as in some
    // services' album lists, the song's own artists must agree instead.
    internal static bool SameSong(LibrarySong own, string? ownAlbum, Song song, string? album)
    {
        var (title, artist, other) = Titles(own, song);
        return FuzzyMatcher.RecordingVersionsMatch(title, ownAlbum, other, album) &&
            FuzzyMatcher.TitleAnnotationsMatch(title, artist, other, song.Artist) &&
            FuzzyMatcher.NormalizeTitleForMatching(title, artist, song.Artist) == FuzzyMatcher.NormalizeTitleForMatching(other, song.Artist, artist) &&
            (own.Milliseconds is > 0 && song.Duration is > 0
                ? Math.Abs(own.Milliseconds.Value - song.Duration.Value * 1000L) <= SameSongSeconds * 1000L
                : FuzzyMatcher.SplitCredits(own.Artist).Select(FuzzyMatcher.NormalizeForMatching)
                    .Intersect(FuzzyMatcher.SplitCredits(song.Artist).Select(FuzzyMatcher.NormalizeForMatching), StringComparer.Ordinal).Any());
    }

    /// <summary>
    /// Whether the two are one song with its title spelt another way ("Rab Dikhta Hain" and "Rab Dikhta Hai"): a letter or
    /// so apart and equally long. Too little to prove an album by.
    /// </summary>
    internal static bool SpeltAlike(LibrarySong own, string? ownAlbum, Song song, string? album)
    {
        if (own.Milliseconds is not > 0 || song.Duration is not > 0 || Math.Abs(own.Milliseconds.Value - song.Duration.Value * 1000L) > 3000 ||
            !FuzzyMatcher.RecordingVersionsMatch(own.Title, ownAlbum, song.Title, album)) return false;
        var (left, right) = (FuzzyMatcher.NormalizeTitleForMatching(own.Title, own.Artist, song.Artist), FuzzyMatcher.NormalizeTitleForMatching(song.Title, song.Artist, own.Artist));
        // "Interlude 1" and "Interlude 2" are a letter apart as well.
        return left.Where(char.IsDigit).SequenceEqual(right.Where(char.IsDigit)) &&
            FuzzyMatcher.EditDistance(left, right) <= Math.Min(left.Length, right.Length) / 6;
    }

    /// <summary>
    /// Of the songs two copies of one album don't share, those that are likely one song under two titles: at the same place
    /// of a disc that has as many songs on both, and as long as the matcher asks. Only a person can say so for certain.
    /// </summary>
    internal static IReadOnlyList<(LibrarySong Own, Song Song)> AtSamePlace(IReadOnlyList<LibrarySong> own, string? ownAlbum, Album release,
        IEnumerable<LibrarySong> unfound, IReadOnlyCollection<Song> left)
    {
        // Songs that weren't read leave the discs' counts unknown.
        if (ServiceAlbumReads.IsPartial(release) || release.HiddenSongs > 0) return [];
        static int Disc(int? disc) => disc is > 0 and var number ? number : 1;
        var pairs = new List<(LibrarySong, Song)>();
        foreach (var song in unfound.Where(song => song is { Track: > 0, Milliseconds: > 0 }))
        {
            var here = own.Where(item => Disc(item.Disc) == Disc(song.Disc)).ToArray();
            var there = release.Songs.Where(item => Disc(item.DiscNumber) == Disc(song.Disc)).ToArray();
            if (here.Length == there.Length && here.Count(item => item.Track == song.Track) == 1 &&
                there.Where(item => item.Track == song.Track).ToArray() is [{ Duration: > 0 } other] && left.Contains(other) &&
                Math.Abs(song.Milliseconds!.Value - other.Duration.Value * 1000L) <= new TrackMatchPolicy().DurationToleranceSeconds * 1000L &&
                FuzzyMatcher.RecordingVersionsMatch(song.Title, ownAlbum, other.Title, release.Title)) pairs.Add((song, other));
        }
        return pairs;
    }

    /// <summary>The library album's songs found among a service album's, each paired with one of its own.</summary>
    internal static IReadOnlyList<(LibrarySong Own, Song Song)> Shared(IEnumerable<LibrarySong> own, string? ownAlbum, IEnumerable<Song> songs, string? album)
    {
        var left = songs.ToList();
        var shared = new List<(LibrarySong, Song)>();
        foreach (var song in own)
            if (left.FindIndex(candidate => SameSong(song, ownAlbum, candidate, album)) is >= 0 and var found)
            {
                shared.Add((song, left[found]));
                left.RemoveAt(found);
            }
        return shared;
    }

    /// <summary>
    /// The songs several releases of one album have, each with its copies: one from every release that has it, in the
    /// releases' order. A song that could be two of another release's is not paired with it, nor is a song of an explicit
    /// release with a clean one's, unless both carry the same ISRC.
    /// </summary>
    internal static IReadOnlyList<IReadOnlyList<Song>> Copies(IEnumerable<Album> releases)
    {
        var groups = new List<List<(Song Song, bool? Explicit)>>();
        var byKey = new Dictionary<string, List<List<(Song Song, bool? Explicit)>>>(StringComparer.Ordinal);
        foreach (var release in releases)
        {
            var rated = release.IsExplicit ?? (release.Songs.Any(song => MusicSearchService.RecordingExplicitness(song) == true) ? true : null);
            var copies = release.Songs.Where(song => !song.IsLocal && !string.IsNullOrWhiteSpace(song.ExternalId))
                .Select(song => (Copy: (Song: song, Explicit: rated), Key: MusicSearchService.RecordingKey(song))).ToArray();
            // Compared with the songs of the releases before it, never with its own.
            var found = copies.Select(item => (byKey.GetValueOrDefault(item.Key) ?? [])
                .Where(group => group.TrueForAll(copy => SameCopy(copy, item.Copy))).ToArray()).ToArray();
            for (var index = 0; index < copies.Length; index++)
            {
                var (copy, key) = copies[index];
                if (found[index] is [var only])
                {
                    if (found.Count(groupsOf => groupsOf.Contains(only)) == 1) only.Add(copy);
                }
                else if (found[index].Length == 0)
                {
                    List<(Song, bool?)> started = [copy];
                    groups.Add(started);
                    if (!byKey.TryGetValue(key, out var known)) byKey[key] = known = [];
                    known.Add(started);
                }
            }
        }
        return [.. groups.Where(group => group.Count > 1).Select(group => group.Select(copy => copy.Song).ToArray())];

        static bool SameCopy((Song Song, bool? Explicit) left, (Song Song, bool? Explicit) right) =>
            MusicSearchService.SameAlbumRecording(left.Song, right.Song) && (left.Explicit is not { } first || right.Explicit is not { } second ||
                first == second || !string.IsNullOrWhiteSpace(left.Song.Isrc) && !string.IsNullOrWhiteSpace(right.Song.Isrc));
    }

    /// <summary>A song's title for telling whether two lists have it: guests aside, but a live take is another song.</summary>
    internal static string TitleKey(string title) => FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.WithoutCreditNotes(title));

    /// <summary>
    /// The discs a service's songs name beside the library's own. Apps put songs with a disc number and songs without one
    /// under separate headings, and many files name none on the first disc, so there the service's songs follow the files.
    /// </summary>
    internal static IReadOnlyList<int?> DiscsBeside(IEnumerable<int?> library, IReadOnlyList<int?> added)
    {
        var files = library.ToArray();
        int? first = files.Contains(1) || files.All(disc => disc is > 1) ? 1 : null;
        return [.. added.Select(disc => disc is > 1 ? disc : first)];
    }

    /// <summary>
    /// The release that stands for the album when the services disagree about its songs: titled most like the library's, with
    /// the most of the library's songs, and then the one the others agree with. A bonus track only one service has is
    /// outvoted that way, and so is a service that lacks a song. Only equals go by the order they come in.
    /// </summary>
    /// <param name="lacking">How many of the library album's songs a release doesn't have.</param>
    internal static T? MostAgreed<T>(IReadOnlyList<T> releases, Func<T, Album> albumOf, Func<T, int> lacking, string libraryTitle, bool cleanOnly) where T : class
    {
        // A list its service cut short says nothing about the songs it leaves out.
        var whole = releases.Where(release => !ServiceAlbumReads.IsPartial(albumOf(release))).ToArray();
        var closest = (whole.Length > 0 ? whole : releases).GroupBy(release => MusicAlbumReleases.EditionDistance(albumOf(release).Title, null, libraryTitle, cleanOnly))
            .MinBy(group => group.Key)?.ToArray() ?? [];
        var titles = closest.Select(release => albumOf(release).Songs.Select(song => TitleKey(song.Title)).ToHashSet(StringComparer.Ordinal)).ToArray();
        var having = titles.SelectMany(songs => songs).CountBy(title => title, StringComparer.Ordinal).ToDictionary(StringComparer.Ordinal);
        // Many services say "not explicit" of everything, so that only counts against a release beside one that is.
        var rated = closest.Any(release => albumOf(release).IsExplicit == !cleanOnly);
        // A song counts for a release when more than half have it, and against it when fewer do.
        return closest.Zip(titles, (release, songs) => (Release: release, Agreed: songs.Sum(title => 2 * having[title] - closest.Length)))
            .OrderBy(item => lacking(item.Release)).ThenByDescending(item => item.Agreed)
            .ThenBy(item => rated && albumOf(item.Release).IsExplicit == cleanOnly)
            .Select(item => item.Release).FirstOrDefault();
    }

    /// <summary>
    /// Whether the two are one album: the service's has most of the library album's songs (<see cref="HoldsMost"/>), or half
    /// of the shorter one's with at least one the very same recording. A library often has only a song or two of an album.
    /// </summary>
    /// <param name="shared">The library album's songs found on the service album.</param>
    /// <param name="recorded">How many of those are the same recording, not only the same title, version and length.</param>
    /// <param name="own">How many songs the library album has.</param>
    /// <param name="listed">How many songs the service album has.</param>
    internal static bool AreOne(int shared, int recorded, int own, int listed) =>
        HoldsMost(shared, own) || recorded > 0 && !IsSingleOf(listed, own) && shared * 2 >= Math.Min(own, listed);

    /// <summary>
    /// How many songs two services' albums share, by recording code first and then by title, version and length, and how
    /// many of those have the same code. Where one is the explicit release and the other the clean one, only the same
    /// recordings count.
    /// </summary>
    internal static (int Shared, int Recorded) Shared(Album own, Album other)
    {
        var (mine, left) = (own.Songs.ToList(), other.Songs.ToList());
        var recorded = mine.RemoveAll(song =>
        {
            if (MusicSearchService.NormalizeIdentifier(song.Isrc) is not { } isrc ||
                left.FindIndex(item => MusicSearchService.NormalizeIdentifier(item.Isrc) == isrc) is not (>= 0 and var at)) return false;
            left.RemoveAt(at);
            return true;
        });
        if (own.IsExplicit is { } rated && other.IsExplicit is { } rating && rated != rating) return (recorded, recorded);
        return (recorded + Shared(mine.Select(song => new LibrarySong(song.Title, song.Artist, song.Duration is > 0 and var seconds ? seconds * 1000L : null,
            song.Id)), own.Title, left, other.Title).Count, recorded);
    }

    /// <summary>
    /// Whether two services' albums of one name are the same album: <see cref="AreOne"/> with the shorter one in the library
    /// album's place. Both are whole here, so a single or a short EP is not the album it is named like: they must share a
    /// third of the longer one as well.
    /// </summary>
    internal static bool AreOneRelease(int shared, int recorded, int first, int second) =>
        !IsSingleOf(first, second) && !IsSingleOf(second, first) && shared * 3 >= Math.Max(first, second) &&
        AreOne(shared, recorded, Math.Min(first, second), Math.Max(first, second));

    /// <summary>
    /// Whether a service album that short is a single named after the library's longer album, which can't be the whole of
    /// it: one song beside two or more, or up to three beside at least three times as many.
    /// </summary>
    internal static bool IsSingleOf(int listed, int own) => listed == 1 && own > 1 || listed <= 3 && own >= listed * 3;

    /// <summary>
    /// Whether that many shared songs show that two albums of one name are by the same artist: most of the library album is
    /// on the other, or every song of the shorter one is. A list the service cut short says nothing about the songs it
    /// leaves out, so it proves only what the library songs found on it prove.
    /// </summary>
    internal static bool Prove(int shared, int own, Album album) =>
        HoldsMost(shared, own) || shared > 0 && !ServiceAlbumReads.IsPartial(album) && shared == Math.Min(own, album.Songs.Count);

    /// <summary>
    /// Whether an album with that many of the library album's songs holds the library album: all of them, or two thirds
    /// and at least two. A library album often has a bonus track or a single filed with it that a service's edition
    /// lacks, while two albums an artist gave one name share hardly any song of the same title, version and length.
    /// </summary>
    internal static bool HoldsMost(int shared, int own) => shared > 0 && shared >= own || shared >= 2 && shared * 3 >= own * 2;
}
