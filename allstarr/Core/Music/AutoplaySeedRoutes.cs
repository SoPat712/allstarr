using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.ClientApi;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace allstarr.Core.Music;

/// <summary>A library song that may seed a service radio: its media server id and what identifies the recording.</summary>
public sealed record AutoplayLibrarySeed(string Source, Guid? Recording, string Title, string Artist, string? Isrc)
{
    /// <summary>The song as the library knows it, under the id of its copy at a service.</summary>
    public Song AsSong(string id) => new() { Id = id, Title = Title, Artist = Artist, Isrc = Isrc, CanonicalRecordingId = Recording };
}

/// <summary>A service song, named by its service and the service's own id.</summary>
public sealed record AutoplayServiceSong(string Provider, string ExternalId)
{
    public string Id => $"ext-{Provider}-song-{ExternalId}";
}

/// <summary>
/// Finds the service song that stands for a library song when radio and similar songs start from it: a copy linked to its
/// recording or named in its tags, else one search at the listener's first automatic service. Answers are kept for a while.
/// </summary>
public sealed class AutoplaySeedRoutes(IDbContextFactory<AllstarrDbContext> factory, IProtocolProviderGateway providers,
    ILogger<AutoplaySeedRoutes> logger, TimeProvider? timeProvider = null) : IDisposable
{
    private static readonly TimeSpan Found = TimeSpan.FromMinutes(30), NotFound = TimeSpan.FromMinutes(10);
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 4096 });

    /// <summary>
    /// The service song each library seed can stand for, keyed by its media server id; seeds with none are left out.
    /// Reads every seed's library row and linked copies in one database visit. With <paramref name="search"/>, a seed
    /// with no copy at one of the listener's automatic services is looked for at the first of them.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, AutoplayServiceSong>> FindAsync(ProtocolExecutionContext context,
        IReadOnlyList<AutoplayLibrarySeed> seeds, bool search, CancellationToken token)
    {
        var user = context.Actor?.EffectiveUserId;
        var result = new Dictionary<string, AutoplayServiceSong>(StringComparer.Ordinal);
        if (user == null || seeds.Count == 0) return result;
        var automatic = AutomaticProviders(context);
        if (automatic.Count == 0) return result;
        var unknown = new List<AutoplayLibrarySeed>();
        foreach (var seed in seeds.DistinctBy(seed => seed.Source))
        {
            if (!cache.TryGetValue(Key(user.Value, seed.Source), out AutoplayServiceSong[]? known) || known == null) unknown.Add(seed);
            else if (Usable(known, automatic) is { } song) result[seed.Source] = song;
        }
        if (unknown.Count == 0) return result;
        var stored = await StoredAsync(context, user.Value, unknown, token);
        foreach (var seed in unknown)
        {
            var found = stored.GetValueOrDefault(seed.Source) ?? [];
            var song = Usable(found, automatic);
            // A song may only be linked to the service its playlist came from, which can't play it.
            if (song == null)
            {
                if (!search) continue; // Not searched for: a later search may still find a copy.
                song = await SearchAsync(context, automatic, seed, token);
                if (song != null) found = [song];
            }
            cache.Set(Key(user.Value, seed.Source), found, new MemoryCacheEntryOptions
            { Size = 1, AbsoluteExpirationRelativeToNow = song != null ? Found : NotFound });
            if (song != null) result[seed.Source] = song;
        }
        return result;
    }

    /// <summary>A library song by its media server id, or null when the id isn't a song in the library.</summary>
    public async Task<AutoplayLibrarySeed?> SeedAsync(ProtocolExecutionContext context, string id, CancellationToken token)
    {
        var user = context.Actor?.EffectiveUserId;
        var spellings = LibraryItemAccess.Spellings(id).ToArray();
        await using var db = await factory.CreateDbContextAsync(token);
        return await db.LibraryTracks.AsNoTracking().Where(item => spellings.Contains(item.BackendItemId) &&
                item.BackendInstanceId == context.BackendInstanceId && item.IndexedAt != LibraryTrackRecord.Gone)
            .OrderByDescending(item => item.OwnerUserId == user)
            .Select(item => new AutoplayLibrarySeed(item.BackendItemId, item.CanonicalRecordingId, item.Title, item.Artist, item.Isrc))
            .FirstOrDefaultAsync(token);
    }

    public bool HasAutomaticService(ProtocolExecutionContext context) => AutomaticProviders(context).Count > 0;

    /// <summary>Something an autoplay worked out for this listener and wants to read again on its next page.</summary>
    internal bool TryRemembered<T>(string key, out T value) where T : class
    {
        value = null!;
        if (!cache.TryGetValue(key, out Remembered? found) || found is not { Value: T kept } || found.Until <= Clock.GetUtcNow()) return false;
        value = kept;
        return true;
    }

    internal void Remember<T>(string key, T value, TimeSpan duration) where T : class =>
        cache.Set(key, new Remembered(value, Clock.GetUtcNow() + duration), new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = duration });

    private TimeProvider Clock => timeProvider ?? TimeProvider.System;

    private sealed record Remembered(object Value, DateTimeOffset Until);

    internal void Forget(string key) => cache.Remove(key);

    private readonly Dictionary<string, Task> running = new(StringComparer.Ordinal);

    /// <summary>
    /// Work a page asks for but need not wait on, such as a service's similar songs: it runs on after the page that
    /// started it, within its own budget, and a page asking for the same key while it runs joins it. It runs apart from
    /// the request, so it must not use the request's own objects, and the request's timing does not count it.
    /// </summary>
    internal Task<T> Continue<T>(string key, Func<Task<T>> work)
    {
        lock (running)
        {
            if (running.TryGetValue(key, out var started)) return (Task<T>)started;
            Task<T> task;
            var waitedFor = ProviderRequestPriority.StillWaitedFor(work);
            using (ExecutionContext.SuppressFlow()) task = Task.Run(waitedFor);
            running[key] = task;
            task.ContinueWith(_ => { lock (running) running.Remove(key); }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return task;
        }
    }

    private static string Key(Guid user, string source) => $"route:{user:N}:{source}";

    private IReadOnlyList<string> AutomaticProviders(ProtocolExecutionContext context)
    {
        var available = providers.GetProviderOrder(ProviderCapabilityKind.Metadata) ?? [];
        return (context.Policy?.ApplyAutomaticProviderAvailability(ProviderCapabilityKind.Metadata, available) ?? available)
            .Where(provider => provider != "allstarr" && context.Policy?.IsAutomatic(provider) != false).ToArray();
    }

    // A remembered copy at a service the listener has since turned off or set to manual is not used.
    private static AutoplayServiceSong? Usable(IEnumerable<AutoplayServiceSong> songs, IReadOnlyList<string> automatic) =>
        songs.Select(song => (Song: song, Rank: Array.IndexOf(automatic.ToArray(), song.Provider)))
            .Where(item => item.Rank >= 0).OrderBy(item => item.Rank).Select(item => item.Song).FirstOrDefault();

    private async Task<Dictionary<string, AutoplayServiceSong[]>> StoredAsync(ProtocolExecutionContext context, Guid user,
        IReadOnlyList<AutoplayLibrarySeed> seeds, CancellationToken token)
    {
        var sources = seeds.Select(seed => seed.Source).ToArray();
        await using var db = await factory.CreateDbContextAsync(token);
        // The library keeps a row for each listener a shared song belongs to; the listener's own comes first.
        var rows = await db.LibraryTracks.AsNoTracking().Where(item => sources.Contains(item.BackendItemId) &&
                item.BackendInstanceId == context.BackendInstanceId && item.IndexedAt != LibraryTrackRecord.Gone)
            .Select(item => new { item.BackendItemId, item.OwnerUserId, item.CanonicalRecordingId, item.ProviderIdsJson })
            .ToArrayAsync(token);
        var recordings = seeds.Select(seed => seed.Source).ToDictionary(source => source, source =>
            seeds.First(seed => seed.Source == source).Recording ?? rows.Where(row => row.BackendItemId == source)
                .OrderByDescending(row => row.OwnerUserId == user).Select(row => row.CanonicalRecordingId).FirstOrDefault(id => id != null),
            StringComparer.Ordinal);
        var ids = recordings.Values.OfType<Guid>().Distinct().ToArray();
        var identities = ids.Length == 0 ? [] : await db.ProviderTrackIdentities.AsNoTracking().Where(item =>
                ids.Contains(item.CanonicalRecordingId) && item.ResourceKind == ProviderResourceKind.Track &&
                (item.Scope == ProviderIdentityScope.Catalog || db.ProviderAccounts.Any(account => account.Id == item.ProviderAccountId &&
                    account.Enabled && (account.OwnerUserId == user || account.OwnerUserId == null))))
            .ToArrayAsync(token);
        var result = new Dictionary<string, AutoplayServiceSong[]>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            var linked = recordings[source] is { } recording
                ? CatalogIdentityPolicy.OrderForPlayback(identities.Where(item => item.CanonicalRecordingId == recording)
                    .Where(CatalogIdentityPolicy.IsPlaybackEligible)).Select(item => new AutoplayServiceSong(item.ProviderId, item.ExternalId))
                : [];
            var tagged = rows.Where(row => row.BackendItemId == source).OrderByDescending(row => row.OwnerUserId == user)
                .SelectMany(row => TaggedSongs(row.ProviderIdsJson));
            result[source] = linked.Concat(tagged).DistinctBy(song => song.Id).ToArray();
        }
        return result;
    }

    // Media server tags can name a service's own id for the song, such as a "Deezer" id written by a tagger.
    private IEnumerable<AutoplayServiceSong> TaggedSongs(string json)
    {
        Dictionary<string, string>? tags = null;
        try { tags = JsonSerializer.Deserialize<Dictionary<string, string>>(json); }
        catch (JsonException) { }
        var known = providers.GetProviderOrder(ProviderCapabilityKind.Metadata) ?? [];
        foreach (var (name, value) in tags ?? new Dictionary<string, string>())
            if (known.FirstOrDefault(provider => string.Equals(provider, name, StringComparison.OrdinalIgnoreCase)) is { } provider &&
                !string.IsNullOrWhiteSpace(value) && value.Length <= 200 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or ':'))
                yield return new(provider, value.Trim());
    }

    private async Task<AutoplayServiceSong?> SearchAsync(ProtocolExecutionContext context, IReadOnlyList<string> automatic,
        AutoplayLibrarySeed seed, CancellationToken token)
    {
        var title = FuzzyMatcher.StripDecorators(MusicLyrics.StripPresentationLabels(seed.Title));
        var artist = MusicLyrics.StripPresentationLabels(seed.Artist);
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist)) return null;
        var provider = automatic[0];
        try
        {
            var answer = await providers.SearchAutomaticProviderSongsAsync(context, provider, title + " " + artist, 5).WaitAsync(token);
            if (!answer.IsSuccess) return null;
            var titleKey = FuzzyMatcher.NormalizeForMatching(title);
            var artistKey = FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.SplitCredits(artist).FirstOrDefault() ?? artist);
            var isrc = Isrc(seed.Isrc);
            var songs = answer.RequireValue().Where(song => song.ExternalProvider == provider && !string.IsNullOrWhiteSpace(song.ExternalId)).ToArray();
            var match = songs.FirstOrDefault(song => isrc != null && Isrc(song.Isrc) == isrc) ?? songs.FirstOrDefault(song =>
                MusicCatalogMerge.LeadArtistMatches(song.Artist, artistKey) &&
                FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.StripDecorators(song.Title)) == titleKey);
            return match == null ? null : new(provider, match.ExternalId!);
        }
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
        {
            logger.LogDebug("Autoplay could not look up a library song at a service ({ErrorType})", error.GetType().Name);
            return null;
        }
    }

    internal static string? Isrc(string? value)
    {
        var normalized = value?.Replace("-", "", StringComparison.Ordinal).Trim().ToUpperInvariant();
        return normalized?.Length == 12 ? normalized : null;
    }

    public void Dispose() => cache.Dispose();
}
