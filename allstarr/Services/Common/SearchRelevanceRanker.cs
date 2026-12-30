namespace allstarr.Services.Common;

public static partial class SearchRelevanceRanker
{
    [System.Text.RegularExpressions.GeneratedRegex(@"(?:[#(\[]|\s[-–—:]\s)([^)\]]+)")]
    private static partial System.Text.RegularExpressions.Regex VersionSegmentRegex();

    // Leaks are numbered and labelled by what kind of file they are: "Umbrella [V2] [OG File]".
    [System.Text.RegularExpressions.GeneratedRegex(@"\b(edit|demo|outtake|og file|snippet|flip|bootleg|mash-?up|v\d+(?:\.\d+)?)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex OtherVersionRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\[(?:v\d+(?:\.\d+)?|og file)\]", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex LeakLabelsRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"[\(\[]\s*(?:feat\.?|ft\.?|featuring|with)\s+(?<who>[^\)\]]+)[\)\]]|\s(?:feat\.?|ft\.?|featuring)\s+(?<who>[^\(\)\[\]]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex GuestsInTitleRegex();

    public static double Score(string query, string name, string? artist = null, string? album = null,
        string? albumArtist = null, CancellationToken cancellationToken = default) =>
        Score(query, name, artist, album, albumArtist, null, null, cancellationToken);

    // A name written with signs is typed either way: "P!nk" as "pink", "Hey!Say!JUMP" without them.
    private static double Score(string query, string name, string? artist, string? album,
        string? albumArtist, IEnumerable<string>? alternateTitles, IEnumerable<string>? otherCredits, CancellationToken cancellationToken)
    {
        (name, album) = (FuzzyMatcher.StarsAsTyped(name, query) ?? "", FuzzyMatcher.StarsAsTyped(album, query));
        var score = ScoreAsWritten(query, name, artist, album, albumArtist, alternateTitles, otherCredits, cancellationToken);
        static string? Read(string? text) => text == null ? null : FuzzyMatcher.SignsAsLetters(text);
        var (readName, readArtist, readAlbumArtist) = (Read(name), Read(artist), Read(albumArtist));
        return readName == name && readArtist == artist && readAlbumArtist == albumArtist ? score : Math.Max(score,
            ScoreAsWritten(Read(query)!, readName!, readArtist, album, readAlbumArtist, alternateTitles, otherCredits, cancellationToken));
    }

    private static double ScoreAsWritten(string query, string name, string? artist, string? album,
        string? albumArtist, IEnumerable<string>? alternateTitles, IEnumerable<string>? otherCredits, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(query) || string.IsNullOrWhiteSpace(name)) return 0;
        var queryTokens = Tokens(query);
        if (queryTokens.Count == 0 || Tokens(name).Count == 0) return 0;
        var guests = Guests(name, artist, otherCredits);
        var typedBesideCredits = TypedBesideCredits(queryTokens, artist, albumArtist, guests);
        var littleWords = LittleWords(query);
        // The label of a leak costs points below, so it doesn't also count as more words in the title.
        var fit = Fit(LeakLabelsRegex().Replace(name, " ") is var unlabelled && Tokens(unlabelled).Count > 0 ? unlabelled : name);
        foreach (var alias in (alternateTitles ?? []).Take(8).Where(value =>
                     !string.IsNullOrWhiteSpace(value) && value.Length <= 500 && value == value.Trim() && !value.Any(char.IsControl)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = Fit(alias);
            if (candidate.Score > fit.Score || candidate.Score == fit.Score && candidate.MatchesMainArtist)
                fit = candidate;
        }
        var (score, matchesMainArtist) = fit;
        if (typedBesideCredits.Any(typed => typed.ByMainArtist) && !string.IsNullOrWhiteSpace(album) &&
            NamedAlbumFit(typedBesideCredits, album) is > 0 and var albumFit)
            (score, matchesMainArtist) = (Math.Max(score, albumFit), true);
        else if (typedBesideCredits.Count == 0 && !string.IsNullOrWhiteSpace(album) && IsTypedWithAlbum(queryTokens, name, album))
            score = Math.Max(score, 100);
        cancellationToken.ThrowIfCancellationRequested();

        var requestedVariants = VariantTags(query, requireDecoration: false);
        var variants = VariantTags(name, requireDecoration: true);
        if (!FuzzyMatcher.HasOtherRemixer(name, artist, albumArtist)) variants.Remove("remix");
        var unrequested = variants.Except(requestedVariants).Count();
        score = Math.Max(0, score - Math.Min(30, unrequested * 15));
        var special = FuzzyMatcher.SpecialEditionTags(name).Where(tag =>
            !tag.StartsWith("remix:", StringComparison.Ordinal) &&
            (tag != "remix" || FuzzyMatcher.HasOtherRemixer(name, artist, albumArtist)));
        if (special.Select(Compact).Where(variants.Contains).Except(requestedVariants).Any()) score = Math.Max(0, score - 15);
        score += Math.Min(15, variants.Intersect(requestedVariants).Count() * VersionTyped);
        var recordingText = string.Join(" ", name, artist, albumArtist, album);
        if (FuzzyMatcher.BackingRecordingTags(recordingText).Except(FuzzyMatcher.BackingRecordingTags(query)).Any() ||
            FuzzyMatcher.HasCoverRecordingLabel(recordingText) &&
            !FuzzyMatcher.HasCoverRecordingLabel(query))
            score = Math.Max(0, score - 25);
        if (!matchesMainArtist && FuzzyMatcher.NormalizeForMatching(artist ?? "") == "various artists")
            score = Math.Max(0, score - 15);
        if (FuzzyMatcher.IsContinuousMixExcerpt(name, album) &&
            !FuzzyMatcher.IsContinuousMixExcerpt(query) && !queryTokens.Contains("mixed"))
            score = Math.Max(0, score - 15);

        // Small scoring differences are comparable; stable merges and provider priority resolve them.
        return Math.Round(score / 5, MidpointRounding.AwayFromZero) * 5;

        (double Score, bool MatchesMainArtist) Fit(string title)
        {
            var found = TitleFit(query, title, artist, guests, typedBesideCredits, queryTokens, cancellationToken);
            return IsScatteredOver(title, littleWords) ? (Math.Max(0, found.Score - Scattered), found.MatchesMainArtist) : found;
        }
    }

    // What a title that only has the typed words somewhere in it loses, a step more than the label of a leak.
    private const double Scattered = 20;

    /// <summary>
    /// The words of a search that is all little words, or none. "You for me" is what a song is called; in "You Never Do a
    /// Thing for Me" the words only happen to be there. "Thinking loud" still says which song is meant, and so do short
    /// words in scripts that need few letters.
    /// </summary>
    private static string[] LittleWords(string query) =>
        WordsInOrder(query) is { Length: > 1 } words && words.All(word => word.Length <= 3 && System.Text.Ascii.IsValid(word)) ? words : [];

    private static bool IsScatteredOver(string title, string[] typed)
    {
        if (typed.Length == 0) return false;
        var words = WordsInOrder(title);
        return typed.All(words.Contains) && !words.All(typed.Contains) &&
            !$" {string.Join(' ', words)} ".Contains($" {string.Join(' ', typed)} ", StringComparison.Ordinal);
    }

    // "You me" is typed for "You & Me" too.
    private static string[] WordsInOrder(string text) => FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.StripDecorators(text))
        .Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(word => word is not ("and" or "the" or "a")).ToArray();

    private static (double Score, bool MatchesMainArtist) TitleFit(string query, string name, string? artist,
        IReadOnlyCollection<HashSet<string>> guests, IReadOnlyList<TypedTitle> typedBesideCredits, IReadOnlySet<string> queryTokens,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var nameTokens = Tokens(name);
        if (nameTokens.Count == 0) return (0, false);
        // A title substring alone must not satisfy the artist portion of a combined query.
        var titleCoverage = (double)queryTokens.Count(nameTokens.Contains) / queryTokens.Count;
        var titleScore = Similarity(query, name, cancellationToken);
        if (nameTokens.IsProperSubsetOf(queryTokens) || EndsInsideATypedWord(query, name, nameTokens, queryTokens)) titleScore *= titleCoverage;
        double Coverage(HashSet<string> words)
        {
            var matched = queryTokens.Count(words.Contains);
            return 100 * (0.9 * matched / queryTokens.Count + 0.1 * matched / words.Count);
        }
        var combined = Tokens($"{name} {artist}");
        var coverageScore = Coverage(combined);
        if (guests.Count > 0) coverageScore = Math.Max(coverageScore, Coverage(guests.Aggregate(combined.ToHashSet(StringComparer.Ordinal),
            (words, guest) => { words.UnionWith(guest); return words; })) - GuestStep);
        var combinedScore = Similarity(query, $"{name} {artist}", cancellationToken);
        if (combined.IsProperSubsetOf(queryTokens) || EndsInsideATypedWord(query, $"{name} {artist}", combined, queryTokens))
            combinedScore *= (double)queryTokens.Count(combined.Contains) / queryTokens.Count;
        var score = Math.Max(titleScore, Math.Max(coverageScore, combinedScore));

        // "Dancing Queen" is all title, so a cover of it by Queen isn't what was typed with its artist.
        if (typedBesideCredits.Count == 0 || nameTokens.SetEquals(queryTokens)) return (score, false);
        // "Views" is what "drake views" asks for; "Views From the 6" only has the word in it. A version named after the title
        // has its own rules.
        var saysMore = !Tokens(VersionSegmentRegex().Replace(name, " ")).IsSubsetOf(queryTokens);
        var (best, byMainArtist) = (score, false);
        foreach (var typed in typedBesideCredits)
        {
            var typedCoverage = (double)typed.Words.Count(nameTokens.Contains) / typed.Words.Count;
            if (typedCoverage == 0) continue;
            if (typed.IsVersion && !nameTokens.SetEquals(typed.Words))
            {
                // The version counts on its own.
                best = Math.Min(best, score - VersionTyped);
                continue;
            }
            byMainArtist |= typed.ByMainArtist;
            best = Math.Max(best, Math.Max(score, 100 * typedCoverage) + ((saysMore ? TitleSaysMore : TitleAsTyped) -
                (typed.ByMainArtist ? 0 : GuestStep)) * typedCoverage);
        }
        return (best, byMainArtist);
    }

    // "Blind" is found in "blinding lights remix" and "Kesh" in "kesha tik tok", but neither was typed: a shorter name that
    // stops in the middle of a typed word counts only for the words it has whole. The other way round is somebody still
    // typing, and stays a fit.
    private static bool EndsInsideATypedWord(string query, string name, HashSet<string> nameTokens, IReadOnlySet<string> queryTokens)
    {
        if (nameTokens.IsSubsetOf(queryTokens)) return false;
        var (typed, text) = (FuzzyMatcher.NormalizeForMatching(query), FuzzyMatcher.NormalizeForMatching(name));
        return text.Length < typed.Length && typed.Contains(text, StringComparison.Ordinal) &&
            text.All(character => character == ' ' || IsWordLetter(character));
    }

    private const double TitleAsTyped = 30;
    private const double VersionTyped = 10;
    // One five-point step below a title that is exactly what was typed beside the artist.
    private const double TitleSaysMore = 25;
    // A guest counts for less than the song's own artist, so "sza" lists her own songs before those she sings a verse on.
    private const double GuestStep = 5;
    private const int GuestsRead = 8;

    // Services name a guest in the song's credits, in its title ("Levitating (feat. DaBaby)") or in both.
    private static HashSet<string>[] Guests(string name, string? artist, IEnumerable<string>? otherCredits) =>
        FuzzyMatcher.SplitCredits(artist).Skip(1).Concat(otherCredits ?? [])
            .Concat(GuestsInTitle(name))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(GuestsRead).Select(Tokens).Where(words => words.Count > 0).ToArray();

    private static IEnumerable<string> GuestsInTitle(string title) =>
        GuestsInTitleRegex().Matches(title).SelectMany(match => FuzzyMatcher.SplitCredits(match.Groups["who"].Value));

    /// <summary>Everybody a song names beside its main artist, in its credits or its title.</summary>
    internal static IEnumerable<string> GuestsOf(string title, string? artist) => FuzzyMatcher.SplitCredits(artist).Skip(1).Concat(GuestsInTitle(title));

    /// <param name="Words">What was typed beside the names of the song's artists.</param>
    /// <param name="ByMainArtist">Whether the main artist is among the names typed, or only a guest.</param>
    private readonly record struct TypedTitle(HashSet<string> Words, bool ByMainArtist)
    {
        /// <summary>"Acoustic" beside a name asks for a version; it isn't the title of every acoustic song by a band of that name.</summary>
        internal bool IsVersion { get; } = Words.All(word => FuzzyMatcher.SemanticVersionTags(word).Count > 0 || OtherVersionRegex().IsMatch(word));
    }

    /// <summary>
    /// What was typed beside the song's artists, once for every credit of the main artist that was typed in full, or else
    /// beside its guests ("umbrella jay z"). Only complete credits supply artist context; title annotations cannot supply it.
    /// "The" may be left out of an artist's name.
    /// </summary>
    private static List<TypedTitle> TypedBesideCredits(IReadOnlySet<string> queryTokens, string? artist, string? albumArtist,
        IReadOnlyCollection<HashSet<string>> guests)
    {
        var typed = new List<TypedTitle>(2);
        if (queryTokens.Count < 2) return typed;
        var guestWords = guests.Where(words => words.IsSubsetOf(queryTokens)).SelectMany(words => words).ToHashSet(StringComparer.Ordinal);
        // A band may have a comma or an "and" in its name ("Earth, Wind & Fire"), so the whole credit is tried as well.
        foreach (var name in new[] { artist, albumArtist }.SelectMany(credit => new[] { FuzzyMatcher.SplitCredits(credit).FirstOrDefault(), credit })
                     .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var tokens = Tokens(name!);
            if (tokens.Count > 1 && !queryTokens.Contains("the")) tokens.Remove("the");
            if (tokens.Count == 0 || !tokens.IsProperSubsetOf(queryTokens)) continue;
            var left = queryTokens.Except(tokens).ToHashSet(StringComparer.Ordinal);
            var title = left.Except(guestWords).ToHashSet(StringComparer.Ordinal);
            typed.Add(new(title.Count > 0 ? title : left, true));
        }
        if (typed.Count == 0 && guestWords.Count > 0 && queryTokens.Except(guestWords).ToHashSet(StringComparer.Ordinal) is { Count: > 0 } beside)
            typed.Add(new(beside, false));
        return typed;
    }

    // "tame impala currents" asks for the songs of that album. They come right after the artist's songs of that title and
    // before others that only carry both names. An album that has more words in its name than were typed counts for less.
    private static double NamedAlbumFit(IReadOnlyList<TypedTitle> typedBesideCredits, string album)
    {
        var tokens = Tokens(album);
        return typedBesideCredits.Where(typed => typed.ByMainArtist)
            .Max(typed => !typed.Words.IsSubsetOf(tokens) ? 0 : typed.Words.Count == tokens.Count ? 100 + TitleSaysMore : 105);
    }

    // "let it go frozen" and "city of stars la la land": songs of films are asked for by the film, which is only in the album.
    private static bool IsTypedWithAlbum(HashSet<string> queryTokens, string name, string album)
    {
        if (queryTokens.Count < 2) return false;
        var title = Tokens(name);
        return title.Count > 0 && title.IsProperSubsetOf(queryTokens) && queryTokens.Except(title).ToHashSet(StringComparer.Ordinal).IsSubsetOf(Tokens(album));
    }

    public static double ScoreSong(string query, string title, string? artist, string? album = null,
        string? albumArtist = null, double? durationSeconds = null, bool provenRecording = false,
        bool hasKnownDurationVersion = false, IEnumerable<string>? guests = null, CancellationToken cancellationToken = default) =>
        ScoreSong(query, title, artist, album, albumArtist, durationSeconds, provenRecording, hasKnownDurationVersion, null, guests, cancellationToken);

    private static double ScoreSong(string query, string title, string? artist, string? album,
        string? albumArtist, double? durationSeconds, bool provenRecording,
        bool hasKnownDurationVersion, IEnumerable<string>? alternateTitles, IEnumerable<string>? otherCredits,
        CancellationToken cancellationToken)
    {
        var score = Score(query, title, artist, album, albumArtist, alternateTitles, otherCredits, cancellationToken);
        if (durationSeconds is > 0 and < 60) score = Math.Max(0, score - 30);
        else if (durationSeconds is not > 0 && hasKnownDurationVersion) score = Math.Max(0, score - 25);
        // Recording evidence breaks relevance ties without overtaking the next relevance band.
        return score + (provenRecording && score > 0 ? 1 : 0);
    }

    public static string RecordingTitle(string title, string? artist = null, string? albumArtist = null)
    {
        var separator = title.IndexOf(" - ", StringComparison.Ordinal);
        if (separator > 0)
        {
            var prefix = FuzzyMatcher.NormalizeForMatching(title[..separator]);
            if (new[] { artist, albumArtist }.Any(value =>
                    FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.SplitCredits(value).FirstOrDefault() ?? "") == prefix))
                title = title[(separator + 3)..];
        }
        return FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.SearchQuery(title));
    }

    /// <summary>
    /// Whether this is what was typed: every word of it is in the title or the artists, the last one perhaps not finished
    /// yet, and it isn't a live, demo or other version nobody asked for. The album doesn't count: tribute albums carry the
    /// name of the artist they cover.
    /// </summary>
    public static bool Fits(string query, string name, string? artist = null, string? albumArtist = null)
    {
        var typed = FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.StripDecorators(query)).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var words = Tokens(string.Join(' ', FuzzyMatcher.StarsAsTyped(name, query), artist, albumArtist));
        return typed.Length > 0 && typed[..^1].All(words.Contains) &&
            words.Any(word => word.StartsWith(typed[^1], StringComparison.Ordinal)) &&
            !VariantTags(name, requireDecoration: true).Except(VariantTags(query, requireDecoration: false)).Any();
    }

    // A fit for letters that only occur in the middle of a word.
    private const double InsideAWord = 50;

    // The shared similarity takes any run of letters for a match, so "halo" would fit "Alphalove" as well as "Halo Infinite".
    // Somebody searching types the beginning of a word.
    private static double Similarity(string query, string name, CancellationToken cancellationToken)
    {
        double similarity = FuzzyMatcher.CalculateSearchSimilarityAggressive(query, name, cancellationToken);
        if (similarity is <= InsideAWord or >= 100) return similarity;
        var (typed, text) = (FuzzyMatcher.NormalizeForMatching(query), FuzzyMatcher.NormalizeForMatching(name));
        return typed.Length > 0 && text.Length > 0 && (typed.Length < text.Length ? OnlyInsideWords(text, typed) : OnlyInsideWords(typed, text))
            ? InsideAWord : similarity;
    }

    private static bool OnlyInsideWords(string text, string part)
    {
        var at = text.IndexOf(part, StringComparison.Ordinal);
        if (at < 0) return false;
        for (; at >= 0; at = at + 1 < text.Length ? text.IndexOf(part, at + 1, StringComparison.Ordinal) : -1)
            if (at == 0 || !IsWordLetter(text[at - 1]) || !IsWordLetter(text[at])) return false;
        return true;
    }

    // Latin, Greek and Cyrillic. Other scripts write words together or join an article to them.
    private static bool IsWordLetter(char character) => character < '\u0530' && char.IsLetterOrDigit(character);

    private static HashSet<string> Tokens(string text) =>
        FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.StripDecorators(text))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);

    private static HashSet<string> VariantTags(string text, bool requireDecoration)
    {
        var tags = FuzzyMatcher.SpecialEditionTags(text)
            .Where(tag => tag is not ("remix" or "cover") && !tag.StartsWith("remix:", StringComparison.Ordinal))
            .Select(Compact).ToHashSet(StringComparer.Ordinal);
        var segments = requireDecoration
            ? VersionSegmentRegex().Matches(text).Select(match => match.Groups[1].Value)
            : [text];
        foreach (var segment in segments)
        {
            var named = FuzzyMatcher.SemanticVersionTags(segment);
            tags.UnionWith(named.Where(tag => tag != "original mix" && !tag.StartsWith("remix:", StringComparison.Ordinal)).Select(Compact));
            // A plain "(Edit)" or "(Demo)" is another version too, though matching has no name for it.
            if (named.Count == 0 && OtherVersionRegex().Match(segment) is { Success: true } version) tags.Add(version.Value.ToLowerInvariant());
        }
        // "[V3] [OG File]" is one leak, and its whole file, so it stands level with "[V2]".
        if (tags.Contains("og file") && tags.Any(tag => tag.Length > 1 && tag[0] == 'v' && char.IsAsciiDigit(tag[1]))) tags.Remove("og file");
        return tags;
    }

    private static string Compact(string text) =>
        string.Concat(text.Where(character => !char.IsWhiteSpace(character))).ToLowerInvariant();
}
