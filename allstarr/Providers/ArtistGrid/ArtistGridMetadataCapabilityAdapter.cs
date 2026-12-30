using allstarr.Core.Capabilities;

namespace allstarr.Core.Providers.ArtistGrid;

public sealed partial class ArtistGridMetadataCapabilityAdapter : IProviderMetadataCapability
{
    private readonly ArtistGridCatalog _catalog;
    private readonly ArtistGridStreamingCapabilityAdapter? _files;

    public ArtistGridMetadataCapabilityAdapter(ArtistGridCatalog catalog, ArtistGridStreamingCapabilityAdapter? files = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _files = files;
    }

    public string ProviderId => ArtistGridConstants.ProviderId;

    public ProviderCapabilityKind Capability => ProviderCapabilityKind.Metadata;

    // A third of the lists name no covers, and the pictures of some that do are refused. Most of the files carry one.
    public Task<ProviderOutcome<ProviderTrackCover>> ReadTrackCoverAsync(ProviderExecutionContext context,
        ProviderExternalResourceId trackId, int maximumBytes) =>
        _files?.ReadCoverAsync(context, trackId, maximumBytes) ??
        Task.FromResult(Failure<ProviderTrackCover>(ProviderErrorKind.NotSupported));

    public async Task<ProviderOutcome<ProviderPage<ProviderTrackMetadata>>> SearchTracksAsync(
        ProviderExecutionContext context,
        ProviderMetadataSearchRequest request)
    {
        var error = ValidateContext(context);
        if (error != null) return Failure<ProviderPage<ProviderTrackMetadata>>(error);

        var tokens = Tokens(request.Query);
        if (tokens.Count == 0)
            return Failure<ProviderPage<ProviderTrackMetadata>>(ProviderErrorKind.NotFound);
        if (!TryOffset(request.Page.Cursor, out var offset))
            return Failure<ProviderPage<ProviderTrackMetadata>>(ProviderErrorKind.PermanentFailure);

        var titles = await _catalog.GetTitleIndexAsync().ConfigureAwait(false);
        var unnamed = titles != null && FindArtists(titles.Artists, tokens).Count == 0;
        var stored = unnamed
            ? await _catalog.FindStoredTrackersAsync(titles!, tokens, context.CancellationToken).ConfigureAwait(false)
            : [];
        // Words that are no title as a whole may be one with a part of its artist's name: "glass harbor mira".
        var partlyNamed = unnamed && stored.Count == 0
            ? await _catalog.FindStoredByPartOfNameAsync(titles!, tokens, context.CancellationToken).ConfigureAwait(false)
            : [];
        var candidates = stored.ToList();
        var failures = new List<ProviderError>();
        // Songs found in the stored copy need nothing from ArtistGrid. Otherwise the query may name an artist: one the
        // copy knows, or one added since it was built.
        var indexResult = stored.Count > 0 || partlyNamed.Count > 0
            ? ProviderOutcome<ArtistGridArtistIndex>.Success(titles!.Artists)
            : await GetArtistIndexAsync(titles, context.CancellationToken).ConfigureAwait(false);
        if (!indexResult.IsSuccess && titles != null)
            return ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(indexResult.Error!);
        var matches = indexResult.IsSuccess
            ? FindArtists(indexResult.RequireValue(), tokens)
            : [];

        if (matches.Count > 0)
        {
            foreach (var match in matches
                .GroupBy(item => item.Artist.Tracker, StringComparer.Ordinal)
                .Select(group => group.First())
                .Take(3))
            {
                var trackerResult = await _catalog.GetTrackerAsync(
                    match.Artist.Tracker,
                    gid: null,
                    allowNetwork: true,
                    forceRefresh: false,
                    context.CancellationToken).ConfigureAwait(false);
                if (trackerResult.IsSuccess)
                    candidates.Add((match.Artist, trackerResult.RequireValue()));
                else
                    failures.Add(trackerResult.Error!);
            }
        }
        else if (titles == null)
        {
            var cached = _catalog.GetCachedTrackers();
            if (!indexResult.IsSuccess && cached.Count == 0)
                return ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(indexResult.Error!);
            candidates.AddRange(cached);
            if (indexResult.IsSuccess)
            {
                var cachedTrackers = cached.Select(item => item.Tracker.Tracker).ToHashSet(StringComparer.Ordinal);
                var popularArtists = new[] { "Ariana Grande", "Taylor Swift", "Drake", "The Weeknd" };
                var discovery = indexResult.RequireValue().Artists
                    .Where(artist => !cachedTrackers.Contains(artist.Tracker))
                    .OrderBy(artist => Array.IndexOf(popularArtists, artist.Name) is var rank && rank >= 0 ? rank : int.MaxValue)
                    .ThenByDescending(artist => string.Equals(artist.Best, "true", StringComparison.OrdinalIgnoreCase))
                    .ThenBy(artist => Normalize(artist.Name), StringComparer.Ordinal)
                    .DistinctBy(artist => artist.Tracker)
                    .Take(8);
                foreach (var artist in discovery)
                {
                    var trackerResult = await _catalog.GetTrackerAsync(artist.Tracker, gid: null,
                        allowNetwork: true, forceRefresh: false, context.CancellationToken).ConfigureAwait(false);
                    if (trackerResult.IsSuccess) candidates.Add((artist, trackerResult.RequireValue()));
                    else failures.Add(trackerResult.Error!);
                }
            }
        }

        var queryTitleTokens = matches.Count > 0
            ? matches[0].RemainingTitleTokens
            : tokens;
        var tracks = new List<(ProviderTrackMetadata Metadata, (int Fit, bool Other) Title, int LengthRank, bool BestVersion)>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        AddMatches(candidates, queryTitleTokens);
        foreach (var (artist, tracker, title) in partlyNamed) AddMatches([(artist, tracker)], title);
        // The name may be part of another artist's song title instead ("Future ..."), so the whole query is tried as one.
        if (tracks.Count == 0 && matches.Count > 0 && titles != null)
        {
            AddMatches(await _catalog.FindStoredTrackersAsync(titles, tokens, context.CancellationToken).ConfigureAwait(false), tokens);
            if (tracks.Count == 0)
                foreach (var (artist, tracker, title) in await _catalog.FindStoredByPartOfNameAsync(titles, tokens, context.CancellationToken).ConfigureAwait(false))
                    AddMatches([(artist, tracker)], title);
        }

        void AddMatches(IEnumerable<(ArtistGridArtist Artist, ArtistGridTracker Tracker)> lists, IReadOnlyList<string> titleTokens)
        {
            foreach (var (artist, tracker) in lists)
            {
                foreach (var rawTrack in tracker.Tracks)
                {
                    if (!IsTitleMatch(rawTrack, titleTokens)) continue;
                    var fit = TitleFit(rawTrack, artist.Name, titleTokens);
                    foreach (var source in rawTrack.Sources)
                    {
                        var metadata = TryMapTrack(artist, tracker, rawTrack, source);
                        if (metadata != null && seenIds.Add(metadata.Id.Value))
                            tracks.Add((metadata, fit, rawTrack.LengthRank, rawTrack.BestVersion));
                    }
                }
            }
        }

        // "You for me" is somewhere in "You Never Do a Thing for Me" too, which nobody means who types it. A title half
        // remembered is still found when no song has the words together.
        if (tracks.Any(item => item.Title.Fit < Scattered)) tracks.RemoveAll(item => item.Title.Fit == Scattered);

        var ordered = tracks
            .OrderBy(item => item.Title.Fit)
            .ThenBy(item => item.LengthRank)
            .ThenByDescending(item => item.BestVersion)
            .ThenBy(item => item.Title.Other)
            .ThenBy(item => Normalize(item.Metadata.Artists.FirstOrDefault()?.Name ?? string.Empty), StringComparer.Ordinal)
            .ThenBy(item => Normalize(item.Metadata.Title), StringComparer.Ordinal)
            .ThenBy(item => Normalize(item.Metadata.AlbumTitle ?? string.Empty), StringComparer.Ordinal)
            .ThenBy(item => item.Metadata.Id.Value, StringComparer.Ordinal)
            .Select(item => item.Metadata)
            .ToArray();
        if (ordered.Length == 0 && failures.Count > 0)
            return ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(failures[0]);
        var pageItems = ordered.Skip(offset).Take(request.Page.Limit).ToArray();
        var next = offset + pageItems.Length < ordered.Length
            ? (offset + pageItems.Length).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : null;
        return ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new(
            ProviderId,
            pageItems,
            next,
            next != null || failures.Count > 0,
            null));
    }

    public async Task<ProviderOutcome<ProviderTrackMetadata>> GetTrackAsync(
        ProviderExecutionContext context,
        ProviderTrackLookupRequest request)
    {
        var error = ValidateContext(context, request.Id, ProviderResourceKind.Track);
        if (error != null) return Failure<ProviderTrackMetadata>(error);
        if (!ArtistGridTrackId.TryParse(request.Id.Value, out var tracker, out var gid, out var sourceHash))
            return Failure<ProviderTrackMetadata>(ProviderErrorKind.NotFound);

        var resolved = await _catalog.ResolveTrackAsync(tracker, gid, sourceHash, context.CancellationToken)
            .ConfigureAwait(false);
        if (!resolved.IsSuccess) return ProviderOutcome<ProviderTrackMetadata>.Failure(resolved.Error!);
        if (request.ExpectedSnapshotVersion != null &&
            !string.Equals(request.ExpectedSnapshotVersion, resolved.RequireValue().ETag, StringComparison.Ordinal))
            return Failure<ProviderTrackMetadata>(ProviderErrorKind.PermanentFailure);

        var value = resolved.RequireValue();
        var metadata = TryMapTrack(value.Artist, new ArtistGridTracker(
            value.Tracker,
            value.Gid,
            value.Artist.Name,
            [],
            value.ETag,
            0), value.Track, value.Source);
        return metadata == null
            ? Failure<ProviderTrackMetadata>(ProviderErrorKind.NotFound)
            : ProviderOutcome<ProviderTrackMetadata>.Success(metadata);
    }

    public Task<ProviderOutcome<ProviderTrackMetadata>> LookupByIsrcAsync(
        ProviderExecutionContext context,
        ProviderIsrcLookupRequest request) =>
        Task.FromResult(Failure<ProviderTrackMetadata>(ProviderErrorKind.NotSupported));

    public Task<ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>> SearchAlbumsAsync(
        ProviderExecutionContext context,
        ProviderMetadataSearchRequest request) =>
        Task.FromResult(Failure<ProviderPage<ProviderAlbumMetadata>>(ProviderErrorKind.NotSupported));

    public async Task<ProviderOutcome<ProviderAlbumMetadata>> GetAlbumAsync(
        ProviderExecutionContext context,
        ProviderAlbumLookupRequest request)
    {
        var error = ValidateContext(context, request.Id, ProviderResourceKind.Album);
        if (error != null) return Failure<ProviderAlbumMetadata>(error);
        if (!ArtistGridTrackId.TryParse(request.Id.Value, out var trackerId, out var gid, out var hash))
            return Failure<ProviderAlbumMetadata>(ProviderErrorKind.NotFound);
        var result = await _catalog.GetTrackerAsync(trackerId, gid, true, false, context.CancellationToken);
        var stored = result.IsSuccess ? null : await _catalog.ReadStoredListAsync(trackerId, gid, result.Error!).ConfigureAwait(false);
        if (!result.IsSuccess && stored == null) return ProviderOutcome<ProviderAlbumMetadata>.Failure(result.Error!);
        var tracker = stored?.ToTracker() ?? result.RequireValue();
        var artist = stored?.Artist ?? _catalog.GetCachedTrackers().FirstOrDefault(item => item.Artist.Tracker == trackerId).Artist;
        if (artist == null) return Failure<ProviderAlbumMetadata>(ProviderErrorKind.NotFound);
        var tracks = tracker.Tracks.Where(track => track.AlbumTitle != null && AlbumHash(track.AlbumTitle) == hash)
            .SelectMany(track => track.Sources.Select(source => TryMapTrack(artist, tracker, track, source)))
            .Where(track => track != null).Cast<ProviderTrackMetadata>().ToArray();
        if (tracks.Length == 0) return Failure<ProviderAlbumMetadata>(ProviderErrorKind.NotFound);
        return ProviderOutcome<ProviderAlbumMetadata>.Success(new(request.Id, tracks[0].AlbumTitle!,
            [new(artist.Name, new(ProviderId, ProviderResourceKind.Artist, trackerId))], tracks.Length,
            tracks[0].Artwork, tracker.ETag, tracks: tracks));
    }

    public async Task<ProviderOutcome<ProviderPage<ProviderArtistMetadata>>> SearchArtistsAsync(
        ProviderExecutionContext context,
        ProviderMetadataSearchRequest request)
    {
        var error = ValidateContext(context);
        if (error != null) return Failure<ProviderPage<ProviderArtistMetadata>>(error);
        if (!TryOffset(request.Page.Cursor, out var offset))
            return Failure<ProviderPage<ProviderArtistMetadata>>(ProviderErrorKind.PermanentFailure);
        var index = await _catalog.GetArtistIndexAsync(context.CancellationToken).ConfigureAwait(false);
        if (!index.IsSuccess) return ProviderOutcome<ProviderPage<ProviderArtistMetadata>>.Failure(index.Error!);

        var tokens = Tokens(request.Query);
        var artists = index.RequireValue().Artists
            .Where(artist => tokens.Count == 0 || Tokens(artist.Name).All(tokens.Contains))
            .OrderBy(artist => Normalize(artist.Name), StringComparer.Ordinal)
            .ThenBy(artist => artist.Tracker, StringComparer.Ordinal)
            .Select(artist => new ProviderArtistMetadata(
                new ProviderExternalResourceId(ProviderId, ProviderResourceKind.Artist, artist.Tracker),
                artist.Name,
                artwork: null,
                snapshotVersion: null))
            .ToArray();
        var page = artists.Skip(offset).Take(request.Page.Limit).ToArray();
        var next = offset + page.Length < artists.Length
            ? (offset + page.Length).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : null;
        return ProviderOutcome<ProviderPage<ProviderArtistMetadata>>.Success(new(
            ProviderId,
            page,
            next,
            next != null,
            null));
    }

    public async Task<ProviderOutcome<ProviderArtistMetadata>> GetArtistAsync(
        ProviderExecutionContext context,
        ProviderArtistLookupRequest request)
    {
        var error = ValidateContext(context, request.Id, ProviderResourceKind.Artist);
        if (error != null) return Failure<ProviderArtistMetadata>(error);
        if (!ArtistGridTrackId.TryNormalizeTracker(request.Id.Value, out var tracker))
            return Failure<ProviderArtistMetadata>(ProviderErrorKind.NotFound);
        var index = await _catalog.GetArtistIndexAsync(context.CancellationToken).ConfigureAwait(false);
        if (!index.IsSuccess) return ProviderOutcome<ProviderArtistMetadata>.Failure(index.Error!);
        var artist = index.RequireValue().Artists.FirstOrDefault(item =>
            item.Tracker.Equals(tracker, StringComparison.Ordinal));
        return artist == null
            ? Failure<ProviderArtistMetadata>(ProviderErrorKind.NotFound)
            : ProviderOutcome<ProviderArtistMetadata>.Success(new(
                request.Id,
                artist.Name,
                artwork: null,
                snapshotVersion: null));
    }

    public Task<ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>> GetArtistAlbumsAsync(
        ProviderExecutionContext context,
        ProviderArtistItemsRequest request) =>
        Task.FromResult(Failure<ProviderPage<ProviderAlbumMetadata>>(ProviderErrorKind.NotSupported));

    public async Task<ProviderOutcome<ProviderPage<ProviderTrackMetadata>>> GetArtistTracksAsync(
        ProviderExecutionContext context,
        ProviderArtistItemsRequest request)
    {
        var error = ValidateContext(context, request.Id, ProviderResourceKind.Artist);
        if (error != null) return Failure<ProviderPage<ProviderTrackMetadata>>(error);
        var artist = await GetArtistAsync(context, new ProviderArtistLookupRequest(request.Id,
            request.ExpectedSnapshotVersion)).ConfigureAwait(false);
        if (!artist.IsSuccess) return ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(artist.Error!);
        var page = await SearchTracksAsync(context, new ProviderMetadataSearchRequest(
            artist.RequireValue().Name, request.Page)).ConfigureAwait(false);
        return page;
    }

    public Task<ProviderOutcome<ProviderPage<ProviderTrackMetadata>>> GetSimilarTracksAsync(
        ProviderExecutionContext context,
        ProviderSimilarTracksRequest request) =>
        Task.FromResult(Failure<ProviderPage<ProviderTrackMetadata>>(ProviderErrorKind.NotSupported));

    public Task<ProviderOutcome<ProviderPage<ProviderArtistMetadata>>> GetSimilarArtistsAsync(
        ProviderExecutionContext context,
        ProviderSimilarArtistsRequest request) =>
        Task.FromResult(Failure<ProviderPage<ProviderArtistMetadata>>(ProviderErrorKind.NotSupported));

    internal async Task<ProviderOutcome<ArtistGridResolvedTrack>> ResolveTrackAsync(
        ProviderExecutionContext context,
        ProviderExternalResourceId id)
    {
        var error = ValidateContext(context, id, ProviderResourceKind.Track);
        if (error != null) return Failure<ArtistGridResolvedTrack>(error);
        if (!ArtistGridTrackId.TryParse(id.Value, out var tracker, out var gid, out var sourceHash))
            return Failure<ArtistGridResolvedTrack>(ProviderErrorKind.NotFound);
        return await _catalog.ResolveTrackAsync(tracker, gid, sourceHash, context.CancellationToken)
            .ConfigureAwait(false);
    }

    internal static ProviderError? ValidateContext(
        ProviderExecutionContext context,
        ProviderExternalResourceId? resourceId = null,
        ProviderResourceKind resourceKind = ProviderResourceKind.Unknown)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (resourceId != null)
        {
            try { context.RequireResourceOwner(resourceId, resourceKind); }
            catch (ArgumentException) { return new ProviderError(ProviderErrorKind.Forbidden); }
        }
        if (!context.ProviderId.Equals(ArtistGridConstants.ProviderId, StringComparison.Ordinal) ||
            !context.Policy.AllowsProvider(ArtistGridConstants.ProviderId) || context.Account != null)
            return new ProviderError(ProviderErrorKind.Forbidden);
        if (context.CancellationToken.IsCancellationRequested)
            return new ProviderError(ProviderErrorKind.Canceled);
        if (context.IsExpired(DateTimeOffset.UtcNow))
            return new ProviderError(ProviderErrorKind.CapabilityUnavailable);
        return null;
    }

    // The stored names stand in while ArtistGrid can't be reached. A search that was given up has no answer to keep.
    private async Task<ProviderOutcome<ArtistGridArtistIndex>> GetArtistIndexAsync(ArtistGridTitleIndex? titles,
        CancellationToken cancellationToken)
    {
        var current = await _catalog.GetArtistIndexAsync(cancellationToken).ConfigureAwait(false);
        return current.IsSuccess || titles == null || current.Error!.Kind == ProviderErrorKind.Canceled
            ? current
            : ProviderOutcome<ArtistGridArtistIndex>.Success(titles.Artists);
    }

    private static IReadOnlyList<ArtistMatch> FindArtists(
        ArtistGridArtistIndex index,
        IReadOnlyList<string> queryTokens)
    {
        var query = queryTokens.ToHashSet(StringComparer.Ordinal);
        return index.Artists
            .Select(artist =>
            {
                var artistTokens = Tokens(artist.Name);
                var matches = artistTokens.Count > 0 && artistTokens.All(query.Contains);
                var remaining = queryTokens.ToList();
                if (matches)
                {
                    foreach (var token in artistTokens)
                    {
                        var position = remaining.IndexOf(token);
                        if (position >= 0) remaining.RemoveAt(position);
                    }
                }
                return new ArtistMatch(artist, matches, remaining);
            })
            .Where(item => item.Matches)
            .OrderByDescending(item => Tokens(item.Artist.Name).Count)
            .ThenBy(item => Normalize(item.Artist.Name), StringComparer.Ordinal)
            .ThenBy(item => item.Artist.Tracker, StringComparer.Ordinal)
            .ToArray();
    }

    private static ProviderTrackMetadata? TryMapTrack(
        ArtistGridArtist artist,
        ArtistGridTracker tracker,
        ArtistGridRawTrack track,
        ArtistGridSource source)
    {
        if (!IsUsableTrack(track) || !SafeText(track.Title, 500) ||
            track.AlbumTitle != null && !SafeText(track.AlbumTitle, 500) ||
            track.Credits.Any(value => !SafeText(value, 300)) ||
            !SafeText(artist.Name, 500) ||
            artist.Credit != null && !SafeText(artist.Credit, 500)) return null;
        var title = track.Title;
        if (!string.IsNullOrWhiteSpace(track.AvailableLength) &&
            !track.AvailableLength.Equals("full", StringComparison.OrdinalIgnoreCase))
            title += $" [{track.AvailableLength}]";
        if (!SafeText(title, 500)) return null;
        var idValue = ArtistGridTrackId.Create(tracker.Tracker, tracker.Gid, source.Hash);
        if (idValue.Length > 200 - "ext-artistgrid-song-".Length) return null;
        var artistName = artist.Name;
        var credits = new[] { artistName }.Concat(track.Credits).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var artistCredits = credits
            .Select((name, offset) => new ProviderArtistCredit(
                name,
                offset == 0
                    ? new ProviderExternalResourceId(ArtistGridConstants.ProviderId, ProviderResourceKind.Artist, artist.Tracker)
                    : null))
            .ToArray();
        var trackId = new ProviderExternalResourceId(ArtistGridConstants.ProviderId, ProviderResourceKind.Track, idValue);
        var albumId = track.AlbumTitle == null ? null : new ProviderExternalResourceId(ArtistGridConstants.ProviderId,
            ProviderResourceKind.Album, ArtistGridTrackId.Create(tracker.Tracker, tracker.Gid, AlbumHash(track.AlbumTitle)));
        return new ProviderTrackMetadata(
            trackId,
            title,
            artistCredits,
            albumId: albumId,
            albumTitle: track.AlbumTitle,
            duration: track.Duration,
            snapshotVersion: tracker.ETag,
            albumArtist: artistName,
            contributors: track.Contributors,
            isBestVersion: track.BestVersion,
            releaseDate: track.FileDate,
            year: int.TryParse(track.FileDate?[..4], out var year) ? year : null,
            notes: track.Notes,
            artwork: track.ArtworkUrl == null ? new ProviderArtworkReference(resourceId: albumId ?? trackId, revision: "artistgrid-cover-v1")
                : new ProviderArtworkReference(publicUri: new Uri(track.ArtworkUrl)),
            alternateTitles: track.AlternateTitles.Select(value => value.Trim())
                .Where(value => SafeText(value, 500)).Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToArray());
    }

    private static string AlbumHash(string album) => ArtistGridTrackId.HashSource("album:" + album);

    private static bool IsUsableTrack(ArtistGridRawTrack track) => track.Sources.Count > 0;

    private static bool IsTitleMatch(ArtistGridRawTrack track, IReadOnlyList<string> tokens) =>
        tokens.Count == 0 || Tokens(string.Join(' ', new[] { track.Title }.Concat(track.AlternateTitles)))
            .ToHashSet(StringComparer.Ordinal).IsSupersetOf(tokens);

    /// <summary>
    /// How well a song fits the words of a search, and whether it does so by another title of it: 0 when a title is just
    /// those words, 1 when one has them side by side, 2 when the title it is shown by has one more word between them, and
    /// <see cref="Scattered"/> when they are only somewhere in its titles.
    /// </summary>
    private static (int Fit, bool Other) TitleFit(ArtistGridRawTrack track, string artist, IReadOnlyList<string> words)
    {
        if (words.Count == 0 || IsWhole(track.Title)) return (0, false);
        if (track.AlternateTitles.Any(IsWhole)) return (0, true);
        var typed = words.ToHashSet(StringComparer.Ordinal);
        if (HasTogether(track.Title)) return (1, false);
        if (track.AlternateTitles.Any(HasTogether)) return (1, true);
        return (HasWithin(track.Title, typed.Count + 1) ? 2 : Scattered, false);

        // The notes after a name, "[V2] [OG File]", and the artist before it, "Mira Vane - Glass Harbor", aren't part of it.
        bool IsWhole(string title)
        {
            if (Tokens(title).SequenceEqual(words, StringComparer.Ordinal)) return true;
            var name = NotesAfterTitle().Replace(title, string.Empty);
            var dash = name.IndexOf(" - ", StringComparison.Ordinal);
            if (dash > 0 && Tokens(name[..dash]).ToHashSet(StringComparer.Ordinal).IsSupersetOf(Tokens(artist))) name = name[(dash + 3)..];
            return Tokens(name).SequenceEqual(words, StringComparer.Ordinal);
        }

        // In any order, unless a word was typed twice: "bye bye" isn't every title with one "bye".
        bool HasTogether(string title) =>
            $" {string.Join(' ', Tokens(title))} ".Contains($" {string.Join(' ', words)} ", StringComparison.Ordinal) ||
            typed.Count == words.Count && HasWithin(title, typed.Count);

        bool HasWithin(string title, int length)
        {
            // Leaving out "the" or "and" isn't leaving out a word.
            var name = Tokens(title).Where(word => typed.Contains(word) || word is not ("the" or "a" or "and")).ToArray();
            for (var start = 0; start < name.Length; start++)
                if (typed.IsSubsetOf(name.Skip(start).Take(length))) return true;
            return false;
        }
    }

    private const int Scattered = 3;

    [System.Text.RegularExpressions.GeneratedRegex(@"(?:\s*(?:\[[^\]]*\]|\([^)]*\)))+\s*$")]
    private static partial System.Text.RegularExpressions.Regex NotesAfterTitle();

    internal static IReadOnlyList<string> Tokens(string value)
    {
        var normalized = Normalize(value);
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        foreach (var character in normalized)
        {
            if (char.IsLetterOrDigit(character)) current.Append(character);
            else if (current.Length > 0)
            {
                tokens.Add(current.ToString());
                current.Clear();
            }
        }
        if (current.Length > 0) tokens.Add(current.ToString());
        return tokens;
    }

    private static string Normalize(string value) => ArtistGridCatalog.NormalizeForSearch(value);

    private static bool SafeText(string value, int maximumLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximumLength &&
        value.Equals(value.Trim(), StringComparison.Ordinal) && !value.Any(char.IsControl);

    private static bool TryOffset(string? cursor, out int offset)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            offset = 0;
            return true;
        }
        return int.TryParse(cursor, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out offset) && offset >= 0;
    }

    private static ProviderOutcome<T> Failure<T>(ProviderErrorKind kind) =>
        ProviderOutcome<T>.Failure(new ProviderError(kind));

    private static ProviderOutcome<T> Failure<T>(ProviderError error) =>
        ProviderOutcome<T>.Failure(error);

    private sealed record ArtistMatch(
        ArtistGridArtist Artist,
        bool Matches,
        IReadOnlyList<string> RemainingTitleTokens);
}
