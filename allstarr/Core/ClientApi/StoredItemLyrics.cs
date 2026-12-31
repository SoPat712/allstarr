using allstarr.Providers.Lrclib;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.Caching;
using allstarr.Providers.Contracts;
using allstarr.Core.Downloads;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Providers.Lyrics;
using allstarr.Providers.Spotify;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Models.Lyrics;

namespace allstarr.Core.ClientApi;

internal static class StoredItemLyrics
{
    public static async Task<ItemDetailsLyrics> ReadAsync(IApplicationCache cache, Song? song, Guid? recordingId,
        string? chosenSource, string? audioPath, EffectiveProviderPolicySnapshot policy, string lyricsEndpoint,
        ProtocolExecutionContext execution, IReadOnlyList<ProviderAccountRecord> accounts,
        IReadOnlyList<ProviderTrackIdentityRecord> identities, CancellationToken token, Action<RichLyrics>? observe = null, long? recordingDurationMs = null,
        LyricsInfo? automaticLyrics = null, Action<LyricsInfo>? observeInfo = null, LyricsJudgments? judgments = null)
    {
        if (song == null || policy.Preferences.ExplicitFilter == "CleanOnly" && !CleanRecordingPolicy.IsVerifiedClean(song))
            return new(false, null, null);
        // Observers need the parsed lyrics themselves, so only a plain availability check reuses earlier judgments.
        var judge = observe == null && observeInfo == null && (judgments ?? LyricsJudgments.Shared) is { Enabled: true } enabled ? enabled : null;
        var pick = new Pick(song, recordingDurationMs, chosenSource, judge, observe, observeInfo);
        if (chosenSource == null && automaticLyrics != null) pick.StartFrom(automaticLyrics, policy);
        var lookup = MusicLyrics.ForLookup(song);
        var providers = chosenSource != null ? [LyricsVersions.ProviderId(chosenSource)]
            : ProviderOrderPolicyCatalog.NormalizeOrder(ProviderCapabilityKind.Lyrics, policy.GetProviderOrder(ProviderCapabilityKind.Lyrics));
        foreach (var provider in providers.Where(provider => chosenSource == null ? policy.IsAutomatic(provider) : policy.IsEnabled(provider))
            .Where(provider => policy.Preferences.ExplicitFilter != "CleanOnly" || provider is "backend" or "kept"))
        {
            token.ThrowIfCancellationRequested();
            var settled = provider switch
            {
                "kept" => audioPath != null && pick.Consider(await KeptLyricsReader.ReadStoredSidecarAsync(song, audioPath, token), provider),
                "lrclib" => await ConsiderLrclibAsync(cache, lookup, pick),
                "musixmatch" or "spicylyrics" or "spotify" => await ConsiderAccountsAsync(cache, provider, song, lookup, recordingId, execution,
                    accounts, identities, observe != null, pick),
                "lrcred" or "amll" or "zarzlrc" or "paxsenix" or "neteaselyrics" or "qqlyrics" or "kugoulyrics" or "lrcmux" or "unison" or "genius" or "lyricsplus" =>
                    await ConsiderServiceAsync(cache, provider, song, lookup, recordingId, lyricsEndpoint, pick),
                _ => false
            };
            if (settled) break;
        }
        return pick.Best;
    }

    // The best of a song's stored lyrics so far.
    private sealed class Pick(Song song, long? durationMs, string? chosenSource, LyricsJudgments? judge, Action<RichLyrics>? observe,
        Action<LyricsInfo>? observeInfo)
    {
        private LyricsScore? score;
        private bool retained;

        public ItemDetailsLyrics Best { get; private set; } = new(false, null, chosenSource);

        // The lyrics last chosen automatically stand until better ones are found.
        public void StartFrom(LyricsInfo lyrics, EffectiveProviderPolicySnapshot policy)
        {
            if (judge?.Retained(lyrics, song, durationMs) is { } judged)
            {
                if (judged is { Score: { } known, Rich: { } rich } && policy.IsAutomatic(LyricsVersions.ProviderId(rich.SourceId)))
                    Retain(known, rich.Format, rich.SourceId);
            }
            else if (LyricsQuality.Evaluate(lyrics, song, durationMs) is { } evaluated && RichLyricsMapper.Map(lyrics) is { } mapped &&
                policy.IsAutomatic(LyricsVersions.ProviderId(mapped.Source.Id)))
            {
                Retain(evaluated, mapped.Format, mapped.Source.Id);
                observe?.Invoke(mapped);
                observeInfo?.Invoke(lyrics);
            }
        }

        private void Retain(LyricsScore known, string format, string source)
        {
            Best = new(true, format, source);
            score = known;
            retained = true;
        }

        /// <returns>Whether these are the lyrics somebody chose, so no other source is read.</returns>
        public bool Consider(LyricsInfo? info, string provider)
        {
            if (info == null) return false;
            if (judge?.Versions(provider, info, song, durationMs) is { } judged) return Decide(judged, provider);
            info.Source = provider;
            var versions = LyricsVersions.Candidates(provider, info);
            foreach (var version in versions)
            {
                if (info.Versions != null) version.Source = LyricsVersions.SourceId(provider, version.Metadata);
                if (version.Metadata?.DurationMs is { } milliseconds) version.Duration = (int)((milliseconds + 999) / 1000);
                if (RichLyricsMapper.Map(version) is { } rich) observe?.Invoke(rich);
                observeInfo?.Invoke(version);
            }
            if (IsChosen(provider))
            {
                var pinned = versions.FirstOrDefault(version => version.Source == chosenSource) ??
                    (RichLyricsMapper.Map(info) != null ? info : versions.FirstOrDefault());
                if (RichLyricsMapper.Map(pinned) is not { } rich) return false;
                if (info.Versions != null && ReferenceEquals(pinned, info)) observe?.Invoke(rich);
                Best = new(true, rich.Format, rich.Source.Id);
                return true;
            }
            foreach (var version in versions)
            {
                var candidate = LyricsQuality.Evaluate(version, song, durationMs);
                if (!Beats(candidate)) continue;
                score = candidate;
                Best = new(true, RichLyricsMapper.Map(version)!.Format, version.Source);
            }
            return false;
        }

        // Makes the same choice as Consider from a judgment of the same payload.
        private bool Decide(LyricsJudgment judged, string provider)
        {
            if (IsChosen(provider))
            {
                var pinned = judged.Versions.FirstOrDefault(version => version.Source == chosenSource);
                if ((pinned != null ? pinned.Rich : judged.Rich ?? judged.Versions.FirstOrDefault()?.Rich) is not { } rich) return false;
                Best = new(true, rich.Format, rich.SourceId);
                return true;
            }
            foreach (var version in judged.Versions.Where(version => Beats(version.Score)))
            {
                score = version.Score;
                Best = new(true, version.Rich!.Format, version.Source);
            }
            return false;
        }

        private bool IsChosen(string provider) => chosenSource != null && LyricsVersions.ProviderId(chosenSource) == provider;

        // Timed lyrics take the place of retained ones only when they fit the recording's length.
        private bool Beats(LyricsScore? candidate) => candidate != null && LyricsQuality.Better(candidate, score) &&
            (!retained || candidate.Reasons.Contains("duration_fits") || candidate.Reasons.Contains("plain_text"));
    }

    private static async Task<bool> ConsiderLrclibAsync(IApplicationCache cache, Song lookup, Pick pick)
    {
        try
        {
            var cached = await cache.GetStringAsync(LrclibService.CachePrefix + CacheKeyBuilder.BuildLyricsKey(
                string.Join(", ", Artists(lookup)), lookup.Title, lookup.Album, lookup.Duration ?? 0));
            var info = cached == null ? null : JsonSerializer.Deserialize<LyricsInfo>(cached, ClientApiContract.JsonOptions);
            if (info != null) info.Duration = lookup.Duration ?? 0;
            return pick.Consider(info, "lrclib");
        }
        catch (Exception error) when (error is not OperationCanceledException) { return false; }
    }

    private static async Task<bool> ConsiderAccountsAsync(IApplicationCache cache, string provider, Song song, Song lookup, Guid? recordingId,
        ProtocolExecutionContext execution, IReadOnlyList<ProviderAccountRecord> accounts, IReadOnlyList<ProviderTrackIdentityRecord> identities,
        bool selectedOnly, Pick pick)
    {
        try
        {
            var stored = await ReadAccountCacheAsync(cache, provider, Request(provider, song, lookup, recordingId), song, recordingId, execution,
                accounts, identities, selectedOnly);
            return stored is { Availability: ProviderLyricsAvailabilityState.Available } &&
                pick.Consider(LyricsVersions.Map(stored, provider, lookup.Duration), provider);
        }
        // A song no lyrics can be asked for, such as one with a line break in its title, has none kept.
        catch (ArgumentException) { return false; }
    }

    private static async Task<bool> ConsiderServiceAsync(IApplicationCache cache, string provider, Song song, Song lookup, Guid? recordingId,
        string lyricsEndpoint, Pick pick)
    {
        string key;
        if (provider == "lyricsplus")
        {
            try { key = LyricsPlusCapabilityAdapter.StoredCacheKey(lyricsEndpoint, Request(provider, song, lookup, recordingId)); }
            catch (ArgumentException) { return false; }
        }
        else
        {
            var scope = provider == "genius" ? "html-decoded:v1:" : provider is "neteaselyrics" or "qqlyrics" or "kugoulyrics" ? "native-words:v1:" : "";
            key = $"lyrics:v3:{provider}:" + scope + CanonicalCatalogKeys.Hash(JsonSerializer.Serialize(new
            {
                lookup.Isrc,
                TrackTitle = Trimmed(lookup.Title),
                ArtistNames = ArtistNames(lookup),
                AlbumTitle = Trimmed(lookup.Album),
                DurationSeconds = lookup.Duration
            }));
        }
        ProviderLyricsResult? stored;
        try
        {
            stored = await cache.GetAsync<ProviderLyricsResult>(key);
            if (stored == null && provider == "genius" &&
                await cache.GetAsync<ProviderLyricsResult>(key.Replace("html-decoded:v1:", "", StringComparison.Ordinal)) is
                { Availability: ProviderLyricsAvailabilityState.Available, Content: { } content } legacy)
            {
                var decoded = WebUtility.HtmlDecode(content);
                stored = new(legacy.Availability, legacy.Source, legacy.Format, decoded, "sha256:" + CanonicalCatalogKeys.Hash(decoded));
                await cache.SetAsync(key, stored, TimeSpan.FromDays(7));
            }
        }
        catch (Exception error) when (error is not OperationCanceledException) { return false; }
        return stored?.Availability == ProviderLyricsAvailabilityState.Available &&
            pick.Consider(LyricsVersions.Map(stored, provider, lookup.Duration), provider);
    }

    private static ProviderLyricsRequest Request(string provider, Song song, Song lookup, Guid? recordingId)
    {
        var selector = CanonicalCatalogKeys.Hash(recordingId?.ToString("N") ?? song.Id);
        var canonical = recordingId ?? new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(provider + "\n" + selector)).AsSpan(0, 16));
        return new(canonical, new(provider, ProviderResourceKind.Track, selector), preferredFormat: ProviderLyricsFormat.LineTimed,
            trackTitle: Trimmed(lookup.Title), artistNames: ArtistNames(lookup), albumTitle: Trimmed(lookup.Album), durationSeconds: lookup.Duration,
            isrc: lookup.Isrc);
    }

    private static string? Trimmed(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static IReadOnlyList<string> Artists(Song song) => song.Artists.Count > 0 ? song.Artists : [song.Artist];

    private static string[] ArtistNames(Song song) =>
        Artists(song).Where(artist => !string.IsNullOrWhiteSpace(artist)).Select(artist => artist.Trim()).ToArray();

    private static async Task<ProviderLyricsResult?> ReadAccountCacheAsync(IApplicationCache cache, string provider,
        ProviderLyricsRequest request, Song song, Guid? recordingId, ProtocolExecutionContext execution,
        IReadOnlyList<ProviderAccountRecord> accounts, IReadOnlyList<ProviderTrackIdentityRecord> identities, bool selectedOnly)
    {
        var contexts = accounts.Where(item => item.ProviderId == provider).OrderByDescending(item => item.OwnerUserId.HasValue)
            .Select(item => new ProviderAccountContext(item.Id, item.ProviderId, item.Scope, item.Revision,
                ownerUserId: item.OwnerUserId, secretReferenceId: item.SecretReferenceId)).ToList();
        if (provider == "musixmatch")
        {
            foreach (var account in contexts.Cast<ProviderAccountContext?>().Concat(selectedOnly && contexts.Count > 0 ? [] : new ProviderAccountContext?[] { null }))
            {
                execution.CancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (await cache.GetAsync<ProviderLyricsResult>(MusixmatchLyricsCapabilityAdapter.BuildCacheKey(account, request)) is
                        { Availability: ProviderLyricsAvailabilityState.Available } stored) return stored;
                }
                catch (Exception error) when (error is not OperationCanceledException) { }
            }
            return null;
        }
        var selectors = identities.Where(item => item.CanonicalRecordingId == recordingId && item.ProviderId == "spotify")
            .Select(item => item.ExternalId).Prepend(song.SpotifyId ?? (song.ExternalProvider == "spotify" ? song.ExternalId : null))
            .Select(item => SpotifyTrackReference.TryNormalize(item, out var id) ? id : null)
            .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        var knownSelector = song.SpotifyId ?? (song.ExternalProvider == "spotify" ? song.ExternalId : null);
        if (selectedOnly && !SpotifyTrackReference.TryNormalize(knownSelector, out _) && selectors.Length != 1) return null;
        foreach (var selector in selectors)
            foreach (var account in contexts)
            {
                execution.CancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (provider == "spotify")
                    {
                        if (account.SecretReferenceId == null) continue;
                        var selected = new ProviderLyricsRequest(request.CanonicalRecordingId, new(provider, ProviderResourceKind.Track, selector),
                            preferredFormat: request.PreferredFormat);
                        if (await cache.GetAsync<ProviderLyricsResult>(SpotifyPlaylistCapabilityAdapter.LyricsCacheKey(account, selected)) is
                            { Availability: ProviderLyricsAvailabilityState.Available } stored) return stored;
                        continue;
                    }
                    var key = SpicyLyricsCapabilityAdapter.StoredCacheKey(execution.RequireActor(), account, provider, selector!);
                    var entry = await cache.GetAsync<SpicyLyricsCapabilityAdapter.CachedLyrics>(key);
                    var now = DateTimeOffset.UtcNow;
                    if (entry != null && entry.FetchedAtUtc <= now && entry.ExpiresAtUtc > now && entry.ExpiresAtUtc > entry.FetchedAtUtc &&
                        entry.ExpiresAtUtc - entry.FetchedAtUtc <= TimeSpan.FromDays(30)) return entry.Result;
                }
                catch (Exception error) when (error is not OperationCanceledException) { }
            }
        return null;
    }
}
