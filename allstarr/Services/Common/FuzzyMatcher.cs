using System.Text;

namespace allstarr.Services.Common;

public static partial class FuzzyMatcher
{
    public static string StripBestVersionPrefix(string title) => title.TrimStart().TrimStart('⭐', '\uFE0F').TrimStart();

    private const int StackallocLevenshteinLimit = 128;

    // Every note in a title begins with a bracket or a dash, and every credit has one of these words. Most titles have
    // neither, so none of the expressions below can find anything in them: worth a look before running those for each
    // song of a library.
    private static readonly System.Buffers.SearchValues<char> NoteMarks = System.Buffers.SearchValues.Create("([-–—");
    private static readonly System.Buffers.SearchValues<string> CreditWords =
        System.Buffers.SearchValues.Create(["feat", "ft", "with"], StringComparison.OrdinalIgnoreCase);
    private static readonly System.Buffers.SearchValues<string> CreditSeparators =
        System.Buffers.SearchValues.Create([",", "&", ";", "×", "and", "x", "feat", "ft", "with"], StringComparison.OrdinalIgnoreCase);

    private static bool HasNoNotes(string? title) => System.Text.Ascii.IsValid(title) &&
        !title.AsSpan().ContainsAny(NoteMarks) && !title.AsSpan().ContainsAny(CreditWords);

    // Edition labels adapted from V1ck3s/octo-fiesta, revision 7aab826f13830dd8c5518c1a895666efd88394af.
    // Modified 2026-11-12; see docs/architecture/reference-projects.md#track-label-normalization-notice.
    private const string EditionLabelPattern = @"(?:(?:\d{4}\s+)?(?:digital(?:ly)?\s+)?re-?master(?:ed)?(?:\s+version)?(?:\s+\d{4})?(?:\s+version)?|(?:album|single|lp|original)\s+version)";

    [System.Text.RegularExpressions.GeneratedRegex(@"(?<prefix>[\(\[]|\s+[-–—]\s+)\s*" + EditionLabelPattern + @"\s*(?=[\(\[])", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex NestedEditionDecoratorRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s*[\(\[]\s*" + EditionLabelPattern + @"\s*[\)\]]|\s+[-–—]\s+" + EditionLabelPattern + @"\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex AdditionalEditionDecoratorRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"(?:\s*[\(\[]\s*|(?<=\S)\s+(?:[-–—]\s*)?)\b(feat\.?|ft\.?|with|featuring)\s+[^\)\]]+[\)\]]?", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex FeatDecoratorRegex();

    // Without the song's credits a bare "with" is part of the title ("Stay With Me"); only a bracket or a dash marks it.
    [System.Text.RegularExpressions.GeneratedRegex(@"(?:\s*[\(\[]\s*|(?<=\S)\s+[-–—]\s*)\b(?:feat\.?|ft\.?|with|featuring)\s+[^\)\]]+[\)\]]?|(?<=\S)\s+\b(?:feat\.?|ft\.?|featuring)\s+[^\)\]]+[\)\]]?", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex MarkedFeatDecoratorRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s*[\(\[][^\)\]]*\b(feat\.?|ft\.?|with|featuring)\s+[^\)\]]+[\)\]]", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex ParenthesizedCreditsRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s*(?:[-–—]\s*|[\(\[]\s*)(?:(?:music|songs)\s+)?from\s+(?:[""“‘'][^""”’']+[""”’']|[^\(\)\[\]]+?)(?:[\)\]]|(?=\s*[\(\[]|$))", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex FromAlbumDecoratorRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s*(?:[-–—]\s*|[\(\[]\s*)from\s+(?:the\s+)?(?:animated\s+)?(?:film|movie|series)\s+[^\)\]]+[\)\]]?", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex SeriesDecoratorRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s*-\s*((?:\d{4}\s+)?remaster(?:ed)?(?:\s+\d{4})?|single version|album version|bonus track|bonus|deluxe edition)[^\-]*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex VersionDecoratorRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s*[\[\(]((?:\d{4}\s+)?remaster(?:ed)?(?:\s+\d{4})?|single version|album version|bonus(?: track)?|deluxe(?: edition)?|official|audio|video|lyric)\b[^\]\)]*[\]\)]", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex TypeDecoratorRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(live|acoustic|instrumental|stripped|remix|radio edit|extended(?:[ -]+(?:mix|version))?|club[ -]+mix|original mix|clean|explicit|sped[ -]+up|slowed(?:[ -]+down)?|karaoke|drumless(?:[ -]+edition)?|a[ -]?cap{1,2}ella|nightcore|reverb|8d|bass[ -]*boosted|tribute|cover)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex SemanticVersionRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"[\(\[]([^\)\]]+)[\)\]]")]
    private static partial System.Text.RegularExpressions.Regex BracketedTitlePartRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s+[-–—]\s+([^\(\)\[\]]+?)(?=\s+[-–—]\s+|\s*[\(\[]|$)")]
    private static partial System.Text.RegularExpressions.Regex DashTitlePartRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s+[-–—]\s+(from\b[^\(\)\[\]]+?)(?=\s*[\(\[]|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex FromDashTitlePartRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(?:dj[\s-]+mix|mixed\s+by|continuous[\s-]+mix)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex ContinuousMixRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\bmixed\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex MixedRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s+mixed$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex MixedSuffixRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(karaoke|instrumental|originally (?:performed )?by|in the style of|backing track|sing[- ]?along)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex BackingRecordingRegex();

    // How karaoke copies are marked where they are sold most: "(MR)" is the backing track, "(-1키)" and "(+2 Key)" the same in
    // another key.
    [System.Text.RegularExpressions.GeneratedRegex(@"\boff[- ]?vocal\b|カラオケ|オフボーカル|노래방|[\(\[]\s*(?:(?-i:MR)|[-–+±]\s*\d{1,2}\s*(?:키|key)|key\s*[-–+±]\s*\d{1,2}|[남여]자?\s*키)\s*[\)\]]", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex KaraokeCopyRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(?:tribute|made famous by|covers?|lullaby|music[ -]+box|bossa[ -]+nova[ -]+version|8[ -]?bit(?:[ -]+version)?)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex CoverRecordingRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(?:clean|edited|radio[\s-]+edit|censored)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex CleanRecordingRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"^\s*(?:feat(?:uring)?\.?|ft\.?|with)\s+", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex CreditPrefixRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"[\(\[:,/–—]|\s-\s")]
    private static partial System.Text.RegularExpressions.Regex TitleNoteRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"(?:[\(\[](?<label>[^\(\)\[\]]*?\bremix)\b|\s+[-–—]\s+(?<label>(?:(?!\s+[-–—]\s+)[^\(\)\[\]])*?\bremix)\b)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex RemixLabelRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"(?:[\(\[](?<label>[^\(\)\[\]]*?\b(?:mix|edit))\b|\s+[-–—]\s+(?<label>(?:(?!\s+[-–—]\s+)[^\(\)\[\]])*?\b(?:mix|edit))\b)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex MixLabelRegex();

    // \w already keeps non-spacing marks; spacing vowel signs (Devanagari "ी") are part of their word too.
    [System.Text.RegularExpressions.GeneratedRegex(@"[^\w\s\p{Mc}]")]
    private static partial System.Text.RegularExpressions.Regex PunctuationRegex();

    // Hyphens and dashes other than "-", such as the U+2010 in "Spider‐Man", separate words the same way.
    [System.Text.RegularExpressions.GeneratedRegex(@"[-\u2010-\u2015\u2212\uFE58\uFE63\uFF0D]")]
    private static partial System.Text.RegularExpressions.Regex DashRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s+")]
    private static partial System.Text.RegularExpressions.Regex WhitespaceRegex();

    // "Hi, It's Me - EP", "Hi, It's Me (EP)" and, as tags often have it, "Hi, It's Me EP". Not "The EP", which is a title.
    [System.Text.RegularExpressions.GeneratedRegex(@"(?:\s+[-–—]\s*(?:single|e\.?p\.?)|\s*\(\s*(?:single|e\.?p\.?)\s*\)|\s*\[\s*(?:single|e\.?p\.?)\s*\]|(?<=\S)(?<!^\s*the)\s+(?-i:EP|E\.P\.))\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex AlbumFormatSuffixRegex();

    public static string NormalizeAlbumForMatching(string? album) =>
        NormalizeForMatching(StripAlbumFormatSuffix(album));

    private static string StripAlbumFormatSuffix(string? album) =>
        AlbumFormatSuffixRegex().Replace(album ?? string.Empty, string.Empty);

    /// <summary>
    /// What says whether two album titles are the same. Matching drops every sign, which would leave "÷ (Deluxe)" and
    /// "× (Deluxe)" both as "deluxe"; those that can be a title of their own stay here.
    /// </summary>
    public static string AlbumTitleKey(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        var key = NormalizeForMatching(title);
        var signs = string.Concat(title.Where(character => character is '+' or '=' or '×' or '÷'));
        return signs.Length > 0 ? $"{key} {signs}".TrimStart() : key.Length > 0 ? key : title.Trim();
    }

    /// <summary>An album title without the format a service appends to it, as in "Hi, It's Me - EP".</summary>
    public static string WithoutAlbumFormat(string? album) => StripAlbumFormatSuffix(album).Trim();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s*[\(\[](?:explicit|clean)(?:\s+version)?[\)\]]\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex AlbumRatingRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s*[\(\[](?:explicit|clean|edited)(?:\s+(?:album\s+)?version)?[\)\]]\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex SongRatingRegex();

    /// <summary>A song title without the "(Explicit Version)" or "(Edited)" that tells an album's two editions apart.</summary>
    internal static string WithoutRating(string title) =>
        SongRatingRegex().Replace(title, string.Empty) is { Length: > 0 } plain ? plain : title;

    /// <summary>
    /// An album title without the "(Explicit)" or "(Clean)" that tells one service's two editions apart, and without its format.
    /// </summary>
    public static string PlainAlbumTitle(string? album) =>
        WithoutAlbumFormat(AlbumRatingRegex().Replace(album ?? string.Empty, string.Empty)) is { Length: > 0 } plain ? plain : (album ?? string.Empty).Trim();

    // "(Expanded Edition)", "[Extended Version]", "(Standard US Version)", "(Original Motion Picture Soundtrack)", ": Original Score".
    [System.Text.RegularExpressions.GeneratedRegex(@"\s*[\(\[](?:[^\(\)\[\]]*\b(?:edition|soundtrack|score)\b[^\(\)\[\]]*|super\s+deluxe|extended(?:\s+version)?|(?:(?:standard|international|u\.?s\.?a?\.?|u\.?k\.?|eu|european|japan(?:ese)?)\s+)+version)[\)\]]\s*$|\s*[-–—:]\s+(?:the\s+)?(?:original|official)\b[^\(\)\[\]]*\b(?:soundtrack|score)\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex AlbumNoteRegex();

    /// <summary>
    /// The name an album goes by whatever its edition: without the notes on editions, soundtracks and credits that one
    /// service or library adds and another doesn't. It says two albums may be one; their songs have to prove it.
    /// </summary>
    public static string AlbumNameForMatching(string? album)
    {
        var title = PlainAlbumTitle(album);
        var bare = EditionDecoratorRegex().Replace(AlbumNoteRegex().Replace(StripDecorators(WithoutCreditNotes(title)), ""), "");
        return KeepTitleWhenAllDecorator(title, bare.Trim());
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(?:ao vivo|en vivo|en directo)\b|\blive\s+(?:at|from)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex LocalizedLiveRegex();

    // A concert album names where it was played: "Live in Paris", "Live on Broadway", "MTV Unplugged", "Unplugged in New
    // York". The same words are ordinary English on a studio album ("We Live in Time", "Live in the Moment", "Live On"),
    // so a verb before them, or a state of mind instead of a place after them, does not count.
    [System.Text.RegularExpressions.GeneratedRegex(@"(?<!\b(?:i|we|you|they|who|people|to|can|can.?t|don.?t|will|must|never|always|still|long|let.?s|(?:i|we|you|they).?ll)\s+)\blive\s+(?:in|on)\s+(?!(?:my|your|our|his|her|their|this|that|me|you|us|love|peace|fear|hope|harmony|sin|dreams?|(?:the\s+|a\s+)?(?:moment|now|present|past|future|dark|darkness|light|shadows?|sun|sunshine|world|real\s+world|dream|lie|memory))\b)\w|\bmtv(?:.?s)?\s+unplugged\b|\bunplugged\s+(?:in|at|from)\b|(?:^|[:(\[]\s*|\s[-–—]\s+)(?:the\s+)?unplugged\s*(?:$|[:)\]]|[-–—(\[])|(?<!\b(?:get|gets|getting|come|comes|coming|came|be|being|become|stay|life|i.?m)\s+)\bunplugged\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex LiveAlbumRegex();

    private static bool IsLiveAlbum(string? album) =>
        LocalizedLiveRegex().IsMatch(album ?? string.Empty) || LiveAlbumRegex().IsMatch(album ?? string.Empty);

    [System.Text.RegularExpressions.GeneratedRegex(@"[(\[][^)\]]*\bunplugged\b|\s[-–—]\s+[^()\[\]]*\bunplugged\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex UnpluggedNoteRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(?:demo|mix|edit)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex AdditionalRecordingVersionRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s*[\(\[](?:(?:\d+(?:st|nd|rd|th)\s+)?anniversary|expanded|deluxe)[^\)\]]*[\)\]]|\s+[-–—]\s+(?:(?:\d+(?:st|nd|rd|th)\s+)?anniversary|expanded|deluxe)\b.*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex EditionDecoratorRegex();

    public static IReadOnlySet<string> RecordingVersionTags(string? text)
    {
        var tags = SemanticVersionTags(text).ToHashSet(StringComparer.Ordinal);
        var normalized = RemoveDiacritics(text ?? string.Empty).ToLowerInvariant();
        tags.UnionWith(AdditionalRecordingVersionRegex().Matches(normalized).Select(match => match.Value));
        if (LocalizedLiveRegex().IsMatch(normalized) || UnpluggedNoteRegex().IsMatch(normalized))
            tags.Add("live");
        tags.UnionWith(MixLabelRegex().Matches(normalized)
            .Select(match => "mix:" + NormalizeForMatching(match.Groups["label"].Value)));
        return tags;
    }

    // "The Forever Story (Extended Version)" is a longer edition of the album, not a longer cut of each song on it.
    private static IEnumerable<string> AlbumRecordingTags(string? album) =>
        BracketedTitlePartRegex().Matches(album ?? string.Empty)
            .Concat(DashTitlePartRegex().Matches(album ?? string.Empty))
            .SelectMany(match => RecordingVersionTags("(" + match.Groups[1].Value + ")")
                .Concat(LocalizedLiveRegex().IsMatch(match.Groups[1].Value) ? new[] { "live" } : []))
            .Concat(IsLiveAlbum(album) ? new[] { "live" } : [])
            .Where(tag => tag is not ("clean" or "explicit" or "extended" or "extended version"));

    internal static bool? AlbumExplicitness(string? album)
    {
        var labels = BracketedTitlePartRegex().Matches(album ?? string.Empty)
            .Concat(DashTitlePartRegex().Matches(album ?? string.Empty))
            .SelectMany(match => SemanticVersionTags(match.Groups[1].Value)).ToHashSet(StringComparer.Ordinal);
        return labels.Contains("clean") == labels.Contains("explicit") ? null : labels.Contains("explicit");
    }

    private static bool RequiresVocalArrangementConfirmation(string tag) =>
        tag is "instrumental" or "karaoke" or "acappella";

    public static bool RecordingVersionsMatch(string sourceTitle, string? sourceAlbum, string candidateTitle,
        string? candidateAlbum, bool allowSourceAlbumOnlyMarkers = false,
        bool allowVocalSourceAlbumMarkers = false)
    {
        var titleTags = RecordingVersionTags(sourceTitle);
        var candidateTags = RecordingVersionTags(candidateTitle).Concat(AlbumRecordingTags(candidateAlbum))
            .ToHashSet(StringComparer.Ordinal);
        var albumTags = AlbumRecordingTags(sourceAlbum);
        return titleTags.Concat(albumTags
                .Where(tag => !allowVocalSourceAlbumMarkers ||
                    tag is not ("instrumental" or "karaoke") ||
                    titleTags.Contains(tag) || candidateTags.Contains(tag))
                .Where(tag => !allowSourceAlbumOnlyMarkers ||
                    RequiresVocalArrangementConfirmation(tag) || candidateTags.Contains(tag)))
            .ToHashSet(StringComparer.Ordinal).SetEquals(candidateTags);
    }

    internal static bool SourceAlbumRequiresConfirmation(string sourceTitle, string? sourceAlbum, string candidateTitle,
        string? candidateAlbum, bool allowSourceAlbumOnlyMarkers,
        bool allowVocalSourceAlbumMarkers = false)
    {
        var titleTags = RecordingVersionTags(sourceTitle);
        var candidateTags = RecordingVersionTags(candidateTitle).Concat(AlbumRecordingTags(candidateAlbum))
            .ToHashSet(StringComparer.Ordinal);
        var albumTags = AlbumRecordingTags(sourceAlbum).ToArray();
        var missing = albumTags.Except(titleTags).Except(candidateTags)
            .Where(RequiresVocalArrangementConfirmation)
            .Where(tag => !allowVocalSourceAlbumMarkers || tag is not ("instrumental" or "karaoke"))
            .ToArray();
        return missing.Length > 0 && titleTags.Concat(albumTags.Except(missing)
                .Where(tag => !allowSourceAlbumOnlyMarkers || candidateTags.Contains(tag)))
            .ToHashSet(StringComparer.Ordinal).SetEquals(candidateTags);
    }

    // The source album can name a version its title leaves out, such as "Heavy" on "Heavy (acoustic)".
    internal static bool CarriesSourceAlbumMarkers(string sourceTitle, string? sourceAlbum, string candidateTitle, string? candidateAlbum)
    {
        var markers = AlbumRecordingTags(sourceAlbum).Except(RecordingVersionTags(sourceTitle)).ToArray();
        return markers.Length > 0 &&
               !markers.Except(RecordingVersionTags(candidateTitle).Concat(AlbumRecordingTags(candidateAlbum))).Any();
    }

    internal static bool SourceAlbumMarkersMatch(string sourceTitle, string? sourceAlbum, string? candidateAlbum)
    {
        var markers = AlbumRecordingTags(sourceAlbum).Except(RecordingVersionTags(sourceTitle)).ToArray();
        return markers.Length > 0 && !markers.Except(AlbumRecordingTags(candidateAlbum)).Any();
    }

    public static bool IdentifiersEqual(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) &&
        !string.IsNullOrWhiteSpace(right) &&
        left.Replace("-", string.Empty, StringComparison.Ordinal)
            .Equals(right.Replace("-", string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);

    [System.Text.RegularExpressions.GeneratedRegex(@"\s*[\(\[]\s*(?<kind>feat(?:uring)?\.?|ft\.?|with|prod(?:uced)?\.?(?:\s+by)?)\s+(?<names>[^\(\)\[\]]+)[\)\]]", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex CreditNoteRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\b\w+\s+by\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex RoleByRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(?:version|re-?recorded|reprise|interlude|intro|outro|skit|pt|part|vol|session|sessions|take|demo|from|remaster(?:ed)?|edition|mono|stereo)\b|\d", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex VersionLikeNoteRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"(?:\s+[-–—]\s+(?<note>[^\(\)\[\]]+?)|\s*[\(\[](?<note>[^\(\)\[\]]+)[\)\]])\s*$")]
    private static partial System.Text.RegularExpressions.Regex TrailingNoteRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"(?<=\S)\s+[x×]\s+(?<names>\S.*)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex TrailingArtistsRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"^\s*(?:super\s+)?(?:(?:\d+(?:st|nd|rd|th)\s+)?anniversary|expanded|deluxe)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex AlbumEditionNoteRegex();

    // "(feat. A & B)", "[with C]" and "(Prod. D)" credit people; "(with instrumental by E)" credits a part, not a version.
    private static bool IsCreditNote(System.Text.RegularExpressions.Match match) =>
        RecordingVersionTags(RoleByRegex().Replace(match.Groups["names"].Value, " ")).Count == 0;

    /// <summary>The performers a title credits in "(feat. …)" or "(with …)" notes.</summary>
    public static IReadOnlyList<string> TitleCreditNames(string? title) =>
        CreditNoteRegex().Matches(title ?? string.Empty)
            .Where(match => IsCreditNote(match) && !RoleByRegex().IsMatch(match.Groups["names"].Value) &&
                !match.Groups["kind"].Value.StartsWith("prod", StringComparison.OrdinalIgnoreCase))
            .SelectMany(match => SplitCredits(match.Groups["names"].Value))
            .ToList();

    public static string WithoutCreditNotes(string title) =>
        WhitespaceRegex().Replace(CreditNoteRegex().Replace(title, match => IsCreditNote(match) ? " " : match.Value), " ").Trim();

    /// <summary>The title without a last " - note" or "(note)" that names no version, or null when it ends in none.</summary>
    // A bracketed note an album names ("Self Love (Spider-Man: …)") is the album's business: WithoutAlbumAnnotation
    // drops it only when the album backs it up.
    public static string? WithoutTrailingNote(string title, params string?[] albums)
    {
        var match = TrailingNoteRegex().Match(title);
        if (!match.Success || match.Index == 0) return null;
        var note = match.Groups["note"].Value;
        // "(Deluxe Edition)" names a release of the album, not a version of the song, so the note before it decides:
        // "Mona Lisa - Spider-Man: Across the Spider-Verse (Deluxe Edition)".
        if (AlbumEditionNoteRegex().IsMatch(note) && RecordingVersionTags(note).Count == 0 && RemasterTag(note).Length == 0)
            return WithoutTrailingNote(title[..match.Index].Trim(), albums);
        var normalized = " " + NormalizeForMatching(note) + " ";
        var bracketed = match.Value.TrimEnd().EndsWith(')') || match.Value.TrimEnd().EndsWith(']');
        return RecordingVersionTags(note).Count > 0 || VersionLikeNoteRegex().IsMatch(note) || RemasterTag(note).Length > 0 ||
               BackingRecordingTags(note).Count > 0 || HasCoverRecordingLabel(note) || HasCleanRecordingLabel(note) ||
               MixedRegex().IsMatch(note) || ContinuousMixRegex().IsMatch(note) || normalized.Trim().Length == 0 ||
               bracketed && albums.Any(album => (" " + NormalizeForMatching(album ?? "") + " ").Contains(normalized, StringComparison.Ordinal))
            ? null
            : title[..match.Index].Trim();
    }

    /// <summary>The title without a last " x Artist" that only names credited artists, or null when it ends in none.</summary>
    /// <param name="credited">The artists' names as <see cref="NormalizeForMatching"/> writes them.</param>
    public static string? WithoutTrailingArtists(string title, IReadOnlySet<string> credited)
    {
        var match = TrailingArtistsRegex().Match(title);
        return match.Success && SplitCredits(match.Groups["names"].Value) is { Count: > 0 } names &&
               names.All(name => credited.Contains(NormalizeForMatching(name)))
            ? title[..match.Index].Trim()
            : null;
    }

    // Services print "F**k" where the file says "Fuck"; each star stands for one letter.
    public static bool TitlesEqualAllowingCensoring(string left, string right)
    {
        static string Fold(string value) => WhitespaceRegex().Replace(
            System.Text.RegularExpressions.Regex.Replace(
                RemoveDiacritics(value).ToLowerInvariant().Replace("&", " and ", StringComparison.Ordinal).Replace('$', 's'),
                @"[^\w\s\p{Mc}*]", " "), " ").Trim();
        static bool Fits(string pattern, string text) => pattern.Contains('*') && System.Text.RegularExpressions.Regex.IsMatch(
            text, "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace(@"\*", @"\w", StringComparison.Ordinal) + "$");
        var (a, b) = (Fold(left), Fold(right));
        return a.Length > 0 && (a == b || Fits(a, b) || Fits(b, a));
    }

    // A star after a letter with another one or a letter behind it; "AIR*" is only a footnote.
    [System.Text.RegularExpressions.GeneratedRegex(@"(?<![\p{L}\p{N}*])\p{L}+\*(?:\*|(?=\p{L}))[\p{L}*]*")]
    private static partial System.Text.RegularExpressions.Regex StarredWordRegex();

    /// <summary>
    /// The text with every word a service printed with stars as the typed word it stands for: "Norman F*****g Rockwell" for
    /// somebody who typed "norman fucking rockwell". A starred word nobody typed stays as it is.
    /// </summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(text))]
    internal static string? StarsAsTyped(string? text, string typed)
    {
        if (text == null || !text.Contains('*')) return text;
        var words = NormalizeForMatching(typed).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return StarredWordRegex().Replace(text, starred => words.FirstOrDefault(word => word.Length == starred.Length &&
            word.Zip(starred.Value).All(pair => pair.Second == '*' || pair.First == char.ToLowerInvariant(pair.Second))) ?? starred.Value);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\s*(?:,|&|;|×|\band\b|\bx\b|\bfeat(?:uring)?\b\.?|\bft\b\.?|\bwith\b)\s*", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex CreditSeparatorRegex();

    public static IReadOnlyList<string> SplitCredits(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        if (!value.AsSpan().ContainsAny(CreditSeparators)) return [value.Trim()];
        return CreditSeparatorRegex().Split(value)
            .Select(artist => artist.Trim())
            .Where(artist => artist.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The names to look a credited artist up by, best first. A song by two artists often carries both in one name ("Khruangbin
    /// &amp; Leon Bridges") that no artist has, so its first artist follows. A band with such a name is found by the whole of it.
    /// </summary>
    public static IEnumerable<string> ArtistLookupNames(string credited) =>
        SplitCredits(credited).Take(1).Prepend(credited.Trim()).Distinct(StringComparer.OrdinalIgnoreCase);

    public static string StripDecorators(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }
        if (HasNoNotes(title)) return title.Trim();

        var cleaned = NestedEditionDecoratorRegex().Replace(StripBestVersionPrefix(title), "${prefix}");

        cleaned = ParenthesizedCreditsRegex().Replace(cleaned, "");
        cleaned = MarkedFeatDecoratorRegex().Replace(cleaned, "");
        cleaned = FromAlbumDecoratorRegex().Replace(cleaned, "");
        cleaned = AdditionalEditionDecoratorRegex().Replace(cleaned, "");
        cleaned = VersionDecoratorRegex().Replace(cleaned, "");
        cleaned = TypeDecoratorRegex().Replace(cleaned, "");

        return KeepTitleWhenAllDecorator(title, cleaned.Trim());
    }

    // A title that is only a decorator ("(Remastered)", "[Bonus Track]") is the song's name, not an empty one: an
    // empty result would make every such song share one title key.
    private static string KeepTitleWhenAllDecorator(string title, string cleaned) =>
        cleaned.EnumerateRunes().Any(Rune.IsLetterOrDigit) || !title.EnumerateRunes().Any(Rune.IsLetterOrDigit)
            ? cleaned
            : StripBestVersionPrefix(title).Trim();

    public static string StripDecorators(string title, string? creditedArtists, bool allowTitleFeatures = false)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        if (HasNoNotes(title)) return title.Trim();
        var artists = SplitCredits(creditedArtists)
            .Select(NormalizeForMatching)
            .ToHashSet(StringComparer.Ordinal);
        if (allowTitleFeatures || artists.Count == 1 || SeriesDecoratorRegex().IsMatch(title)) artists.UnionWith(TitleFeatureCredits(title));

        bool IsOwnCredit(string value)
        {
            if (SemanticVersionRegex().IsMatch(value)) return false;
            var credits = SplitCredits(CreditPrefixRegex().Replace(value.Trim(), ""));
            return credits.Count > 0 && credits.All(credit => artists.Contains(NormalizeForMatching(credit)));
        }

        var cleaned = BracketedTitlePartRegex().Replace(
            SeriesDecoratorRegex().Replace(NestedEditionDecoratorRegex().Replace(StripBestVersionPrefix(title), "${prefix}"), " "),
            match => IsOwnCredit(match.Groups[1].Value) ? " " : match.Value);
        cleaned = DashTitlePartRegex().Replace(cleaned,
            match => IsOwnCredit(match.Groups[1].Value) ? " " : match.Value);
        cleaned = FeatDecoratorRegex().Replace(cleaned,
            match => IsOwnCredit(match.Value.Trim(' ', '(', ')', '[', ']')) ? " " : match.Value);
        cleaned = FromAlbumDecoratorRegex().Replace(cleaned, "");
        cleaned = AdditionalEditionDecoratorRegex().Replace(cleaned, "");
        cleaned = VersionDecoratorRegex().Replace(cleaned, "");
        cleaned = TypeDecoratorRegex().Replace(cleaned, "");
        cleaned = EditionDecoratorRegex().Replace(cleaned, "");
        return KeepTitleWhenAllDecorator(title, cleaned.Trim());
    }

    // A title note that only repeats the album: the film on a soundtrack ("Sunflower - Spider-Man: Into the Spider-Verse")
    // or the album's own name ("REBOUND! (OFFLINE)" on "OFFLINE!"). On the other copy's album the name only has to appear.
    internal static string WithoutAlbumAnnotation(string title, string? album, bool ownAlbum = true)
    {
        if (!title.AsSpan().ContainsAny(NoteMarks)) return WhitespaceRegex().Replace(title, " ").Trim();
        var normalizedAlbum = " " + NormalizeForMatching(album ?? "") + " ";
        var soundtrack = normalizedAlbum.Contains(" soundtrack ", StringComparison.Ordinal);
        bool Repeats(string annotation, bool bracketed)
        {
            var normalized = NormalizeForMatching(annotation);
            if (normalized.Length == 0 || RecordingVersionTags(annotation).Count > 0) return false;
            var named = normalizedAlbum.Contains(" " + normalized + " ", StringComparison.Ordinal);
            return soundtrack && named || bracketed && (ownAlbum ? normalizedAlbum.Trim() == normalized : named);
        }
        var cleaned = BracketedTitlePartRegex().Replace(title, match => Repeats(match.Groups[1].Value, true) ? " " : match.Value);
        if (soundtrack) cleaned = DashTitlePartRegex().Replace(cleaned, match => Repeats(match.Groups[1].Value, false) ? " " : match.Value);
        return WhitespaceRegex().Replace(cleaned, " ").Trim();
    }

    public static string NormalizeTitleForMatching(
        string title, string? creditedArtists, string? additionalArtists = null) =>
        NormalizeForMatching(HasNoNotes(title) ? title : StripDecorators(title, string.Join(", ", creditedArtists, additionalArtists),
            CanCompareTitleFeatures(creditedArtists, additionalArtists)));

    private static bool CanCompareTitleFeatures(string? left, string? right)
    {
        var leftArtists = SplitCredits(left);
        var rightArtists = SplitCredits(right);
        var primary = NormalizeForMatching(leftArtists.FirstOrDefault() ?? "");
        return (leftArtists.Count == 1 || rightArtists.Count == 1) && primary.Length > 0 &&
               primary == NormalizeForMatching(rightArtists.FirstOrDefault() ?? "");
    }

    public static bool IsContinuousMixExcerpt(string? title, string? album = null) =>
        ContinuousMixRegex().IsMatch(album ?? string.Empty) ||
        ContinuousMixRegex().IsMatch(title ?? string.Empty) ||
        MixedSuffixRegex().IsMatch(title ?? string.Empty) ||
        BracketedTitlePartRegex().Matches(title ?? string.Empty)
            .Concat(DashTitlePartRegex().Matches(title ?? string.Empty))
            .Any(match => MixedRegex().IsMatch(match.Groups[1].Value));

    public static IReadOnlySet<string> BackingRecordingTags(string? text) =>
        BackingRecordingRegex().Matches(text ?? string.Empty).Concat(KaraokeCopyRegex().Matches(text ?? string.Empty))
            .Select(match => NormalizeForMatching(match.Value))
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>Whether a title carries one of the marks of a karaoke copy that doesn't say "karaoke", such as "(MR)".</summary>
    public static bool HasKaraokeMark(string? title) => KaraokeCopyRegex().IsMatch(title ?? string.Empty);

    public static bool HasCoverRecordingLabel(string? text) =>
        CoverRecordingRegex().IsMatch(text ?? string.Empty);

    public static bool HasCleanRecordingLabel(string? title) =>
        CleanRecordingRegex().IsMatch(title ?? string.Empty);

    internal static HashSet<string> TitleFeatureCredits(string title) =>
        FeatDecoratorRegex().Matches(title)
            .Where(match => RecordingVersionTags(match.Value).Count == 0 &&
                !match.Value.TrimStart().StartsWith("with ", StringComparison.OrdinalIgnoreCase))
            .SelectMany(match => SplitCredits(CreditPrefixRegex().Replace(match.Value.Trim(' ', '(', ')', '[', ']'), "")))
            .Select(NormalizeForMatching).ToHashSet(StringComparer.Ordinal);

    internal static string ArtistWithoutSeriesCredits(string title, string artist)
    {
        var description = SeriesDecoratorRegex().Match(title);
        if (!description.Success) return artist;
        var normalized = NormalizeForMatching(description.Value);
        return string.Join(", ", SplitCredits(artist).Where((credit, index) =>
            index == 0 || !normalized.Contains(
                NormalizeForMatching(credit).Replace(" music", "", StringComparison.Ordinal), StringComparison.Ordinal)));
    }

    public static bool TitleAnnotationsMatch(
        string sourceTitle, string? sourceArtist, string candidateTitle, string? candidateArtist)
    {
        if (HasNoNotes(sourceTitle) && HasNoNotes(candidateTitle)) return true;
        var sourceFromAnnotations = FromAnnotationKeys(sourceTitle);
        var candidateFromAnnotations = FromAnnotationKeys(candidateTitle);
        if (sourceFromAnnotations.Count > 0 && candidateFromAnnotations.Count > 0 &&
            !sourceFromAnnotations.SetEquals(candidateFromAnnotations)) return false;

        var creditedArtists = string.Join(", ", sourceArtist, candidateArtist);
        var knownCredits = SplitCredits(creditedArtists).Select(NormalizeForMatching).ToHashSet(StringComparer.Ordinal);
        var sourceFeatures = TitleFeatureCredits(sourceTitle);
        var candidateFeatures = TitleFeatureCredits(candidateTitle);
        if (sourceFeatures.Count > 0 && candidateFeatures.Count > 0 && !sourceFeatures.SetEquals(candidateFeatures) &&
            !sourceFeatures.Concat(candidateFeatures).All(knownCredits.Contains)) return false;
        var allowTitleFeatures = CanCompareTitleFeatures(sourceArtist, candidateArtist);
        var source = StripDecorators(sourceTitle, creditedArtists, allowTitleFeatures);
        var candidate = StripDecorators(candidateTitle, creditedArtists, allowTitleFeatures);

        static bool AnnotationsOccurIn(string title, string counterpart)
        {
            var normalizedCounterpart = " " + NormalizeForMatching(counterpart) + " ";
            var annotations = BracketedTitlePartRegex().Matches(title)
                .Concat(DashTitlePartRegex().Matches(title))
                .Select(match => match.Groups[1].Value);
            return annotations.All(annotation =>
                RecordingVersionTags(annotation).Count > 0 ||
                normalizedCounterpart.Contains(
                    " " + NormalizeForMatching(CreditPrefixRegex().Replace(annotation, "")) + " ",
                    StringComparison.Ordinal));
        }

        return AnnotationsOccurIn(source, candidate) && AnnotationsOccurIn(candidate, source);
    }

    private static IReadOnlySet<string> FromAnnotationKeys(string title) =>
        BracketedTitlePartRegex().Matches(title ?? string.Empty)
            .Concat(FromDashTitlePartRegex().Matches(title ?? string.Empty))
            .Select(match => FromAnnotationKey(match.Groups[1].Value))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

    // "From The Original Series “Invincible”" and "From “Invincible”" name one thing: what is quoted.
    [System.Text.RegularExpressions.GeneratedRegex("[\"“”]([^\"“”]+)[\"“”]\\s*$")]
    private static partial System.Text.RegularExpressions.Regex QuotedAtTheEndRegex();

    private static string? FromAnnotationKey(string annotation)
    {
        var value = annotation.Trim();
        if (!value.StartsWith("from", StringComparison.OrdinalIgnoreCase) ||
            value.Length > 4 && !char.IsWhiteSpace(value[4])) return null;

        value = value[4..].TrimStart();
        if (QuotedAtTheEndRegex().Match(value) is { Success: true } quoted) value = quoted.Groups[1].Value;
        var description = value;
        if (description.StartsWith("the ", StringComparison.OrdinalIgnoreCase)) description = description[4..].TrimStart();
        if (description.StartsWith("animated ", StringComparison.OrdinalIgnoreCase)) description = description[9..].TrimStart();
        foreach (var descriptor in new[] { "film", "movie", "series" })
        {
            if (!description.StartsWith(descriptor, StringComparison.OrdinalIgnoreCase) ||
                description.Length <= descriptor.Length || !char.IsWhiteSpace(description[descriptor.Length])) continue;
            value = description[(descriptor.Length + 1)..].TrimStart();
            break;
        }

        value = value.Trim().Trim('"', '\'', '“', '”', '‘', '’').Trim();
        var normalized = NormalizeForMatching(value);
        return normalized.Length == 0 ? null : normalized;
    }

    public static string SearchQuery(string title)
    {
        var cleaned = StripDecorators(title);
        var dash = cleaned.IndexOf(" - ", StringComparison.Ordinal);
        var bracket = cleaned.IndexOfAny(['(', '[']);
        var end = Math.Min(dash < 0 ? cleaned.Length : dash, bracket < 0 ? cleaned.Length : bracket);
        var query = cleaned[..end].Trim();
        return query.Length >= 2 ? query : cleaned;
    }

    public static string SearchQuery(string title, string? artist)
    {
        var primaryArtist = artist?.Split(',', 2, StringSplitOptions.TrimEntries)[0];
        return string.Join(' ', new[] { SearchQuery(title), primaryArtist }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
    }

    public static int CalculateTitleSimilarity(string source, string candidate, string? rawSource = null, string? rawCandidate = null)
    {
        var left = NormalizeForMatching(source);
        var right = NormalizeForMatching(candidate);
        if (left != right && (CreditPrefixRegex().Replace(left, "") == right ||
                              CreditPrefixRegex().Replace(right, "") == left))
            return CalculateLevenshteinScore(left, right);
        if (left.Length > 0 && right.Length > 0 && left != right && (left.Contains(right) || right.Contains(left)))
        {
            var (shorter, longer, rawLonger) = left.Length < right.Length
                ? (left, right, rawCandidate ?? candidate)
                : (right, left, rawSource ?? source);
            // Extra words set apart by punctuation are a note about the song, as in "Feels (Live)". Anything else
            // is another song: "Fade" and "Faded", "MIA" and "Otra Noche en Miami", "Everyday" and "Everyday Cookin'".
            if (!$" {longer} ".Contains($" {shorter} ", StringComparison.Ordinal) || !TitleNoteRegex().IsMatch(rawLonger))
                return CalculateTokenSimilarity(left, right);
        }
        return CalculateSimilarity(source, candidate);
    }

    public static int CalculateSimilarity(string query, string target) => CalculateSimilarity(query, target, null, default);

    private static int CalculateSimilarity(string query, string target, int? editDistanceLimit, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(query) || string.IsNullOrWhiteSpace(target))
        {
            return 0;
        }

        var queryNorm = NormalizeForMatching(query);
        var targetNorm = NormalizeForMatching(target);

        if (queryNorm == targetNorm)
        {
            return 100;
        }

        if (targetNorm.Contains(queryNorm) || queryNorm.Contains(targetNorm))
        {
            return 95;
        }

        if (targetNorm.StartsWith(queryNorm, StringComparison.Ordinal) || queryNorm.StartsWith(targetNorm, StringComparison.Ordinal))
        {
            return 90;
        }

        if (targetNorm.Contains($" {queryNorm} ") ||
            targetNorm.StartsWith($"{queryNorm} ", StringComparison.Ordinal) ||
            targetNorm.EndsWith($" {queryNorm}", StringComparison.Ordinal) ||
            queryNorm.Contains($" {targetNorm} ") ||
            queryNorm.StartsWith($"{targetNorm} ", StringComparison.Ordinal) ||
            queryNorm.EndsWith($" {targetNorm}", StringComparison.Ordinal))
        {
            return 85;
        }

        return CalculateTokenSimilarity(queryNorm, targetNorm, editDistanceLimit, cancellationToken);
    }

    private static int CalculateTokenSimilarity(string queryNorm, string targetNorm, int? editDistanceLimit = null,
        CancellationToken cancellationToken = default)
    {
        var tokens1 = queryNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var tokens2 = targetNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        if (tokens1.Length > 0 && tokens2.Length > 0)
        {
            var matchedTokens = 0.0;
            var usedTokens = new HashSet<int>();

            foreach (var token1 in tokens1)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (int i = 0; i < tokens2.Length; i++)
                {
                    if (usedTokens.Contains(i)) continue;

                    var token2 = tokens2[i];

                    if (token1 == token2)
                    {
                        matchedTokens++;
                        usedTokens.Add(i);
                        break;
                    }
                    else if (token1.Contains(token2) || token2.Contains(token1))
                    {
                        matchedTokens += 0.8;
                        usedTokens.Add(i);
                        break;
                    }
                }
            }

            var maxTokens = Math.Max(tokens1.Length, tokens2.Length);
            var tokenMatchScore = (matchedTokens / maxTokens) * 100.0;

            if (tokenMatchScore >= 90)
            {
                return (int)Math.Round(tokenMatchScore, MidpointRounding.AwayFromZero);
            }

            if (tokenMatchScore >= 70)
            {
                var levenshteinScore = CalculateLevenshteinScore(queryNorm, targetNorm, editDistanceLimit, cancellationToken);
                return (int)Math.Max(tokenMatchScore, levenshteinScore);
            }
        }

        return CalculateLevenshteinScore(queryNorm, targetNorm, editDistanceLimit, cancellationToken);
    }

    private static int CalculateLevenshteinScore(string str1, string str2, int? editDistanceLimit = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (editDistanceLimit is { } limit)
        {
            str1 = str1[..Math.Min(str1.Length, limit)];
            str2 = str2[..Math.Min(str2.Length, limit)];
        }
        var distance = LevenshteinDistance(str1, str2, cancellationToken);
        var maxLength = Math.Max(str1.Length, str2.Length);

        if (maxLength == 0)
        {
            return 100;
        }

        var normalizedSimilarity = 1.0 - ((double)distance / maxLength);
        var score = (int)(normalizedSimilarity * 75);

        return Math.Max(0, score);
    }

    public static int CalculateSimilarityAggressive(string query, string target)
    {
        if (string.IsNullOrWhiteSpace(query) || string.IsNullOrWhiteSpace(target))
        {
            return 0;
        }

        return Math.Max(
            CalculateSimilarity(query, target),
            CalculateSimilarity(StripDecorators(query), StripDecorators(target)));
    }

    internal static int CalculateSearchSimilarityAggressive(string query, string target, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(query) || string.IsNullOrWhiteSpace(target)) return 0;
        var original = CalculateSimilarity(query, target, 100, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return Math.Max(original, CalculateSimilarity(StripDecorators(query), StripDecorators(target), 100, cancellationToken));
    }

    /// <summary>The text with every sign that stands for a letter inside a word as that letter, or the text itself when it has none.</summary>
    internal static string SignsAsLetters(string text)
    {
        if (text.AsSpan().IndexOfAny('$', '!', '@') < 0) return text;
        var spelled = new System.Text.StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            var (before, after) = (index > 0 && char.IsLetter(text[index - 1]), index + 1 < text.Length && char.IsLetter(text[index + 1]));
            spelled.Append(text[index] switch
            {
                '$' when before || after => 's',
                '!' when before && after => 'i',
                '@' when before && after => 'a',
                var character => character,
            });
        }
        return spelled.ToString();
    }

    public static string NormalizeForMatching(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        // Matching asks for the same few names again for every song it compares, and most of them are plain ASCII.
        return System.Text.Ascii.IsValid(text) ? NormalizeAsciiForMatching(text) : NormalizeAnyForMatching(text);
    }

    // The same rules as below in one pass over the text: no accents to fold, and only one kind of dash.
    private static string NormalizeAsciiForMatching(string text)
    {
        // "&" becomes a word of three letters, and every word is followed by a space until the last one is cut off.
        var capacity = text.Length + 4 * text.AsSpan().Count('&') + 1;
        var output = capacity <= 256 ? stackalloc char[capacity] : new char[capacity];
        int written = 0, word = 0;
        foreach (var character in text)
        {
            if (char.IsAsciiLetterOrDigit(character)) output[written++] = char.ToLowerInvariant(character);
            else if (character == '$') output[written++] = 's';
            else if (character is '-' or '_' || char.IsWhiteSpace(character)) EndWord(output, ref written, ref word);
            else if (character == '&')
            {
                EndWord(output, ref written, ref word);
                "and".CopyTo(output[written..]);
                written += 3;
                EndWord(output, ref written, ref word);
            }
        }
        EndWord(output, ref written, ref word);
        var normalized = output[..Math.Max(0, written - 1)];
        return normalized.SequenceEqual(text) ? text : new string(normalized);

        static void EndWord(Span<char> output, ref int written, ref int word)
        {
            if (written == word) return;
            var letters = output[word..written];
            if (letters.Length >= 4 && letters.ContainsAnyInRange('0', '9') && letters.ContainsAnyInRange('a', 'z'))
                foreach (ref var letter in letters) letter = FoldLookalike(letter);
            output[written++] = ' ';
            word = written;
        }
    }

    internal static string NormalizeAnyForMatching(string text)
    {
        var normalized = text.ToLowerInvariant().Trim();

        // Lowercase again once accents are gone: "İ" has no one-character lowercase, so it stays capital until its dot
        // is removed and would otherwise leave "İstanbul" as "Istanbul".
        normalized = RemoveDiacritics(normalized).ToLowerInvariant();
        normalized = DashRegex().Replace(normalized.Replace('$', 's'), " ").Replace('_', ' ')
            .Replace("&", " and ", StringComparison.Ordinal);

        normalized = PunctuationRegex().Replace(normalized, "");
        normalized = WhitespaceRegex().Replace(normalized, " ").Trim();
        normalized = string.Join(' ', normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(FoldLookalikeWord));

        return normalized;
    }

    private static string FoldLookalikeWord(string word)
    {
        // Limit lookalike folding to mixed words to avoid changing ordinary titles.
        if (word.Length < 4 || !word.Any(char.IsLetter) || !word.Any(char.IsDigit))
            return word;
        return string.Concat(word.Select(FoldLookalike));
    }

    private static char FoldLookalike(char character) => character switch
    {
        '0' => 'o',
        '1' => 'i',
        '3' => 'e',
        '4' => 'a',
        '5' => 's',
        '7' => 't',
        _ => character
    };

    public static IReadOnlySet<string> SemanticVersionTags(string? title)
    {
        var tags = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(title)) return tags;
        var normalized = RemoveDiacritics(title).ToLowerInvariant();
        tags.UnionWith(SemanticVersionRegex().Matches(normalized)
            .Select(match => NormalizeVersionTag(match.Value)));
        tags.UnionWith(RemixLabelRegex().Matches(normalized)
            .Select(match => "remix:" + NormalizeForMatching(match.Groups["label"].Value)));
        return tags;
    }

    private static string NormalizeVersionTag(string value)
    {
        var normalized = NormalizeForMatching(value.Replace('-', ' '));
        return normalized switch
        {
            "drumless edition" => "drumless",
            "acapella" or "a capella" or "a cappella" => "acappella",
            "slowed down" => "slowed",
            "bassboosted" => "bass boosted",
            _ => normalized
        };
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(?:(?<before>\d{4})\s+)?(?:digital(?:ly)?\s+)?re-?master(?:ed)?\b(?:\s+(?<after>\d{4}))?", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex RemasterRegex();

    /// <summary>"remaster", with its year when the text names one ("remaster 2011"), or empty when it names no remaster.</summary>
    public static string RemasterTag(string? text) => RemasterRegex().Match(text ?? "") is { Success: true } match
        ? ("remaster " + (match.Groups["before"].Success ? match.Groups["before"].Value : match.Groups["after"].Value)).TrimEnd() : "";

    public static IReadOnlySet<string> SpecialEditionTags(string? title) =>
        SemanticVersionTags(title).Where(tag => tag is not
            ("live" or "acoustic" or "stripped" or "radio edit" or "original mix" or "clean" or "explicit"))
            .ToHashSet(StringComparer.Ordinal);

    public static bool HasOtherRemixer(string title, string? artist, string? albumArtist = null)
    {
        var artists = new[] { artist, albumArtist }
            .Select(value => SplitCredits(value).FirstOrDefault() ?? "")
            .Select(NormalizeForMatching).ToHashSet(StringComparer.Ordinal);
        return SemanticVersionTags(title).Where(tag => tag.StartsWith("remix:", StringComparison.Ordinal))
            .Select(tag => tag[6..].Replace("remix", "", StringComparison.Ordinal).Trim())
            .Any(credit => credit.Length > 0 && !artists.Contains(credit));
    }

    private static string RemoveDiacritics(string text) => UnicodeText.FoldAccents(text);

    public static int EditDistance(string source, string target) => LevenshteinDistance(source, target);

    private static int LevenshteinDistance(string source, string target, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(source))
        {
            return target?.Length ?? 0;
        }

        if (string.IsNullOrEmpty(target))
        {
            return source.Length;
        }

        var sourceLength = source.Length;
        var targetLength = target.Length;

        if (sourceLength < targetLength)
        {
            return LevenshteinDistance(target, source, cancellationToken);
        }

        Span<int> previousRow = targetLength + 1 <= StackallocLevenshteinLimit
            ? stackalloc int[targetLength + 1]
            : new int[targetLength + 1];

        Span<int> currentRow = targetLength + 1 <= StackallocLevenshteinLimit
            ? stackalloc int[targetLength + 1]
            : new int[targetLength + 1];

        for (var j = 0; j <= targetLength; j++)
        {
            previousRow[j] = j;
        }

        for (var i = 1; i <= sourceLength; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            currentRow[0] = i;
            for (var j = 1; j <= targetLength; j++)
            {
                var cost = target[j - 1] == source[i - 1] ? 0 : 1;
                currentRow[j] = Math.Min(
                    Math.Min(currentRow[j - 1] + 1, previousRow[j] + 1),
                    previousRow[j - 1] + cost);
            }
            currentRow.CopyTo(previousRow);
        }

        return previousRow[targetLength];
    }

    public static double CalculateArtistMatchScore(List<string> spotifyArtists, string songMainArtist, List<string> songContributors)
    {
        if (spotifyArtists.Count == 0 || string.IsNullOrEmpty(songMainArtist))
            return 0;

        var allSongArtists = new List<string> { songMainArtist };
        allSongArtists.AddRange(songContributors);

        var countDiff = Math.Abs(spotifyArtists.Count - allSongArtists.Count);
        if (countDiff > 1)
            return 0;

        var spotifyScores = new List<double>();
        foreach (var spotifyArtist in spotifyArtists)
        {
            var bestMatch = allSongArtists.Max(songArtist =>
                CalculateSimilarity(spotifyArtist, songArtist));
            spotifyScores.Add(bestMatch);
        }

        var songScores = new List<double>();
        foreach (var songArtist in allSongArtists)
        {
            var bestMatch = spotifyArtists.Max(spotifyArtist =>
                CalculateSimilarity(songArtist, spotifyArtist));
            songScores.Add(bestMatch);
        }

        var allScores = spotifyScores.Concat(songScores);
        var avgScore = allScores.Average();

        var minScore = allScores.Min();
        if (minScore < 70)
            avgScore *= 0.7;

        return avgScore;
    }
}
