using System.Collections.Concurrent;
using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Domain;

namespace allstarr.Core.Protocols;

public sealed partial class ProtocolProviderGateway
{
    // Search already found the other sources' copies of a song it lists as one row. They are kept until the song is played,
    // so its first play has all of them to choose from instead of only the source that names it. Held in memory: after a
    // restart the first play looks for other sources itself, as it does for a song search never listed.
    private const int SearchCopyLimit = 5_000;
    private static readonly TimeSpan SearchCopyLifetime = TimeSpan.FromHours(24);
    private readonly ConcurrentDictionary<(Guid User, string ItemId), SearchCopies> searchCopies = new();

    private sealed record SearchCopies(DateTimeOffset At, SearchCopy[] Copies);

    private sealed record SearchCopy(ProviderExternalResourceId Track, string? Isrc);

    /// <summary>Keeps the copies behind each row of an answer. Only copies proven to be the row's own recording count.</summary>
    private void KeepSearchCopies(ProtocolExecutionContext protocol, IReadOnlyList<Song> rows, IReadOnlyList<Song> found,
        EffectiveProviderPolicySnapshot? policy)
    {
        if (identities == null || protocol.IsReadOnly || protocol.Actor?.EffectiveUserId is not { } user) return;
        var merged = rows.Where(row => row.SearchRoutes.Count > 1).ToArray();
        if (merged.Length == 0) return;
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var byTrack = new Dictionary<ProviderExternalResourceId, Song>();
        foreach (var song in found)
            if (CopyTrack(song) is { } track) byTrack.TryAdd(track, song);
        foreach (var row in merged)
        {
            var copies = row.SearchRoutes.Where(track => IsAutomaticProvider(track.ProviderId, policy))
                .Select(track => (Track: track, Song: byTrack.GetValueOrDefault(track)))
                .Where(copy => copy.Song != null && (ReferenceEquals(copy.Song, row) || MusicSearchService.SameSearchRecording(row, copy.Song) ||
                    CopyTrack(row) is { } own && ServiceCatalog.Same(own.ProviderId, own.Value, copy.Track.ProviderId, copy.Track.Value)))
                .Select(copy => new SearchCopy(copy.Track, NormalizeIsrc(copy.Song!.Isrc))).ToArray();
            if (copies.Length > 1) searchCopies[(user, row.Id)] = new(now, copies);
        }
        if (searchCopies.Count <= SearchCopyLimit) return;
        // Dropping a tenth at a time keeps this from running on every search once the list is full.
        foreach (var old in searchCopies.ToArray().OrderBy(item => item.Value.At).Take(searchCopies.Count - SearchCopyLimit * 9 / 10).ToArray())
            searchCopies.TryRemove(old);
    }

    private static ProviderExternalResourceId? CopyTrack(Song song) =>
        string.IsNullOrWhiteSpace(song.ExternalProvider) || string.IsNullOrWhiteSpace(song.ExternalId) ? null
            : new(NormalizeProvider(song.ExternalProvider), ProviderResourceKind.Track, song.ExternalId);

    /// <summary>
    /// Joins the copies search found to the song about to play, once, so the play can be planned over all of them. Each is
    /// remembered the way playing it would: one that disagrees with what is already known about the song is left out.
    /// </summary>
    private async Task JoinSearchCopiesAsync(ProtocolExecutionContext protocol, string itemId, string trackItemId,
        EffectiveProviderPolicySnapshot? policy, ProviderAudioQuality quality)
    {
        if (identities == null || protocol.RequireActor() is not { EffectiveUserId: { } user } actor) return;
        var key = (user, itemId);
        if (!searchCopies.TryGetValue(key, out var kept) && !searchCopies.TryGetValue(key = (user, trackItemId), out kept)) return;
        // They stay until all are joined: a second request for the song that arrives meanwhile needs them as well, and so
        // does the next one when this one is cut short.
        if ((timeProvider ?? TimeProvider.System).GetUtcNow() - kept.At <= SearchCopyLifetime) await JoinAsync(kept.Copies);
        searchCopies.TryRemove(new(key, kept));

        async Task JoinAsync(SearchCopy[] copies)
        {
            foreach (var copy in copies.Where(copy => IsAutomaticProvider(copy.Track.ProviderId, policy)))
            {
                try
                {
                    var plan = await router.PlanAsync<IProviderStreamingCapability>(Request(actor, ProviderCapabilityKind.Streaming,
                        "playback-search-copy", [copy.Track.ProviderId], null, quality, allowManagedDownloads: true,
                        correlationId: protocol.CorrelationId, deadline: protocol.Deadline, cancellationToken: protocol.CancellationToken));
                    if (plan.Candidates.FirstOrDefault()?.Context is not { } context) continue;
                    await identities.RememberSourceAsync(context, copy.Track, itemId, context.Account != null && !IsPublicMetadataProvider(context.ProviderId)
                        ? ProviderIdentityScope.Account : ProviderIdentityScope.Catalog, copy.Isrc, protocol.CancellationToken);
                    if (await ReadPlaybackMetadataAsync(context, copy.Track) is { IsLocal: false } song && CopyTrack(song) == copy.Track)
                        await identities.RememberPlaybackMetadataAsync(context, copy.Track, song, protocol.CancellationToken);
                }
                catch (Exception error) when (!protocol.CancellationToken.IsCancellationRequested)
                {
                    logger?.LogDebug("A copy search found at {Provider} was left out ({ErrorType})", copy.Track.ProviderId, error.GetType().Name);
                }
            }
        }
    }
}
