using allstarr.Core.ClientApi;
using allstarr.Providers.Spotify;
using System.Security.Cryptography;
using System.Text;
using allstarr.Providers.Contracts;
using allstarr.Models.Domain;
using allstarr.Models.Lyrics;
using allstarr.Core.Settings;
using allstarr.Core.Downloads;
using allstarr.Core.Matching;
using allstarr.Core.Music;

namespace allstarr.Core.Protocols;

public sealed record ProtocolLyricsSources(
    Func<CancellationToken, Task<LyricsInfo?>>? Backend = null,
    Func<CancellationToken, Task<LyricsInfo?>>? Kept = null,
    bool HouseholdOnly = false)
{
    /// <summary>Reads only this source, still subject to the listener's availability policy.</summary>
    public string? OnlySourceId { get; init; }
    public bool ForPermanentSidecar { get; init; }
    public bool ReadOnly { get; init; }
    /// <summary>Answers a version list once the automatic choice is settled; versions still being looked up come back
    /// pending, and a lyrics update follows when they settle.</summary>
    public bool UntilChosen { get; init; }
    internal bool CacheOnly { get; init; }
    /// <summary>Waits a little longer than the response budget while nothing at all was found and sources still
    /// answer, for apps that remember "no lyrics" and cannot be told about later ones.</summary>
    internal bool WaitForFirstLyrics { get; init; }
}

public sealed record ProtocolLyricsCandidate(string SourceId, LyricsInfo? Lyrics)
{
    public string State { get; init; } = Lyrics == null ? "unavailable" : "ready";
    public bool IsDefaultVersion { get; init; } = true;
    internal LyricsScore? Assessment { get; init; }
    internal bool AutomaticEligible { get; init; } = true;
}

public interface IProtocolLyricsResolver
{
    Task<RichLyrics?> GetRichLyricsAsync(ProtocolExecutionContext context, Song song, string resourceKey,
        ProtocolLyricsSources? sources = null);

    Task<IReadOnlyList<ProtocolLyricsCandidate>> FindAllAsync(ProtocolExecutionContext protocol, Song song,
        string resourceKey, ProtocolLyricsSources? sources = null);

    Task<LyricsInfo?> FindAsync(ProtocolExecutionContext protocol, Song song, string resourceKey,
        ProtocolLyricsSources sources);

    Task<LyricsInfo?> FindAsync(
        ProtocolExecutionContext protocol,
        Song song,
        string resourceKey,
        string? sourceProvider = null,
        string? sourceExternalId = null,
        string? spotifyTrackId = null);
}

public sealed partial class ProtocolLyricsResolver(
    IProtocolProviderGateway providers,
    ILogger<ProtocolLyricsResolver> logger,
    ICrossProviderLinkResolver? crossLinks = null,
    IEffectiveProviderPolicyResolver? effectivePolicies = null,
    IKeptLyricsReader? keptLyrics = null,
    ILibraryIndexService? libraryIndex = null,
    IRecordingLyricsChoices? choices = null,
    ITrackIdentityService? identities = null,
    TimeProvider? timeProvider = null, IHostApplicationLifetime? lifetime = null,
    allstarr.Core.ClientEvents.ClientLyricsUpdates? clientUpdates = null,
    LyricsSearchIndex? searchIndex = null, LyricsSearchChanges? searchChanges = null,
    LyricsLookupOptions? lookupOptions = null, LyricsRefreshStore? refreshStore = null,
    allstarr.Core.Caching.IApplicationCache? applicationCache = null, LyricsSourcePicks? sourcePicks = null) : IProtocolLyricsResolver, IHostedService
{
    private async Task<LyricsPickShares> PicksAsync(CancellationToken token) =>
        sourcePicks == null ? LyricsPickShares.None : await sourcePicks.GetAsync(token);

    public async Task<RichLyrics?> GetRichLyricsAsync(ProtocolExecutionContext context, Song song, string resourceKey,
        ProtocolLyricsSources? sources = null) => RichLyricsMapper.Map(await FindAsync(
            context, MusicLyrics.ForLookup(song), resourceKey, sources ?? new ProtocolLyricsSources()));

    public async Task<IReadOnlyList<ProtocolLyricsCandidate>> FindAllAsync(ProtocolExecutionContext protocol, Song song,
        string resourceKey, ProtocolLyricsSources? sources = null)
    {
        ArgumentNullException.ThrowIfNull(song);
        var responseDeadline = LyricsClock.GetUtcNow().Add(LookupOptions.ResponseBudget);
        if (sources?.ReadOnly == true) protocol = protocol with { IsReadOnly = true };
        var preference = await ResolveChoiceAsync(protocol, song, sources?.HouseholdOnly == true, song.ExternalProvider, song.ExternalId);
        var results = new List<ProtocolLyricsCandidate>();
        await foreach (var candidate in ReadCandidatesAsync(new()
        {
            Protocol = protocol,
            Song = song,
            ResourceKey = preference.RecordingId?.ToString("N") ?? song.CanonicalRecordingId?.ToString("N") ?? resourceKey,
            SourceProvider = song.ExternalProvider,
            SourceExternalId = song.ExternalId,
            SpotifyTrackId = song.SpotifyId,
            Sources = sources ?? new(),
            PreferredSourceId = preference.SourceId,
            RecordingId = preference.RecordingId,
            RecordingDurationMs = preference.DurationMs,
            ResponseDeadline = responseDeadline
        }))
        {
            results.Add(candidate);
            if (results.Count == 20) break;
        }
        var assessed = Assess(results, song, preference.DurationMs, await PicksAsync(protocol.CancellationToken));
        if (refreshStore != null && preference.SourceId == null && preference.RecordingId is { } recording &&
            sources?.HouseholdOnly != true && sources?.ForPermanentSidecar != true && !protocol.IsReadOnly)
        {
            if (Best(assessed) is { Lyrics: not null } best)
            {
                best.Lyrics.Source = best.SourceId;
                var observedSong = MusicLyrics.ForLookup(song);
                observedSong.CanonicalRecordingId = recording;
                await refreshStore.ObserveAsync(protocol, observedSong, best.Lyrics, preference.DurationMs);
                if (providers is not IProtocolLyricsExecutionGateway && await refreshStore.RetainedAsync(protocol, recording) is { } retained)
                    await IndexAsync(protocol, observedSong, retained, recording);
            }
        }
        return assessed;
    }

    // Scores each version by itself, with the lift its source gets from listener picks when the household's shares are
    // given, and then against the others.
    internal static IReadOnlyList<ProtocolLyricsCandidate> Assess(IEnumerable<ProtocolLyricsCandidate> candidates, Song song,
        long? recordingDurationMs = null, LyricsPickShares? picks = null) => LyricsTimingAgreement.Compare(candidates.Select(candidate => candidate with
        {
            Assessment = candidate.AutomaticEligible
                ? (picks ?? LyricsPickShares.None).Apply(candidate.Assessment ?? LyricsQuality.Evaluate(candidate.Lyrics, song, recordingDurationMs), candidate.SourceId)
                : null
        }).ToArray());

    public Task<LyricsInfo?> FindAsync(ProtocolExecutionContext protocol, Song song, string resourceKey,
        ProtocolLyricsSources sources) => FindCoreAsync(protocol, song, resourceKey,
        song.ExternalProvider, song.ExternalId, song.SpotifyId, sources);

    public Task<LyricsInfo?> FindAsync(
        ProtocolExecutionContext protocol,
        Song song,
        string resourceKey,
        string? sourceProvider = null,
        string? sourceExternalId = null,
        string? spotifyTrackId = null) => FindCoreAsync(protocol, song, resourceKey,
        sourceProvider, sourceExternalId, spotifyTrackId, new ProtocolLyricsSources { WaitForFirstLyrics = true });

    private async Task<LyricsInfo?> FindCoreAsync(
        ProtocolExecutionContext protocol,
        Song song,
        string resourceKey,
        string? sourceProvider,
        string? sourceExternalId,
        string? spotifyTrackId,
        ProtocolLyricsSources sources)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        ArgumentNullException.ThrowIfNull(song);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceKey);
        protocol.CancellationToken.ThrowIfCancellationRequested();
        var started = LyricsClock.GetUtcNow();
        var responseDeadline = started.Add(LookupOptions.ResponseBudget);
        DateTimeOffset? firstLyricsDeadline = sources.WaitForFirstLyrics ? started.Add(LookupOptions.FirstLyricsBudget) : null;
        var preference = await ResolveChoiceAsync(protocol, song, sources.HouseholdOnly,
            sourceProvider, sourceExternalId);

        await foreach (var candidate in ReadCandidatesAsync(new()
        {
            Protocol = protocol,
            Song = song,
            ResourceKey = preference.RecordingId?.ToString("N") ?? resourceKey,
            SourceProvider = sourceProvider,
            SourceExternalId = sourceExternalId,
            SpotifyTrackId = spotifyTrackId,
            Sources = sources,
            PreferredSourceId = preference.SourceId,
            RecordingId = preference.RecordingId,
            RecordingDurationMs = preference.DurationMs,
            BestOnly = true,
            ResponseDeadline = responseDeadline,
            FirstLyricsDeadline = firstLyricsDeadline
        }))
        {
            var lyrics = candidate.Lyrics;
            if (lyrics == null) continue;
            lyrics = await RetainAsync(lyrics);
            if (!sources.HouseholdOnly && providers is not IProtocolLyricsExecutionGateway)
                await IndexAsync(protocol, song, lyrics, preference.RecordingId);
            Observe(lyrics);
            return lyrics;
        }
        var retained = await RetainAsync(null);
        Observe(retained);
        return retained;

        async Task<LyricsInfo?> RetainAsync(LyricsInfo? incoming)
        {
            if (refreshStore == null || preference.SourceId != null || preference.RecordingId is not { } recording ||
                sources.HouseholdOnly || sources.ForPermanentSidecar || protocol.IsReadOnly) return incoming;
            var observedSong = MusicLyrics.ForLookup(song);
            observedSong.CanonicalRecordingId = recording;
            await refreshStore.ObserveAsync(protocol, observedSong, incoming, preference.DurationMs);
            var saved = await refreshStore.RetainedAsync(protocol, recording);
            return saved ?? incoming;
        }

        void Observe(LyricsInfo? value)
        {
            if (providers is not IProtocolLyricsExecutionGateway && protocol.Actor?.EffectiveUserId is { } owner && !protocol.IsPreparation &&
                !sources.HouseholdOnly && !sources.ForPermanentSidecar)
                clientUpdates?.Observe(owner, string.IsNullOrWhiteSpace(protocol.RequestedItemId) ? song.Id : protocol.RequestedItemId, value);
        }
    }

    private async Task IndexAsync(ProtocolExecutionContext context, Song song, LyricsInfo? info, Guid? recordingId = null)
    {
        if (searchIndex == null || context.Protocol != ProtocolKind.Jellyfin || RichLyricsMapper.Map(info) is not { } rich) return;
        try
        {
            recordingId ??= (await ResolveChoiceAsync(context, song, false, song.ExternalProvider, song.ExternalId)).RecordingId;
            await searchIndex.StoreAsync(context, song, recordingId, rich, expectedProvenance: info?.CacheProvenance);
            if (context.Principal is { } principal && LyricsSearchIndex.ItemKey(song) is { } itemId)
                searchChanges?.SongChanged(principal.UserId, itemId);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Lyrics search indexing was deferred ({ErrorType})", exception.GetType().Name);
        }
    }

    private async Task<(Guid? RecordingId, string? SourceId, long? DurationMs)> ResolveChoiceAsync(ProtocolExecutionContext protocol,
        Song song, bool householdOnly, string? sourceProvider, string? sourceExternalId)
    {
        if (protocol.Actor == null) return (song.IsLocal ? null : song.CanonicalRecordingId, null, null);
        try
        {
            var (recordingId, recording) = await RecordingOfAsync(protocol, song, sourceProvider, sourceExternalId, protocol.CancellationToken);
            if (recordingId == null || recordingId == Guid.Empty) return (null, null, null);
            var layers = choices == null ? null : await choices.GetAsync(protocol, recordingId.Value);
            if (recording == null && identities != null)
            {
                try { recording = await identities.ResolveRecordingAsync(protocol.Actor, recordingId.Value.ToString("D"), protocol.CancellationToken); }
                catch (Exception exception) when (exception is not OperationCanceledException)
                { logger.LogWarning("Recording lyrics duration is unavailable; using the item duration"); }
            }
            return (recordingId, (householdOnly ? layers?.Household : layers?.Effective)?.SourceId, recording?.DurationMilliseconds);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Recording lyrics preferences are unavailable; using the configured source order");
            return (null, null, null);
        }
    }

    // What the log may say: a service's own words can carry an address or a token.
    private static string FailureReason(Exception exception) => exception switch
    {
        ProtocolProviderUnavailableException unavailable => unavailable.Message,
        HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status}",
        _ => exception.GetType().Name
    };

    // A source that finds lyrics by title and artist has no id for a song, so it gets a made-up one that stays the same for it.
    internal static string? SearchLookupId(string providerId, string resourceKey) =>
        providerId.Trim().ToLowerInvariant() is "lrclib" or "lyricsplus" or "musixmatch" or "lrcred" or "amll" or "zarzlrc" or "paxsenix" or
            "neteaselyrics" or "qqlyrics" or "kugoulyrics" or "lrcmux" or "unison" or "genius"
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(resourceKey))).ToLowerInvariant() : null;

    private static string? ResolveExternalId(
        string providerId,
        string resourceKey,
        string? sourceProvider,
        string? sourceExternalId,
        string? spotifyTrackId)
    {
        providerId = providerId.Trim().ToLowerInvariant();
        // Both read lyrics by Spotify track id, so they take only an id that really is one.
        if (providerId is "spicylyrics" or "spotify")
        {
            if (SpotifyTrackReference.TryNormalize(spotifyTrackId, out var known)) return known;
            return (string.Equals(sourceProvider, "spotify", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(sourceProvider, "spicylyrics", StringComparison.OrdinalIgnoreCase)) && SpotifyTrackReference.TryNormalize(sourceExternalId, out var selected)
                ? selected : null;
        }
        if (providerId == "amll")
        {
            var prefix = sourceProvider switch
            {
                "spotify" or "spicylyrics" => "spotify",
                ProviderIds.AppleMusicLegacy or ProviderIds.AppleMusicKit or ProviderIds.AppleDownload => ProviderIds.AppleShort,
                "netease" or "neteaselyrics" => "netease",
                "qq" or "qqlyrics" => "qq",
                _ => null
            };
            if (prefix == "spotify" && SpotifyTrackReference.TryNormalize(sourceExternalId, out var sourceSpotify)) return "spotify:" + sourceSpotify;
            if (prefix is "apple" or "netease" or "qq" && !string.IsNullOrWhiteSpace(sourceExternalId)) return prefix + ":" + sourceExternalId;
            if (SpotifyTrackReference.TryNormalize(spotifyTrackId, out var knownSpotify)) return "spotify:" + knownSpotify;
        }
        // These read by Apple song id, so an Apple song passes its id and any other song is found by search.
        if (providerId is "zarzlrc" or "paxsenix" && ProviderIds.IsAppleSongSource(sourceProvider) &&
            !string.IsNullOrWhiteSpace(sourceExternalId)) return "apple:" + sourceExternalId;
        if (providerId.Equals(sourceProvider, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(sourceExternalId))
            return sourceExternalId;
        if (SearchLookupId(providerId, resourceKey) is { } searched) return searched;
        if (providerId.Equals(sourceProvider, StringComparison.OrdinalIgnoreCase)) return sourceExternalId;
        var sourceIsApple = sourceProvider is not null &&
                            (sourceProvider.Equals("applemusic", StringComparison.OrdinalIgnoreCase) ||
                             sourceProvider.Equals(ProviderIds.AppleDownload, StringComparison.OrdinalIgnoreCase) ||
                             sourceProvider.Equals("spotiflac-apple-music", StringComparison.OrdinalIgnoreCase));
        return sourceIsApple && providerId is ProviderIds.AppleDownload or "spotiflac-apple-music"
            ? sourceExternalId
            : null;
    }
}
