namespace allstarr.Services.Common;

public static partial class SearchRelevanceRanker
{
    [System.Text.RegularExpressions.GeneratedRegex(@"(?:[#(\[]|\s[-–—:]\s)([^)\]]+)")]
    private static partial System.Text.RegularExpressions.Regex VersionSegmentRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(edit|demo|outtake)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex OtherVersionRegex();

    public static double Score(string query, string name, string? artist = null, string? album = null,
        string? albumArtist = null, CancellationToken cancellationToken = default) => Score(query, name, artist, album, albumArtist, null, cancellationToken);

    private static double Score(string query, string name, string? artist, string? album,
        string? albumArtist, IEnumerable<string>? alternateTitles, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(query) || string.IsNullOrWhiteSpace(name)) return 0;
        var queryTokens = Tokens(query);
        if (queryTokens.Count == 0 || Tokens(name).Count == 0) return 0;
        var typedBesideArtist = TypedBesideArtist(queryTokens, artist, albumArtist);
        var fit = TitleFit(query, name, artist, typedBesideArtist, queryTokens, cancellationToken);
        foreach (var alias in (alternateTitles ?? []).Take(8).Where(value =>
                     !string.IsNullOrWhiteSpace(value) && value.Length <= 500 && value == value.Trim() && !value.Any(char.IsControl)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = TitleFit(query, alias, artist, typedBesideArtist, queryTokens, cancellationToken);
            if (candidate.Score > fit.Score || candidate.Score == fit.Score && candidate.MatchesMainArtist)
                fit = candidate;
        }
        var (score, matchesMainArtist) = fit;
        if (typedBesideArtist.Count > 0 && !string.IsNullOrWhiteSpace(album) && NamedAlbumFit(typedBesideArtist, album) is > 0 and var albumFit)
            (score, matchesMainArtist) = (Math.Max(score, albumFit), true);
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
        score += Math.Min(15, variants.Intersect(requestedVariants).Count() * 10);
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
    }

    private static (double Score, bool MatchesMainArtist) TitleFit(
        string query, string name, string? artist, IReadOnlyList<HashSet<string>> typedBesideArtist, IReadOnlySet<string> queryTokens,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var nameTokens = Tokens(name);
        if (nameTokens.Count == 0) return (0, false);
        // A title substring alone must not satisfy the artist portion of a combined query.
        var titleCoverage = (double)queryTokens.Count(nameTokens.Contains) / queryTokens.Count;
        var titleScore = Similarity(query, name, cancellationToken);
        if (nameTokens.IsProperSubsetOf(queryTokens) || EndsInsideATypedWord(query, name, nameTokens, queryTokens)) titleScore *= titleCoverage;
        var combined = Tokens($"{name} {artist}");
        var matched = queryTokens.Count(combined.Contains);
        var coverageScore = 100 * (0.9 * matched / queryTokens.Count + 0.1 * matched / combined.Count);
        var combinedScore = Similarity(query, $"{name} {artist}", cancellationToken);
        if (combined.IsProperSubsetOf(queryTokens) || EndsInsideATypedWord(query, $"{name} {artist}", combined, queryTokens))
            combinedScore *= (double)matched / queryTokens.Count;
        var score = Math.Max(titleScore, Math.Max(coverageScore, combinedScore));

        if (typedBesideArtist.Count == 0) return (score, false);
        var artistTitleCoverage = typedBesideArtist.Max(typed => (double)typed.Count(nameTokens.Contains) / typed.Count);
        // "Views" is what "drake views" asks for; "Views From the 6" only has the word in it. A version named after the title
        // has its own rules.
        var saysMore = !Tokens(VersionSegmentRegex().Replace(name, " ")).IsSubsetOf(queryTokens);
        score = Math.Max(score, 100 * artistTitleCoverage) + (saysMore ? TitleSaysMore : 30) * artistTitleCoverage;

        return (score, artistTitleCoverage > 0);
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

    // One five-point step below a title that is exactly what was typed beside the artist.
    private const double TitleSaysMore = 25;

    /// <summary>
    /// What was typed beside the song's main artist, once for every credit that was typed in full. Only complete main-artist
    /// credits supply artist context; title annotations cannot supply it. "The" may be left out of an artist's name.
    /// </summary>
    private static List<HashSet<string>> TypedBesideArtist(IReadOnlySet<string> queryTokens, string? artist, string? albumArtist)
    {
        var typed = new List<HashSet<string>>(2);
        foreach (var credit in new[] { artist, albumArtist })
        {
            if (FuzzyMatcher.SplitCredits(credit).FirstOrDefault() is not { } name || string.IsNullOrWhiteSpace(name)) continue;
            var tokens = Tokens(name);
            if (tokens.Count > 1 && !queryTokens.Contains("the")) tokens.Remove("the");
            if (tokens.Count > 0 && tokens.IsProperSubsetOf(queryTokens)) typed.Add(queryTokens.Except(tokens).ToHashSet(StringComparer.Ordinal));
        }
        return typed;
    }

    // "tame impala currents" asks for the songs of that album. They come right after the artist's songs of that title and
    // before others that only carry both names. An album that has more words in its name than were typed counts for less.
    private static double NamedAlbumFit(IReadOnlyList<HashSet<string>> typedBesideArtist, string album)
    {
        var tokens = Tokens(album);
        return typedBesideArtist.Max(typed => !typed.IsSubsetOf(tokens) ? 0 : typed.Count == tokens.Count ? 100 + TitleSaysMore : 105);
    }

    public static double ScoreSong(string query, string title, string? artist, string? album = null,
        string? albumArtist = null, double? durationSeconds = null, bool provenRecording = false,
        bool hasKnownDurationVersion = false, CancellationToken cancellationToken = default) =>
        ScoreSong(query, title, artist, album, albumArtist, durationSeconds, provenRecording, hasKnownDurationVersion, null, cancellationToken);

    private static double ScoreSong(string query, string title, string? artist, string? album,
        string? albumArtist, double? durationSeconds, bool provenRecording,
        bool hasKnownDurationVersion, IEnumerable<string>? alternateTitles, CancellationToken cancellationToken)
    {
        var score = Score(query, title, artist, album, albumArtist, alternateTitles, cancellationToken);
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
        var words = Tokens(string.Join(' ', name, artist, albumArtist));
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
        return tags;
    }

    private static string Compact(string text) =>
        string.Concat(text.Where(character => !char.IsWhiteSpace(character))).ToLowerInvariant();

    // Stable sorting keeps local results first only on ties, then preserves each source's order.
    public static List<T> Merge<T>(IEnumerable<T> local, IEnumerable<T> external, Func<T, double> score) =>
        local.Concat(external).OrderByDescending(score).ToList();
}
