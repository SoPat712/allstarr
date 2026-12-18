using System.Text.Json;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace allstarr.Core.Music;

public sealed partial class MusicMixService : IDisposable
{
    private readonly MemoryCache radioCache = new(new MemoryCacheOptions { SizeLimit = 256 });
    private const int RadioChecks = 6;

    public async Task<IReadOnlyList<MusicSearchEntry<TPayload>>> RadioAsync<TPayload>(
        ProtocolExecutionContext context, string providerId, string resourceType, string externalId,
        string publicId, int limit, INativeMusicSearch<TPayload> native, CancellationToken cancellationToken = default)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, cancellationToken);
        caller.Token.ThrowIfCancellationRequested();
        var clock = timeProvider ?? TimeProvider.System;
        var started = clock.GetTimestamp();
        var deadline = clock.GetUtcNow().AddSeconds(5);
        if (context.Deadline < deadline) deadline = context.Deadline;
        if (deadline <= clock.GetUtcNow()) return [];
        var budgetDuration = deadline - clock.GetUtcNow();
        using var timeout = new CancellationTokenSource(budgetDuration > TimeSpan.Zero ? budgetDuration : TimeSpan.Zero, clock);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(caller.Token, timeout.Token);
        var token = bounded.Token;
        context = new(context.Protocol, context.BackendInstanceId, context.VerifiedBackendPrincipalId,
            context.Principal, context.CorrelationId, deadline, token, context.Client)
        { Policy = context.Policy };
        limit = Math.Clamp(limit, 1, 50);
        var result = new List<MusicSearchEntry<TPayload>>();
        var accepted = new List<Song>();
        var candidates = new List<Song>();
        var projection = musicSearch ?? new MusicSearchService(providers);
        string? cacheKey = null;
        var cached = false;
        string? seedArtist = null;
        var budgetCanceled = false;
        Task<MusicSearchEntry<TPayload>?>? seedCheck = null;
        Song? seedSong = null;
        using var seedSlot = new SemaphoreSlim(1);

        bool IsCallerAbort() => cancellationToken.IsCancellationRequested ||
            (context.CancellationToken.IsCancellationRequested && !timeout.IsCancellationRequested && clock.GetUtcNow() < deadline);
        try
        {
            if (effectivePolicies != null)
                context = context with
                {
                    Policy = await (context.Actor?.EffectiveUserId is { } user
                    ? effectivePolicies.ResolveForUserAsync(user, token) : effectivePolicies.ResolveAsync(token)).WaitAsync(token)
                };
            cacheKey = JsonSerializer.Serialize(new
            {
                context.Protocol,
                context.BackendInstanceId,
                context.VerifiedBackendPrincipalId,
                context.Actor,
                context.Policy,
                providerId,
                resourceType,
                externalId,
                publicId,
                limit
            });
            if (radioCache.TryGetValue<CachedRadio>(cacheKey, out var previous) && previous!.ExpiresAt > clock.GetUtcNow())
            {
                cached = true;
                seedArtist = previous.SeedArtist;
                foreach (var batch in previous.Songs.Chunk(50)) await AddAsync(batch);
            }
            else if (resourceType == "song")
            {
                Song? seed;
                using (RequestTiming.Current?.Stage("sources")) seed = await providers.GetSongAsync(context, providerId, externalId).WaitAsync(token);
                if (seed == null) return [];
                seedArtist = seed.Artist;
                // The song the radio starts from still leads, and only when it plays; but its check, which for a download
                // source resolves a stream and could use the whole budget, runs alongside the other songs' reads.
                candidates.Add(seed);
                seedSong = seed;
                seedCheck = context.Policy?.Includes(seed) == false ? Task.FromResult<MusicSearchEntry<TPayload>?>(null)
                    : CheckAsync(seed, seedSlot, token);
                if (result.Count < limit && !token.IsCancellationRequested)
                {
                    IReadOnlyList<Song> similar;
                    using (RequestTiming.Current?.Stage("sources"))
                        similar = await ReadRadioSourceAsync(providers.GetSimilarSongsAsync(context, providerId, externalId, limit), token) ?? [];
                    await AddAsync(similar);
                }
                if (result.Count < limit && !token.IsCancellationRequested && similarSongs != null)
                {
                    IReadOnlyList<SimilarTrackSuggestion> suggestions;
                    using (RequestTiming.Current?.Stage("sources"))
                        suggestions = (await similarSongs.FindAsync(context, seed.Artist, seed.Title, seed.Id,
                            Math.Min(limit, SuggestionLookups), token).WaitAsync(token)).Suggestions;
                    // The suggestions are looked up a few at a time rather than one after another, and added in order.
                    using var lookupSlots = new SemaphoreSlim(4);
                    using var lookupsDone = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var lookups = suggestions.Select(async suggestion =>
                    {
                        await lookupSlots.WaitAsync(lookupsDone.Token);
                        try
                        {
                            using (RequestTiming.Current?.Stage("sources"))
                                return await ReadRadioSourceAsync(providers.SearchAsync(context,
                                    $"{suggestion.Artist} {suggestion.Title}", 3, 0, 0), lookupsDone.Token);
                        }
                        finally { lookupSlots.Release(); }
                    }).ToArray();
                    try
                    {
                        for (var index = 0; index < suggestions.Count; index++)
                        {
                            if (result.Count >= limit || token.IsCancellationRequested) break;
                            var suggestion = suggestions[index];
                            var found = await lookups[index].WaitAsync(token);
                            await AddAsync(found?.Songs.Where(song =>
                                MusicCatalogMerge.LeadArtistMatches(song.Artist, FuzzyMatcher.NormalizeForMatching(suggestion.Artist)) &&
                                FuzzyMatcher.NormalizeForMatching(song.Title) == FuzzyMatcher.NormalizeForMatching(suggestion.Title)).ToArray() ?? []);
                        }
                    }
                    finally
                    {
                        // Lookups no longer needed are not waited for.
                        await lookupsDone.CancelAsync();
                        try { await Task.WhenAll(lookups); }
                        catch (OperationCanceledException) { }
                    }
                }
            }
            else if (resourceType == "artist")
            {
                var seed = await providers.GetArtistAsync(context, providerId, externalId).WaitAsync(token);
                if (seed == null) return [];
                await AddAsync((await ReadRadioSourceAsync(providers.GetArtistTracksAsync(context, providerId, externalId), token) ?? []).Take(10).ToArray());
                if (result.Count < limit && !token.IsCancellationRequested)
                {
                    var related = await ReadRadioSourceAsync(providers.GetSimilarArtistsAsync(context, providerId, externalId, 5), token) ?? [];
                    foreach (var artist in related.Take(5))
                    {
                        if (result.Count >= limit || token.IsCancellationRequested) break;
                        if (string.IsNullOrWhiteSpace(artist.ExternalId) || string.IsNullOrWhiteSpace(artist.ExternalProvider)) continue;
                        await AddAsync((await ReadRadioSourceAsync(providers.GetArtistTracksAsync(context,
                            artist.ExternalProvider, artist.ExternalId), token) ?? []).Take(10).ToArray());
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!IsCallerAbort())
        {
            budgetCanceled = true;
        }
        catch (Exception) when (!token.IsCancellationRequested) { }

        if (seedCheck != null && seedSong != null) await LeadWithSeedAsync(seedSong, seedCheck);

        if (IsCallerAbort())
        {
            caller.Token.ThrowIfCancellationRequested();
        }

        if (!cached && cacheKey != null && candidates.Count > 0)
            radioCache.Set(cacheKey, new CachedRadio(clock.GetUtcNow().AddMinutes(1), candidates.ToArray(), seedArtist),
                new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1) });
        if (taste != null && context.Actor?.EffectiveUserId is { } listener && accepted.Count > 0)
        {
            try
            {
                if (!budgetCanceled && !timeout.IsCancellationRequested && clock.GetUtcNow() < deadline)
                {
                    var ranked = await taste.RankAsync(listener, accepted, seedArtist, token);
                    return ranked.Select(song =>
                    {
                        var row = result[accepted.FindIndex(item => item.Id == song.Id)];
                        return row with { TasteReason = song.TasteReason, Song = row.Song?.WithTasteReason(song.TasteReason) };
                    }).ToArray();
                }
            }
            catch (OperationCanceledException) when (!IsCallerAbort())
            {
                budgetCanceled = true;
            }
            catch (Exception) { }
        }

        if (budgetCanceled || timeout.IsCancellationRequested || clock.GetUtcNow() >= deadline)
        {
            var elapsed = clock.GetElapsedTime(started);
            logger?.LogInformation("Instant mix for external song {ItemId} timed out after {ElapsedMilliseconds} ms; returning {SongCount} songs",
                publicId, (long)elapsed.TotalMilliseconds, result.Count);
        }

        return result;

        // The seed goes first once its check says it plays, in place of any copy of it already taken, and the list keeps
        // its limit.
        async Task LeadWithSeedAsync(Song seed, Task<MusicSearchEntry<TPayload>?> check)
        {
            MusicSearchEntry<TPayload>? row;
            if (check.IsCompletedSuccessfully) row = check.Result;
            else
            {
                try { row = await check.WaitAsync(token); }
                catch (OperationCanceledException) when (!IsCallerAbort()) { budgetCanceled = true; return; }
                catch (Exception) when (!token.IsCancellationRequested) { return; }
            }
            if (row == null) return;
            for (var index = accepted.Count - 1; index >= 0; index--)
            {
                if (!SameRadioRecording(accepted[index], seed) && (row.Native == null || result[index].Native?.Id != row.Native.Id)) continue;
                accepted.RemoveAt(index);
                result.RemoveAt(index);
            }
            accepted.Insert(0, seed);
            result.Insert(0, row);
            if (result.Count > limit)
            {
                accepted.RemoveAt(accepted.Count - 1);
                result.RemoveAt(result.Count - 1);
            }
            if (context.Actor?.EffectiveUserId != null)
            {
                try
                {
                    using (RequestTiming.Current?.Stage("store"))
                        await providers.RememberTrackAsync(context, seed.Id).WaitAsync(token);
                }
                // The seed already leads the answer; a store that fails or runs out of budget doesn't take it away.
                catch (Exception) when (!IsCallerAbort()) { }
            }
        }

        async Task AddAsync(IReadOnlyList<Song> songs)
        {
            if (token.IsCancellationRequested) return;
            candidates.AddRange(songs.Take(50));
            if (taste != null && context.Actor?.EffectiveUserId is { } user)
            {
                try
                {
                    using (RequestTiming.Current?.Stage("rank")) songs = await taste.RankAsync(user, songs, seedArtist, token);
                }
                catch (OperationCanceledException) when (!IsCallerAbort()) { return; }
                catch (Exception) { }
            }
            // Each song's match and playability are checked a few at a time rather than one after another, which used most
            // of the budget; songs are still taken in order.
            // The seed, offered again among its similar songs, is already being checked.
            var offered = songs.Take(50).Where(song => context.Policy?.Includes(song) != false &&
                (seedSong == null || song.Id != seedSong.Id)).ToArray();
            using var checkSlots = new SemaphoreSlim(RadioChecks);
            using var enough = CancellationTokenSource.CreateLinkedTokenSource(token);
            var checks = offered.Select(song => CheckAsync(song, checkSlots, enough.Token)).ToArray();
            try
            {
                for (var index = 0; index < offered.Length; index++)
                {
                    var song = offered[index];
                    if (token.IsCancellationRequested)
                    {
                        if (IsCallerAbort()) caller.Token.ThrowIfCancellationRequested();
                        break;
                    }
                    if (result.Count >= limit) break;
                    if (accepted.Any(other => SameRadioRecording(other, song))) continue;
                    try
                    {
                        var row = await checks[index].WaitAsync(token);
                        if (row == null) continue;
                        if (token.IsCancellationRequested)
                        {
                            if (IsCallerAbort()) caller.Token.ThrowIfCancellationRequested();
                            break;
                        }
                        if (row.Native != null && result.Any(existing => existing.Native?.Id == row.Native.Id)) continue;
                        accepted.Add(song);
                        result.Add(row);
                        if (context.Actor?.EffectiveUserId != null)
                            using (RequestTiming.Current?.Stage("store"))
                                await providers.RememberTrackAsync(context, song.Id).WaitAsync(token);
                    }
                    catch (OperationCanceledException) when (!IsCallerAbort())
                    {
                        break;
                    }
                    catch (Exception) when (!token.IsCancellationRequested) { }
                }
            }
            finally
            {
                // Checks of songs no longer needed stop with the answer.
                await enough.CancelAsync();
                try { await Task.WhenAll(checks); }
                catch (Exception) { }
            }
        }

        // A song's row as the listener would see it, or null when it can't be played or the check could not finish.
        async Task<MusicSearchEntry<TPayload>?> CheckAsync(Song song, SemaphoreSlim slots, CancellationToken checking)
        {
            await slots.WaitAsync(checking);
            try
            {
                IReadOnlyList<MusicSearchEntry<TPayload>> rows;
                using (RequestTiming.Current?.Stage("match")) rows = await projection.ProjectSongsAsync(context, [song], native, checking).WaitAsync(checking);
                var row = rows.FirstOrDefault();
                if (row == null) return null;
                if (row.Native == null)
                    using (RequestTiming.Current?.Stage("playable"))
                        if (!await providers.CanPlaySongAsync(context, song).WaitAsync(checking)) return null;
                return row;
            }
            finally { slots.Release(); }
        }
    }

    private static async Task<T?> ReadRadioSourceAsync<T>(Task<T> task, CancellationToken token)
    {
        try { return await task.WaitAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return default; }
        catch (Exception) when (!token.IsCancellationRequested) { return default; }
    }

    internal static bool SameRadioRecording(Song left, Song right) =>
        left.Id == right.Id || left.CanonicalRecordingId is { } recording && recording != Guid.Empty && recording == right.CanonicalRecordingId ||
        RadioIsrc(left.Isrc) is { } isrc && isrc == RadioIsrc(right.Isrc) ||
        MusicSearchService.MetadataRecordingsMatch(left, right);

    private static string? RadioIsrc(string? value)
    {
        var normalized = value?.Replace("-", "", StringComparison.Ordinal).Trim().ToUpperInvariant();
        return normalized?.Length == 12 ? normalized : null;
    }

    public void Dispose() => radioCache.Dispose();

    private sealed record CachedRadio(DateTimeOffset ExpiresAt, IReadOnlyList<Song> Songs, string? SeedArtist);
}
