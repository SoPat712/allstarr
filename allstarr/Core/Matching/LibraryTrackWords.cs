using allstarr.Core.Music;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Services.Common;

namespace allstarr.Core.Matching;

/// <summary>
/// A library song a search found by its words, with the library's own wording of the search when the words make up its
/// whole title, or its title and artist, so the song ranks as if the search had been typed that way.
/// </summary>
public sealed record LibraryWordMatch(string BackendItemId, string? Spelling);

/// <summary>
/// The library albums and the library artist a search names in full, in words the media server can't find them by: it looks
/// for all the words in one name, so "evermore taylor swift" finds neither the album nor the artist there.
/// </summary>
public sealed record LibraryNameMatch(IReadOnlyList<LibraryAlbumName> Albums, string? Artist)
{
    public static readonly LibraryNameMatch None = new([], null);
}

public sealed record LibraryAlbumName(string Title, string Artist);

/// <summary>A service song's title, artist, album and length, for tying it to a library song that has no shared identifier.</summary>
public sealed record LibraryRecordingFacts(string Title, string Artist, string? Album, double? DurationSeconds);

/// <summary>
/// The library's songs by the words of their titles and artists, compared the way the matcher compares names: case, accents,
/// dashes, quotes, other punctuation and spaces set aside, so "shh don't say it" finds "SHH…DON’T SAY IT" and "vertigo griff"
/// finds Griff's "Vertigo". It is built with the library's ownership candidates, once per library revision, and a search
/// reads it without asking the database.
/// </summary>
internal sealed class LibraryTrackWords
{
    // Every song is listed under each three-letter run of its title and artist, so a search reads only the songs that
    // hold the rarest run of its words.
    private const int Run = 3;
    private readonly LibraryTrackRecord[] tracks;
    private readonly string[] titles, plainTitles, artists, mainArtists;
    // The same with signs read as the letters they stand for: "P!nk" is typed "pink".
    private readonly string[] readTitles, readArtists, readMainArtists;
    private readonly Dictionary<string, int[]> runs;
    private readonly Dictionary<string, int[]> recordings;
    private readonly Dictionary<string, LibraryAlbumName[]> albumsByTitle, albumsByArtist;
    private readonly Dictionary<string, int[]> songsByArtist;

    internal LibraryTrackWords(LibraryTrackRecord[] tracks)
    {
        this.tracks = tracks;
        titles = new string[tracks.Length];
        plainTitles = new string[tracks.Length];
        artists = new string[tracks.Length];
        mainArtists = new string[tracks.Length];
        (readTitles, readArtists, readMainArtists) = (new string[tracks.Length], new string[tracks.Length], new string[tracks.Length]);
        var byRun = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var byRecording = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var index = 0; index < tracks.Length; index++)
        {
            var track = tracks[index];
            titles[index] = Compact(track.Title);
            plainTitles[index] = Compact(FuzzyMatcher.StripDecorators(track.Title));
            artists[index] = Compact(track.Artist);
            mainArtists[index] = Compact(FuzzyMatcher.SplitCredits(track.Artist).FirstOrDefault() ?? "");
            readTitles[index] = Read(track.Title, titles[index]);
            readArtists[index] = Read(track.Artist, artists[index]);
            readMainArtists[index] = Read(FuzzyMatcher.SplitCredits(track.Artist).FirstOrDefault() ?? "", mainArtists[index]);
            foreach (var run in new[] { titles[index], artists[index], readTitles[index], readArtists[index] }.Distinct(StringComparer.Ordinal)
                         .SelectMany(Runs).Distinct(StringComparer.Ordinal))
            {
                if (!byRun.TryGetValue(run, out var listed)) byRun[run] = listed = [];
                listed.Add(index);
            }
            var key = MusicSearchService.RecordingKey(AsSong(track));
            if (!byRecording.TryGetValue(key, out var same)) byRecording[key] = same = [];
            same.Add(index);
        }
        runs = byRun.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.Ordinal);
        recordings = byRecording.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.Ordinal);
        var albums = tracks.Where(track => !string.IsNullOrWhiteSpace(track.Album))
            .Select(track => new LibraryAlbumName(track.Album!, string.IsNullOrWhiteSpace(track.AlbumArtist) ? track.Artist : track.AlbumArtist!)).Distinct().ToArray();
        static Dictionary<string, LibraryAlbumName[]> By(IEnumerable<(string Name, LibraryAlbumName Album)> named) => named.Where(item => item.Name.Length > 0)
            .GroupBy(item => item.Name, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Select(item => item.Album).Distinct().ToArray(), StringComparer.Ordinal);
        albumsByTitle = By(albums.SelectMany(album => TitleNames(album).Select(name => (name, album))));
        albumsByArtist = By(albums.SelectMany(album => ArtistNames(album.Artist).Select(name => (name, album))));
        songsByArtist = Enumerable.Range(0, tracks.Length)
            .SelectMany(index => new[] { mainArtists[index], readMainArtists[index] }.Distinct(StringComparer.Ordinal).Select(name => (Name: name, Index: index)))
            .Where(item => item.Name.Length > 0).GroupBy(item => item.Name, item => item.Index, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
    }

    private static IEnumerable<string> TitleNames(LibraryAlbumName album) =>
        new[] { Compact(album.Title), Compact(FuzzyMatcher.StripDecorators(album.Title)) }.Distinct(StringComparer.Ordinal);

    private static IEnumerable<string> ArtistNames(string artist) =>
        new[] { artist, FuzzyMatcher.SplitCredits(artist).FirstOrDefault() ?? "" }
            .SelectMany(name => new[] { Compact(name), Read(name, null) }).Distinct(StringComparer.Ordinal);

    /// <summary>
    /// The album and artist a search names together, in either order, or the artist of a song it names. The name typed last
    /// may still be unfinished; a name typed alone is the media server's own to find.
    /// </summary>
    internal LibraryNameMatch FindNames(string query, int limit)
    {
        var words = FuzzyMatcher.NormalizeForMatching(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var albums = new List<LibraryAlbumName>();
        string? artist = null;
        // "Kiss Me More" isn't about Kiss: an artist counts beside something of theirs.
        void Credit(string who, Func<string, bool> title)
        {
            if (artist == null && songsByArtist.GetValueOrDefault(who) is { } songs && songs.Any(index => title(titles[index]) || title(plainTitles[index])))
                artist = FuzzyMatcher.SplitCredits(tracks[songs[0]].Artist).FirstOrDefault();
        }
        for (var split = 1; split < words.Length; split++)
        {
            var (first, last) = (string.Concat(words[..split]), string.Concat(words[split..]));
            foreach (var album in albumsByTitle.GetValueOrDefault(first) ?? [])
                if (ArtistNames(album.Artist).Any(name => name.StartsWith(last, StringComparison.Ordinal))) albums.Add(album);
            foreach (var album in albumsByArtist.GetValueOrDefault(first) ?? [])
                if (TitleNames(album).Any(name => name.StartsWith(last, StringComparison.Ordinal))) albums.Add(album);
            Credit(first, title => title.StartsWith(last, StringComparison.Ordinal));
            Credit(last, title => title == first);
        }
        artist ??= albums.FirstOrDefault()?.Artist;
        return new(albums.Distinct().OrderBy(album => album.Title.Length).ThenBy(album => album.Title, StringComparer.Ordinal).Take(limit).ToArray(), artist);
    }

    /// <summary>
    /// Songs whose title holds at least one of the search's words and whose title and artist together hold all of them, in
    /// any order. Songs whose words are the whole title (and artist) come first, then shorter titles, then the preferred copy.
    /// </summary>
    internal LibraryWordMatch[] Find(string query, int limit)
    {
        var typed = FuzzyMatcher.NormalizeForMatching(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var words = typed.Distinct(StringComparer.Ordinal).ToArray();
        if (limit <= 0 || words.Sum(word => word.Length) < Run) return [];
        int[]? candidates = null;
        foreach (var run in words.Where(word => word.Length >= Run).SelectMany(Runs))
        {
            // A run no song holds means no song holds that word.
            if (!runs.TryGetValue(run, out var listed)) return [];
            if (candidates == null || listed.Length < candidates.Length) candidates = listed;
        }
        // Only short words: the media server's own search answers those.
        if (candidates == null) return [];
        var found = new List<(int Index, string? Spelling)>();
        foreach (var index in candidates)
        {
            var inTitle = false;
            var all = true;
            foreach (var word in words)
            {
                if (titles[index].Contains(word, StringComparison.Ordinal) || readTitles[index].Contains(word, StringComparison.Ordinal)) inTitle = true;
                else if (!artists[index].Contains(word, StringComparison.Ordinal) && !readArtists[index].Contains(word, StringComparison.Ordinal))
                {
                    all = false;
                    break;
                }
            }
            if (all && inTitle) found.Add((index, Spelling(typed, index)));
        }
        return found.OrderBy(item => item.Spelling == null).ThenBy(item => titles[item.Index].Length).ThenBy(item => item.Index)
            .Select(item => new LibraryWordMatch(tracks[item.Index].BackendItemId, item.Spelling))
            .DistinctBy(match => match.BackendItemId, StringComparer.Ordinal).Take(limit).ToArray();
    }

    /// <summary>
    /// The library song with the same title, main artist, version and length (within two seconds) as a service song, when
    /// no identifier tells them apart; the copy the library prefers when there are several.
    /// </summary>
    internal LibraryTrackRecord? SameRecording(LibraryRecordingFacts facts, Guid? recording, string? isrc)
    {
        var song = new Song
        {
            Title = facts.Title,
            Artist = facts.Artist,
            Album = facts.Album ?? "",
            PreciseDuration = facts.DurationSeconds is double seconds && seconds > 0 ? TimeSpan.FromSeconds(seconds) : null
        };
        if (!recordings.TryGetValue(MusicSearchService.RecordingKey(song), out var indexes)) return null;
        foreach (var index in indexes)
        {
            var track = tracks[index];
            // A copy tied to another recording, or carrying another ISRC, is proven to be something else.
            if (recording.HasValue && track.CanonicalRecordingId.HasValue && track.CanonicalRecordingId != recording ||
                isrc != null && LibraryIndexService.CleanIsrc(track.Isrc) is { } trackIsrc && trackIsrc != isrc) continue;
            if (MusicSearchService.SameRecordingFacts(AsSong(track), song, allowSparse: false)) return track;
        }
        return null;
    }

    // The words make up the whole title, or the title and the artist in either order; the wording is the library's.
    private string? Spelling(string[] words, int index)
    {
        var track = tracks[index];
        for (var split = words.Length; split >= 1; split--)
        {
            var title = string.Concat(words[..split]);
            var artist = string.Concat(words[split..]);
            if (TitleIs(title, index) && (artist.Length == 0 || ArtistIs(artist, index)))
                return artist.Length == 0 ? track.Title : track.Title + " " + track.Artist;
            title = string.Concat(words[(words.Length - split)..]);
            artist = string.Concat(words[..(words.Length - split)]);
            if (artist.Length > 0 && TitleIs(title, index) && ArtistIs(artist, index)) return track.Artist + " " + track.Title;
        }
        return null;
    }

    private bool TitleIs(string words, int index) => words == titles[index] || words == plainTitles[index] || words == readTitles[index];

    private bool ArtistIs(string words, int index) => words == artists[index] || words == mainArtists[index] ||
        words == readArtists[index] || words == readMainArtists[index];

    private static string Compact(string text) => FuzzyMatcher.NormalizeForMatching(text).Replace(" ", "", StringComparison.Ordinal);

    // The same string when there are no such signs, so nearly every name is kept once.
    private static string Read(string text, string? written)
    {
        var read = FuzzyMatcher.SignsAsLetters(text);
        return written != null && ReferenceEquals(read, text) ? written : Compact(read);
    }

    private static IEnumerable<string> Runs(string text)
    {
        for (var start = 0; start + Run <= text.Length; start++) yield return text.Substring(start, Run);
    }

    private static Song AsSong(LibraryTrackRecord track) => new()
    {
        Title = track.Title,
        Artist = track.Artist,
        Album = track.Album ?? "",
        PreciseDuration = track.DurationMilliseconds is long milliseconds && milliseconds > 0 ? TimeSpan.FromMilliseconds(milliseconds) : null,
        IsLocal = true
    };
}
