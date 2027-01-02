using System.Globalization;
using System.Text;

namespace allstarr.Services.Common;

public enum SearchTopKind { Song, Album, Artist, Playlist }

/// <summary>A result's names taken apart as the top result's rule compares them.</summary>
public sealed class SearchTopName
{
    private static readonly HashSet<string> OtherVersions = new(StringComparer.Ordinal)
    {
        "remix", "mix", "edit", "live", "karaoke", "cover", "acoustic", "instrumental", "sped", "slowed", "tribute", "demo",
    };
    private static readonly HashSet<string> GuestWords = new(StringComparer.Ordinal) { "feat", "ft", "featuring", "with" };
    private static readonly HashSet<string> UsualVersions = new(StringComparer.Ordinal)
    {
        "remaster", "remastered", "explicit", "clean", "deluxe", "expanded", "edition", "anniversary", "bonus", "track",
        "album", "single", "version", "original", "mono", "stereo", "from", "the", "motion", "picture", "soundtrack",
    };
    private static readonly HashSet<string> Imitations = new(StringComparer.Ordinal)
    {
        "karaoke", "style", "originally", "performed", "popular", "tribute", "rendition", "emulation",
    };
    private static readonly string[] CreditSeparators = [",", " & ", " feat. ", "×"];
    // Some services write the guest without brackets: "Girl, so confusing featuring lorde".
    private static readonly string[] NoteSeparators = [" - ", " (", " [", " feat. ", " ft. ", " featuring "];

    /// <summary>The title or name as it is compared, and the same without its version note.</summary>
    public string Title { get; }
    public string BaseTitle { get; }
    /// <summary>Whether the note comes after a dash, as in "Thriller - Live" and in "Stromae - Papaoutai", which names the artist.</summary>
    public bool HasDash { get; }
    /// <summary>Whether the version note, if there is one, leaves it the same recording: "2013 Remaster", not "Live".</summary>
    public bool IsPlainVersion { get; }
    /// <summary>Each artist credited, and all of them as written, for "Hall &amp; Oates".</summary>
    public IReadOnlyList<string> Artists { get; }
    /// <summary>The words of the guests a version note names: "(feat. SZA)".</summary>
    public IReadOnlyList<string> Guests { get; }
    /// <summary>The whole version note's words.</summary>
    public IReadOnlyList<string> Note { get; }
    /// <summary>The version note's other words, but for those the usual release can have too, such as "2013 Remaster".</summary>
    public IReadOnlySet<string> VersionWords { get; }
    /// <summary>Somebody else's take on the song, as its version note says: "(In the Style of …)", or a karaoke copy.</summary>
    public bool IsImitation { get; }
    public IReadOnlyList<string> ArtistWords { get; }
    public IReadOnlyList<string> AlbumWords { get; }
    public IReadOnlyList<string> TitleAndArtistWords { get; }
    /// <summary>The words of every name the result has, in order: title, artists, album.</summary>
    public IReadOnlyList<string> AllWords { get; }

    /// <param name="typed">What was typed, to read a word in it that a service printed with stars.</param>
    public SearchTopName(string title, string? artist = null, string? album = null, string? typed = null)
    {
        if (typed != null) (title, album) = (FuzzyMatcher.StarsAsTyped(title, typed), FuzzyMatcher.StarsAsTyped(album, typed));
        var whole = SearchTopResult.Words(title);
        var cut = BaseLength(title);
        Title = Name(whole);
        BaseTitle = cut == title.Length ? Title : Name(SearchTopResult.Words(title[..cut]));
        HasDash = title.AsSpan(cut).StartsWith(NoteSeparators[0], StringComparison.Ordinal);
        Note = cut == title.Length ? [] : SearchTopResult.Words(title[cut..]);
        var guestStart = Note.ToList().FindIndex(GuestWords.Contains);
        // "(feat. ROSALÍA) [Remix]" says more after the guest.
        Guests = guestStart < 0 ? [] : Note.Skip(guestStart + 1).Where(word => !OtherVersions.Contains(word)).ToArray();
        var version = Note.Take(guestStart < 0 ? Note.Count : guestStart).ToHashSet(StringComparer.Ordinal);
        IsPlainVersion = !version.Overlaps(OtherVersions);
        VersionWords = version.Where(word => !UsualVersions.Contains(word) &&
            !int.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out _)).ToHashSet(StringComparer.Ordinal);
        // "(feat. Post Malone) [Karaoke Version]" says it after the guest.
        IsImitation = version.Overlaps(Imitations) || Note.Contains("karaoke", StringComparer.Ordinal) || FuzzyMatcher.HasKaraokeMark(title);
        Artists = Credited(artist ?? "");
        ArtistWords = SearchTopResult.Words(artist ?? "");
        AlbumWords = SearchTopResult.Words(album ?? "");
        TitleAndArtistWords = [.. whole, .. ArtistWords];
        AllWords = [.. TitleAndArtistWords, .. AlbumWords];
    }

    /// <summary>A name as it is compared: its words, without "and", which is also written "&amp;".</summary>
    public static string Name(string text) => Name(SearchTopResult.Words(text));

    private static string Name(IReadOnlyList<string> words)
    {
        var telling = words.Where(word => word != "and").ToArray();
        return string.Join(' ', telling.Length == 0 ? words : telling);
    }

    // A title without its trailing version note: "Song - 2012 Remaster", "Song (Live)" and "Song [Mono]" give "Song".
    private static int BaseLength(string title)
    {
        var length = title.Length;
        foreach (var separator in NoteSeparators)
            if (title.IndexOf(separator, 0, length, StringComparison.OrdinalIgnoreCase) is > 0 and var at) length = at;
        return length;
    }

    private static string[] Credited(string text)
    {
        if (text.Length == 0) return [];
        var parts = text.Split(CreditSeparators, StringSplitOptions.None);
        if (parts.Length == 1) return [Name(text)];
        var names = parts.Select(Name).Where(name => name.Length > 0).ToArray();
        var whole = Name(text);
        return names.Contains(whole, StringComparer.Ordinal) ? names : [.. names, whole];
    }
}

/// <param name="Services">On how many of the listener's services it is, the library counted as one.</param>
/// <param name="SongCount">An album's number of songs, when the service tells. For one of the library's own, how many the listener has.</param>
/// <param name="Row">Whatever the caller wants back with the pick.</param>
/// <param name="Agreed">Most services have the song or album at the top of their answer, or answer with the artist's songs.</param>
/// <param name="Starts">How many services start their answer with it.</param>
/// <param name="OtherNames">What the other services' copies joined in the result call it.</param>
/// <param name="Seconds">How long a song is, when the service tells.</param>
public sealed record SearchTopCandidate(SearchTopKind Kind, SearchTopName Name, bool IsOwn, int Services, int? SongCount = null,
    object? Row = null, bool Agreed = false, int Starts = 0, IReadOnlyList<SearchTopName>? OtherNames = null, double? Seconds = null)
{
    internal string Title => Name.Title;
    internal string BaseTitle => Name.BaseTitle;
    /// <summary>The artist an album or song is by, first of those credited.</summary>
    internal string Artist => Name.Artists.Count > 0 ? Name.Artists[0] : "";
    /// <summary>How sure the services are that this is what was meant: most have it at the top, then how many start with it.</summary>
    internal int Sureness => Agreed ? 1 + Starts : 0;
}

/// <summary>
/// Picks a sure match for what was typed, a name spelled nearly so, or nothing. The names alone can't say which: most well-known
/// titles are also some stranger's artist name. So the rest of the answer decides: an artist people know has most of the songs
/// found for the name, and a song or album people mean is on many services.
/// </summary>
public static class SearchTopResult
{
    private static readonly HashSet<string> Joining = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "by", "feat", "featuring", "ft", "the", "vs", "with", "x",
    };

    /// <param name="proposed">The result that fits the typed words best by its names alone.</param>
    /// <param name="songs">The songs found, in the order they are listed; likewise the albums and artists.</param>
    public static SearchTopCandidate? Pick(string query, SearchTopCandidate? proposed, IReadOnlyList<SearchTopCandidate> songs,
        IReadOnlyList<SearchTopCandidate> albums, IReadOnlyList<SearchTopCandidate> artists)
    {
        // A pasted link names one song, album or artist; its words are in no name.
        if (IsLink(query)) return proposed;
        return new Choice(query, proposed, songs, albums, artists).Pick();
    }

    /// <summary>
    /// What fits best by its names alone, for <see cref="Pick"/>: an artist called exactly that, else nearly that, else the highest
    /// score, the library's own first.
    /// </summary>
    /// <param name="of">An artist's name, or null for another kind; how well the row fits; whether it is the library's.</param>
    /// <param name="least">A row that scores less is not proposed.</param>
    internal static T? BestFit<T>(IEnumerable<T> rows, Func<T, (string? Artist, double Score, bool IsOwn)> of, IEnumerable<string> typed,
        double least = 0) where T : class
    {
        var names = typed.Select(FuzzyMatcher.NormalizeForMatching).ToHashSet(StringComparer.Ordinal);
        var ranked = rows.Select(row => (Row: row, At: of(row))).OrderByDescending(item => item.At.Score).ThenByDescending(item => item.At.IsOwn).ToArray();
        return ranked.FirstOrDefault(item => item.At.Artist is { } name && names.Contains(FuzzyMatcher.NormalizeForMatching(name))).Row
            ?? ranked.FirstOrDefault(item => item.At.Artist != null && item.At.Score >= 95).Row
            ?? ranked.FirstOrDefault(item => item.At.Score >= least).Row;
    }

    private static bool IsLink(string query) => !query.Trim().Any(char.IsWhiteSpace) &&
        Uri.TryCreate(query.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.Host.Length > 0;

    /// <summary>
    /// The words of a name or of what was typed, without case, accents, apostrophes or punctuation. A sign that stands for a
    /// letter inside a word reads as the letter: "P!nk" is "pink" and "A$AP" is "asap".
    /// </summary>
    public static IReadOnlyList<string> Words(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var words = new List<string>();
        var word = new StringBuilder();
        foreach (var rune in FuzzyMatcher.SignsAsLetters(text).Normalize(NormalizationForm.FormD).EnumerateRunes())
        {
            if (rune.Value is '\'' or '\u2019' or '\u2018' || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark) continue;
            if (Rune.IsLetterOrDigit(rune)) word.Append(Rune.ToLowerInvariant(rune).ToString());
            else if (word.Length > 0)
            {
                words.Add(word.ToString().Normalize(NormalizationForm.FormC));
                word.Clear();
            }
        }
        if (word.Length > 0) words.Add(word.ToString().Normalize(NormalizationForm.FormC));
        return words;
    }

    private sealed class Choice
    {
        private readonly string typed;
        private readonly IReadOnlyList<string> typedWords;
        private readonly string[] telling;
        private readonly SearchTopCandidate? proposed;
        private readonly IReadOnlyList<SearchTopCandidate> songs;
        private readonly IReadOnlyList<SearchTopCandidate> albums;
        private readonly IReadOnlyList<SearchTopCandidate> artists;
        private readonly SearchTopCandidate[] everything;
        private readonly ILookup<(string Artist, string Title), SearchTopCandidate> copies;
        private readonly Dictionary<string, string?> originals = new(StringComparer.Ordinal);
        private readonly Dictionary<SearchTopCandidate, Match?> matches = new(ReferenceEqualityComparer.Instance);
        private readonly bool titleIsKnown;

        internal Choice(string query, SearchTopCandidate? proposed, IReadOnlyList<SearchTopCandidate> songs,
            IReadOnlyList<SearchTopCandidate> albums, IReadOnlyList<SearchTopCandidate> artists)
        {
            typedWords = Words(query);
            typed = SearchTopName.Name(query);
            telling = typedWords.Where(word => !Joining.Contains(word)).ToArray();
            this.proposed = proposed;
            // The proposed result can stand outside the lists, which each have a limit.
            IReadOnlyList<SearchTopCandidate> With(IReadOnlyList<SearchTopCandidate> listed, SearchTopKind kind) =>
                proposed?.Kind == kind && !listed.Contains(proposed) ? [proposed, .. listed] : listed;
            this.songs = With(songs, SearchTopKind.Song);
            this.albums = With(albums, SearchTopKind.Album);
            this.artists = With(artists, SearchTopKind.Artist);
            everything = [.. this.songs, .. this.albums];
            copies = everything.ToLookup(entry => (entry.Artist, entry.BaseTitle));
            // Many artists have recorded a song called that. Nearly every song people know has dozens of covers, while a
            // line out of a song's lyrics is the title of a handful of uploads at most.
            titleIsKnown = typed.Length > 0 &&
                this.songs.Where(IsTitledItself).Select(song => song.Artist).Distinct(StringComparer.Ordinal).Count() >= 10;
        }

        internal SearchTopCandidate? Pick()
        {
            if (typed.Length == 0) return proposed;
            var found = Own() ?? TitleAndMore() ?? Named() ?? NearlyNamed() ?? Fitting();
            return found == null ? null : SelfTitledBy(found) ?? OwnCopy(found) ?? found;
        }

        // "Blur" by Blur and "Heart" by Heart are named after the band, which is what was typed. So is "Hall and Oates" by
        // Daryl Hall & John Oates.
        private SearchTopCandidate? SelfTitledBy(SearchTopCandidate entry) => entry.Kind == SearchTopKind.Artist || !IsTitled(entry) ? null
            : artists.FirstOrDefault(artist => entry.Name.Artists.Contains(artist.Title, StringComparer.Ordinal) &&
                (IsNamed(artist) || IsTitledItself(entry) && telling.Length > 1 && telling.All(artist.Title.Split(' ').Contains)));

        // The library's own copy of a song or album found on a service.
        private SearchTopCandidate? OwnCopy(SearchTopCandidate entry)
        {
            if (entry.IsOwn || entry.Artist.Length == 0 || entry.Kind is not (SearchTopKind.Song or SearchTopKind.Album)) return null;
            return (entry.Kind == SearchTopKind.Song ? songs : albums).FirstOrDefault(other =>
                other.IsOwn && other.Artist == entry.Artist && other.Name.IsPlainVersion && entry.Name.IsPlainVersion &&
                (other.Title == entry.Title || other.BaseTitle == entry.BaseTitle));
        }

        // The listener's own, and artists people know.
        private SearchTopCandidate? Own()
        {
            var named = artists.Where(IsNamed).ToArray();
            if (named.FirstOrDefault(artist => artist.IsOwn) is { } own) return own;
            var titled = songs.FirstOrDefault(song => song.IsOwn && song.Title == typed)
                ?? albums.FirstOrDefault(album => album.IsOwn && album.Title == typed)
                ?? songs.FirstOrDefault(song => song.IsOwn && IsTitled(song) && song.Name.IsPlainVersion)
                ?? albums.FirstOrDefault(album => album.IsOwn && IsTitled(album))
                ?? songs.FirstOrDefault(song => song.IsOwn && IsTitled(song));
            if (titled != null) return titled;
            // Somebody called "Genes!s" reads the same as Genesis, who is on every service.
            if ((artists.Where(artist => artist.Agreed).MaxBy(artist => artist.Services) ?? named.FirstOrDefault(IsKnown)) is { } known) return known;
            // The listener's artist while the name is still being typed, or one of two names: "hall and oates".
            return proposed is { Kind: SearchTopKind.Artist } && IsSureMatch(proposed) && (proposed.IsOwn || IsKnown(proposed))
                ? proposed : null;
        }

        // Whether at least half of the songs found are this artist's. A name that is also a common title finds songs of
        // that title instead, so half of a long list of albums will do.
        private bool IsKnown(SearchTopCandidate artist)
        {
            double Share(IReadOnlyList<SearchTopCandidate> entries) => entries.Count == 0 ? 0
                : (double)entries.Count(entry => entry.Name.Artists.Contains(artist.Title, StringComparer.Ordinal)) / entries.Count;
            // "Windowlicker" is an artist with a page of songs, and what every service starts with is the one by Aphex Twin.
            return !everything.Any(entry => entry.Agreed && IsTitled(entry) && !entry.Name.Artists.Contains(artist.Title, StringComparer.Ordinal)) &&
                (Share(songs) >= 0.5 || albums.Count >= 20 && Share(albums) >= 0.5);
        }

        private enum Match { Artist, Version }

        // The song or album found by a title typed with its artist, a guest or a version. What fits the words best is
        // often what answered first, such as a leak or somebody's upload, so the most widespread one is taken.
        private SearchTopCandidate? TitleAndMore()
        {
            if (Best(Match.Artist) is { Agreed: true } sure) return sure;
            // "bad habits acoustic" is a version most services know, not a song called Bad Habits by Acoustic Guitar Revival.
            if (Best(Match.Version) is { Agreed: true } known && !everything.Any(entry => entry.Agreed && IsTitledItself(entry))) return known;
            // "good luck babe" is a title, not a song called Good Luck by Babe, and "black pink" a name.
            if (titleIsKnown || artists.Any(artist => IsNamed(artist) && artist.Services > 1)) return null;
            if (Best(Match.Artist) is { } found) return found;
            // Only a version typed: what is titled exactly so is meant unless another is on more services.
            if (everything.Any(entry => entry.Agreed && IsTitledItself(entry)) || Best(Match.Version) is not { } version) return null;
            var titled = everything.Where(IsTitledItself).Select(entry => entry.Services).DefaultIfEmpty(0).Max();
            return version.Services > titled ? version : null;
        }

        private SearchTopCandidate? Best(Match wanted)
        {
            SearchTopCandidate? Of(IReadOnlyList<SearchTopCandidate> entries)
            {
                SearchTopCandidate? best = null;
                // The earlier one stays where they are even.
                foreach (var entry in entries.Where(entry => MatchOf(entry) == wanted))
                    if (best == null || Rank(best).CompareTo(Rank(entry)) < 0) best = entry;
                return best;
            }
            var (song, album) = (Of(songs), Of(albums));
            if (album == null) return song;
            if (song == null) return album;
            // "album" says which of the two is meant.
            if (typedWords.Contains("album")) return album;
            if (IsOriginal(song) != IsOriginal(album)) return IsOriginal(song) ? song : album;
            if (song.Agreed != album.Agreed && (song.Agreed || IsWhole(album))) return song.Agreed ? song : album;
            // "adele 25" is the album at home, not a song called "25." by somebody else.
            if (album.IsOwn && !song.IsOwn && IsWhole(album)) return album;
            if (album.Artist == song.Artist && !IsWhole(album)) return song;
            // A title song is as good a guess as its album, and a single is named after its song. The album was meant when
            // the song is somebody's leak on one service, or when it is a whole album known far more widely.
            var isMeant = album.Services > 1 && song.Services == 1 || album.SongCount >= 7 && album.Services > 2 * song.Services;
            return isMeant && Rank(album).AsTyped >= Rank(song).AsTyped ? album : song;
        }

        // What the services agree on, the version typed or the usual one, then the listener's own, then the most widespread.
        // Of a version only, the one by the artist whose song it is comes first: every service has covers called "Bad Habits
        // (Acoustic)".
        private (int Original, int Sureness, int AsTyped, int Own, int Services) Rank(SearchTopCandidate entry) =>
            (IsOriginal(entry) ? 1 : 0, entry.Sureness, entry.Name.VersionWords.IsSubsetOf(typedWords) ? 1 : 0, entry.IsOwn ? 1 : 0, entry.Services);

        // Whether a version typed is by the artist who has the song without a version note on the most services.
        private bool IsOriginal(SearchTopCandidate entry)
        {
            if (MatchOf(entry) != Match.Version) return false;
            if (!originals.TryGetValue(entry.BaseTitle, out var artist))
                originals[entry.BaseTitle] = artist = everything.Where(other => other.BaseTitle == entry.BaseTitle &&
                    other.Name is { VersionWords.Count: 0, IsImitation: false } && !LeavesOutItsNote(other))
                    .MaxBy(other => (other.Sureness, other.Services))?.Artist;
            return artist == entry.Artist;
        }

        // One service's "All Too Well" is as long as what more services call "All Too Well (10 Minute Version - Unplugged)": the
        // same cover, and no sign that the song is theirs.
        private bool LeavesOutItsNote(SearchTopCandidate plain) => copies[(plain.Artist, plain.BaseTitle)].Any(other => other.Kind == plain.Kind &&
            other.Name.VersionWords.Count > 0 && other.Services > plain.Services && Math.Abs((other.Seconds - plain.Seconds) ?? double.MaxValue) <= 2);

        // Not a single or EP, which are named after their song. A service that doesn't tell the length may stand. Of the
        // library's own the listener may have one song only, so the services tell its length.
        private bool IsWhole(SearchTopCandidate album) => (album.SongCount ?? 7) >= 7 ||
            album.IsOwn && copies[(album.Artist, album.BaseTitle)].Any(copy => copy is { Kind: SearchTopKind.Album, IsOwn: false, SongCount: >= 7 });

        // What was typed beside the whole title: null when a typed word is in none of the names.
        private Match? MatchOf(SearchTopCandidate entry)
        {
            if (!matches.TryGetValue(entry, out var known)) matches[entry] = known = Read(entry);
            return known;
        }

        private Match? Read(SearchTopCandidate entry)
        {
            if (entry.Kind is not (SearchTopKind.Song or SearchTopKind.Album) || IsTitledItself(entry) || entry.Name.IsImitation) return null;
            var title = entry.BaseTitle.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // "thousand years christina perri" leaves out the "A".
            var needed = title.Where(word => !Joining.Contains(word)).DefaultIfEmpty(entry.BaseTitle);
            if (title.Length == 0 || !title.All(typedWords.Contains) && !needed.All(typedWords.Contains)) return null;
            var rest = typedWords.Where(word => !title.Contains(word, StringComparer.Ordinal) && !Joining.Contains(word)).ToArray();
            if (rest.Length == 0) return null;
            // Somebody's upload "Stromae - Racine Carrée Live" isn't a song called Stromae.
            if (entry.Name.HasDash && entry.Artist != entry.BaseTitle && everything.Count(other => other.Artist == entry.BaseTitle) > 1) return null;
            // A version is what its note says, also when somebody called "Dance Instrumental Beat" plays it.
            if (rest.All(entry.Name.Note.Except(entry.Name.Guests).Contains)) return Match.Version;
            // One service leaves out the guests another names on the same song.
            var people = (entry.Kind == SearchTopKind.Song ? copies[(entry.Artist, entry.BaseTitle)].Where(copy => copy.Kind == SearchTopKind.Song) : [entry])
                .SelectMany(copy => copy.OtherNames?.Prepend(copy.Name) ?? [copy.Name])
                .SelectMany(name => name.Guests.Concat(name.ArtistWords)).Distinct(StringComparer.Ordinal).ToArray();
            IReadOnlyList<string> album = entry.Kind == SearchTopKind.Song ? entry.Name.AlbumWords : [];
            static bool Holds(IReadOnlyList<string> names, string word) => names.Any(name => name.StartsWith(word, StringComparison.Ordinal)) ||
                (HasNoWordSpaces(word) ? string.Concat(names).Contains(word, StringComparison.Ordinal) : IsWrittenApart(word, names));
            return rest.Any(word => Holds(people, word)) &&
                rest.All(word => Holds(people, word) || Holds(album, word) || entry.Name.Note.Contains(word, StringComparer.Ordinal)) ? Match.Artist : null;
        }

        private SearchTopCandidate? Named()
        {
            var song = TitledSong();
            if (NearArtist() is { } meant && OutweighsSameSpelling(meant)) return meant;
            if (KnownAlbum(song) is { } album) return album;
            if (song is not { Services: 1, Agreed: false }) return song;
            // On a single service a song called what was typed can be anybody's upload, unless the answer has more by the
            // same artist.
            if (everything.Count(entry => entry.Artist == song.Artist) > 1) return song;
            return NearArtist() == null && !artists.Any(artist => IsNamed(artist) && artist.Services > 2) ? song : null;
        }

        // Whether the artist was meant, though somebody unknown is called or titled a song exactly what was typed:
        // "lana del ray" is on fewer than half the services Lana Del Rey is on. "Led Zeppelin IV" is their album.
        private bool OutweighsSameSpelling(SearchTopCandidate artist) => !titleIsKnown &&
            !artists.Any(other => IsNamed(other) && other.Services * 2 > artist.Services) && !HasNamesake(artist);

        // Whether a song or an album of the artist's own is titled what was typed.
        private bool HasNamesake(SearchTopCandidate artist) =>
            everything.Any(entry => IsTitled(entry) && entry.Name.Artists.Contains(artist.Title, StringComparer.Ordinal));

        private SearchTopCandidate? TitledSong()
        {
            bool IsAsTyped(SearchTopCandidate song) => song.Title == typed || IsTitled(song) && song.Name.IsPlainVersion;
            // "hurt" is what several services start with, not one that all of them have further down.
            if (songs.Where(song => IsAsTyped(song) && (song.Agreed || song.Starts > 1)).MaxBy(song => (song.Sureness, song.Starts)) is { } meant) return meant;
            var first = songs.Take(3).ToArray();
            if (first.FirstOrDefault(song => song.Agreed && IsTitled(song)) is { } agreed) return agreed;
            if (proposed is { Kind: SearchTopKind.Song, Services: > 1 } && proposed.Title == typed) return proposed;
            return first.FirstOrDefault(IsAsTyped) ?? first.FirstOrDefault(IsTitled);
        }

        // A whole album of that title, at least as widespread as the song, whose artist the answer knows better than from
        // this one title.
        private SearchTopCandidate? KnownAlbum(SearchTopCandidate? song)
        {
            var whole = albums.Take(20).Where(album => IsTitled(album) && IsWhole(album)).ToArray();
            if (whole.Length == 0) return null;
            // When the services are surer of one of the two, that is it: "midnights" is the album, "africa" the song. Songs
            // called "Discovery" are near the top of their answers too, but what they start with is the album. A title song
            // they agree on is as good a guess as its album.
            var surest = whole.MaxBy(album => album.Sureness)!;
            // The title song of "Parachutes" is an interlude of 46 seconds. The album is what people know.
            if (song is { Seconds: > 0 and < 90 } && song.Artist == surest.Artist && surest.Services > 1) return surest;
            if (song is { Agreed: true } && songs.Any(entry => entry.Agreed && IsTitled(entry) && entry.Artist == surest.Artist)) return null;
            if (surest.Sureness != (song?.Sureness ?? 0)) return surest.Sureness > (song?.Sureness ?? 0) ? surest : null;
            if (song != null && whole.Any(album => album.Artist == song.Artist)) return null;
            // An album with a title song is what was typed only as much as the song is.
            var known = whole.Where(album => everything.Count(entry => entry.Artist == album.Artist) >= 2 &&
                !songs.Any(entry => IsTitled(entry) && entry.Artist == album.Artist)).ToArray();
            if (known.Length == 0) return null;
            var album = known.MaxBy(entry => entry.Services)!;
            if (album.Services < 0.7 * everything.Max(entry => entry.Services)) return null;
            if (song == null) return album;
            var singles = albums.Where(entry => IsTitled(entry) && entry.Artist == song.Artist && (entry.SongCount ?? 1) < 5);
            return album.Services >= singles.Append(song).Max(entry => entry.Services) ? album : null;
        }

        // Names spelled nearly as typed.
        private SearchTopCandidate? NearlyNamed()
        {
            if (NearArtist() is { } near && !HasNamesake(near)) return near;
            var artist = artists.FirstOrDefault(IsNamed);
            if (artist is { Services: > 2 }) return artist;
            return TitledSong() ?? albums.Take(3).FirstOrDefault(album => album.Title == typed)
                ?? albums.Take(3).FirstOrDefault(IsTitled) ?? artist;
        }

        // "olivia rodrgio" is Olivia Rodrigo: the name is a letter or two away, and either many of the songs found are
        // theirs or they are on about as many services as any artist found.
        private SearchTopCandidate? NearArtist()
        {
            var most = artists.Select(artist => artist.Services).DefaultIfEmpty(1).Max();
            return artists.Take(5).FirstOrDefault(artist =>
                !IsNamed(artist) && IsNear(artist.Title, typed) &&
                (songs.Count(song => song.Name.Artists.Contains(artist.Title, StringComparer.Ordinal)) >= 0.25 * Math.Max(songs.Count, 1) ||
                 artist.Services > 2 && artist.Services >= 0.7 * most));
        }

        // The proposed result when it has every typed word, else the first that has them, else one with a word misspelled.
        private SearchTopCandidate? Fitting()
        {
            // "stromae racine" is in the names of every song on "Racine carrée", and the album is what was typed.
            var isAlbum = albums.Take(3).Any(IsSureMatch);
            SearchTopCandidate[] first = [.. songs.Take(3).Where(song => !isAlbum || !FitsByItsAlbum(song)), .. albums.Take(3)];
            if (first.FirstOrDefault(entry => entry.Agreed && IsSureMatch(entry)) is { } agreed) return agreed;
            // Playlists have any words in their names: "asia" is at the start of one in "Top Asian Music".
            if (proposed != null && IsSureMatch(proposed) && (proposed.Kind != SearchTopKind.Playlist || telling.Length > 1 || proposed.Title == typed)) return proposed;
            // One word is in many names.
            if (telling.Length <= 1) return null;
            return first.FirstOrDefault(IsSureMatch)
                ?? (proposed == null ? first : first.Prepend(proposed)).FirstOrDefault(IsNearlyTyped)
                // "good for u olivia" has words that "good 4 u" doesn't, and it is what the services start with.
                ?? songs.Take(1).FirstOrDefault(song => song.Agreed);
        }

        private bool FitsByItsAlbum(SearchTopCandidate song) => IsSureMatch(song) && !IsSureMatch(song, song.Name.TitleAndArtistWords);

        private bool IsNearlyTyped(SearchTopCandidate entry)
        {
            var names = entry.Title.Split(' ').Concat(entry.Name.Artists.SelectMany(artist => artist.Split(' '))).ToArray();
            return telling.All(word => names.Any(name => name.StartsWith(word, StringComparison.Ordinal) ||
                word.Length >= 4 && name.Length >= 4 && IsWithinTypo(word, name)));
        }

        // Whether every word typed is in the result's own names. A word still being typed counts by its start ("charl" for
        // "Charli"). Small words between names ("walk by griff", "hall and oates") are in no name and decide nothing.
        private bool IsSureMatch(SearchTopCandidate entry) =>
            IsSureMatch(entry, entry.Kind is SearchTopKind.Artist or SearchTopKind.Playlist ? Words(entry.Title) : entry.Name.AllWords);

        private bool IsSureMatch(SearchTopCandidate entry, IReadOnlyList<string> named)
        {
            var words = telling.Length == 0 ? typedWords : telling;
            if (words.Count == 0) return true;
            // A name written with signs, "AC/DC" typed as "acdc", matches as one run of letters. The run starts where a word
            // does: "halo" is in the middle of "Alphalove" and says nothing about it.
            var joined = string.Concat(named);
            return words.All(word =>
            {
                // "24k magic album" says which of the two is meant.
                if (word == "album" && entry.Kind == SearchTopKind.Album && words.Count > 1) return true;
                if (named.Any(name => name.StartsWith(word, StringComparison.Ordinal))) return true;
                if (word.Length < 3) return false;
                if (HasNoWordSpaces(word)) return joined.Contains(word, StringComparison.Ordinal);
                var at = 0;
                foreach (var name in named)
                {
                    if (joined.AsSpan(at).StartsWith(word, StringComparison.Ordinal)) return true;
                    at += name.Length;
                }
                return false;
            });
        }

        // "black pink" is BLACKPINK, and "beatles" The Beatles.
        private bool IsNamed(SearchTopCandidate artist) => artist.Title == typed ||
            WithoutArticle(artist.Title) == WithoutArticle(typed) || artist.Title.Replace(" ", "") == typed.Replace(" ", "");

        // "good kid maad city" is "good kid, m.A.A.d city".
        private bool IsTitled(SearchTopCandidate entry) =>
            WithoutArticle(entry.BaseTitle) == WithoutArticle(typed) || entry.Title.Replace(" ", "") == typed.Replace(" ", "");

        // The same without help from the version note. "Clair de lune (Debussy)" has a title and more, as it was typed.
        private bool IsTitledItself(SearchTopCandidate entry) => IsTitled(entry) &&
            (entry.Name.Note.Count == 0 || WithoutArticle(entry.BaseTitle) == WithoutArticle(typed));
    }

    // Scripts that write their words without spaces between them, such as Japanese, Chinese or Thai.
    private static bool HasNoWordSpaces(string text) => text.Any(character => character >= '\u2E80' || character is >= '\u0E00' and <= '\u0EFF');

    // "acdc" is AC/DC, whose name is two words. "taylors" is not in Taylor Swift.
    private static bool IsWrittenApart(string word, IReadOnlyList<string> names)
    {
        for (var first = 0; first < names.Count; first++)
        {
            var at = 0;
            for (var next = first; next < names.Count && at < word.Length && word.AsSpan(at).StartsWith(names[next], StringComparison.Ordinal); next++)
                at += names[next].Length;
            if (at == word.Length) return true;
        }
        return false;
    }

    private static string WithoutArticle(string name) => name.StartsWith("the ", StringComparison.Ordinal) ? name[4..] : name;

    // Whether two names are a slip of the finger apart: one letter, or two in a longer name.
    private static bool IsNear(string first, string second)
    {
        (first, second) = (first.Replace(" ", ""), second.Replace(" ", ""));
        return Math.Min(first.Length, second.Length) >= 5 && first != second && IsWithinTypo(first, second);
    }

    private static bool IsWithinTypo(string first, string second)
    {
        var limit = Math.Min(first.Length, second.Length) < 10 ? 1 : 2;
        if (Math.Abs(first.Length - second.Length) > limit) return false;
        // Letters changed, left out, added or swapped with their neighbour, row by row.
        int[] before = [], last = Enumerable.Range(0, second.Length + 1).ToArray();
        for (var row = 0; row < first.Length; row++)
        {
            var next = new int[second.Length + 1];
            next[0] = row + 1;
            for (var column = 0; column < second.Length; column++)
            {
                var steps = Math.Min(Math.Min(next[column] + 1, last[column + 1] + 1), last[column] + (first[row] == second[column] ? 0 : 1));
                if (row > 0 && column > 0 && first[row] == second[column - 1] && first[row - 1] == second[column])
                    steps = Math.Min(steps, before[column - 1] + 1);
                next[column + 1] = steps;
            }
            (before, last) = (last, next);
        }
        return last[second.Length] <= limit;
    }
}
