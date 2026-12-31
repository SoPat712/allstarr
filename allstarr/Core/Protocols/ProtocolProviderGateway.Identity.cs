using allstarr.Core.Artwork;
using allstarr.Core.Caching;
using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
using allstarr.Core.Storage;
using allstarr.Core.Settings;
using allstarr.Models.Domain;
using allstarr.Services.Local;

namespace allstarr.Core.Protocols;

public sealed partial class ProtocolProviderGateway
{
    private static ProtocolExecutionContext PublicMetadataContext(CancellationToken cancellationToken) =>
        new(ProtocolKind.Jellyfin, "public", "public", null, "public-metadata", DateTimeOffset.UtcNow.AddSeconds(30), cancellationToken);

    public async Task<Song?> GetStoredSongAsync(ProtocolExecutionContext protocol, string providerId, string externalId)
    {
        providerId = NormalizeProvider(providerId);
        var policy = await ResolveEffectivePolicyAsync(protocol);
        if (providerId != "allstarr" && policy?.IsEnabled(providerId) == false) return null;
        var actor = protocol.Actor ?? new ProviderActorContext(ProviderActorKind.PublicRead, null);
        // Explicit selections keep their source metadata and never consult recording aliases.
        if (providerId != "allstarr" && !IsAutomaticProvider(providerId, policy))
        {
            var selected = await ReadCachedSongAsync(actor, providerId, externalId);
            if (selected == null || policy?.Includes(selected) == false) return null;
            if (MediaFacts is { } selectedStore) await selectedStore.ApplyStoredMediaFactsAsync(actor, [selected], protocol.CancellationToken);
            return selected;
        }
        var itemId = $"ext-{NormalizeProvider(providerId)}-song-{externalId}";
        var songs = identities == null ? [] :
            (await identities.GetStoredSongsAsync(actor, itemId, protocol.CancellationToken))?.ToList() ?? [];
        if (keptFiles != null && await keptFiles.FindSongAsync(actor, itemId, protocol.CancellationToken) is { } retained)
            songs.Add(retained);
        if (songs.Count == 0 && await ReadCachedSongAsync(actor, providerId, externalId) is { } cached)
            songs.Add(cached);
        for (var index = 0; index < songs.Count; index++)
        {
            var source = songs[index];
            if (source.ExternalId == null || await ReadCachedSongAsync(actor, source.ExternalProvider!, source.ExternalId) is not { } recent) continue;
            recent.Id = source.Id;
            recent.CanonicalRecordingId = source.CanonicalRecordingId;
            if (!string.IsNullOrWhiteSpace(recent.AlbumId) || string.IsNullOrWhiteSpace(source.AlbumId))
                songs[index] = recent;
        }
        if (!songs.Any(song => song.ExternalProvider == "allstarr" && song.Size is > 0) &&
            await PickedSongAsync(protocol, providerId, externalId, policy) is { } picked)
            return await GetStoredSongAsync(protocol, picked.ProviderId, picked.Value);
        if (songs.Count == 0) return null;
        var allowed = songs.Where(song => (NormalizeProvider(song.ExternalProvider) == "allstarr" ||
            IsAutomaticProvider(NormalizeProvider(song.ExternalProvider), policy)) &&
            policy?.Includes(song) != false).ToArray();
        if (allowed.Length == 0) return null;
        var chosen = ChooseDisplaySource(protocol, allowed, ResolveProviderOrder(ProviderCapabilityKind.Metadata, policy));
        if (string.IsNullOrWhiteSpace(chosen.Title) || string.IsNullOrWhiteSpace(chosen.Artist))
        {
            var kept = allowed.FirstOrDefault(song => NormalizeProvider(song.ExternalProvider) == "allstarr" &&
                !string.IsNullOrWhiteSpace(song.Title) && !string.IsNullOrWhiteSpace(song.Artist));
            if (kept == null) return null;
            chosen = kept;
        }
        if (songs.FirstOrDefault(song => song.ExternalProvider == "allstarr" && song.Size is > 0) is { } keptSource)
        {
            chosen.Size = keptSource.Size;
            chosen.Container = keptSource.Container;
            chosen.Codec = keptSource.Codec;
            chosen.Bitrate = keptSource.Bitrate;
            chosen.SampleRate = keptSource.SampleRate;
            chosen.BitDepth = keptSource.BitDepth;
            chosen.Channels = keptSource.Channels;
        }
        await UseSharedCoverAsync(protocol, itemId, chosen, allowed, ResolveProviderOrder(ProviderCapabilityKind.Metadata, policy));
        NormalizeDisplaySource(chosen);
        if (MediaFacts is { } store) await store.ApplyStoredMediaFactsAsync(actor, [chosen], protocol.CancellationToken);
        await RememberSongArtworkAsync(protocol, policy, chosen);
        return chosen;
    }

    // The service a song's details come from depends on what is playing and on which services answered. Its cover doesn't.
    private async Task UseSharedCoverAsync(ProtocolExecutionContext protocol, string askedId, Song song, IReadOnlyList<Song> copies,
        IReadOnlyList<string> order)
    {
        var services = copies.Where(copy => NormalizeProvider(copy.ExternalProvider) != "allstarr" && copy.ExternalId != null)
            .OrderBy(copy => DisplayProviderPriority(copy.ExternalProvider)).ThenBy(copy => ProviderPriority(order, copy.ExternalProvider))
            .ThenBy(copy => copy.ExternalProvider, StringComparer.Ordinal).ThenBy(copy => copy.ExternalId, StringComparer.Ordinal).ToArray();
        // What people upload names no real album, so an upload's picture counts only when nothing else has one.
        if (SharedCover.Services(services) < 2 ||
            (SharedCover.Pick(services.Where(copy => DisplayProviderPriority(copy.ExternalProvider) != UploadPriority)) ??
                SharedCover.Pick(services)) is not { } shared) return;
        (song.CoverArtUrl, song.CoverArtUrlLarge) = (shared.CoverArtUrl, shared.CoverArtUrlLarge);
        // Without a sign-in only some of the services are known, so that answer isn't kept for the others.
        if (protocol.Actor?.EffectiveUserId == null) return;
        // The song's public id can carry another number than its recording, and an app may still ask by a merged one's.
        var ids = services.Select(copy => (NormalizeProvider(copy.ExternalProvider), copy.ExternalId!)).ToHashSet();
        if (song.CanonicalRecordingId is { } recording) ids.Add(("allstarr", recording.ToString("D")));
        foreach (var id in new[] { askedId, song.Id })
            if (LocalLibraryService.ParseExternalResource(id) is { type: "song", provider: { } provider, externalId: { } externalId })
                ids.Add((NormalizeProvider(provider), externalId));
        try { await shownCovers.KeepSharedAsync(ids, shared.CoverArtUrl); }
        catch (Exception error) { logger?.LogDebug("Could not keep a song's cover ({ErrorType})", error.GetType().Name); }
    }

    private Song ChooseDisplaySource(ProtocolExecutionContext protocol, IReadOnlyList<Song> songs,
        IReadOnlyList<string> order)
    {
        var actor = protocol.Actor ?? new ProviderActorContext(ProviderActorKind.PublicRead, null);
        var sources = songs.SelectMany(song => new[] { $"ext-{song.ExternalProvider}-song-{song.ExternalId}",
                $"ext-{PublicProviderId(new(NormalizeProvider(song.ExternalProvider), ProviderResourceKind.Track, song.ExternalId!))}-song-{song.ExternalId}" })
            .Append(songs[0].Id).Select(id => playbackActivity?.StreamFor(actor.EffectiveUserId, protocol.Client.DeviceId, id))
            .Where(source => source != null && source.Matches(protocol.Protocol.ToString().ToLowerInvariant(), protocol.BackendInstanceId))
            .OrderByDescending(source => source!.OpenedAt).ToArray();
        var playing = sources.FirstOrDefault();
        return songs.OrderByDescending(song => !string.IsNullOrWhiteSpace(song.AlbumId))
            .ThenByDescending(song => DisplayProviderPriority(song.ExternalProvider) != UploadPriority && !string.IsNullOrWhiteSpace(song.Album))
            .ThenByDescending(song => playing != null && NormalizeProvider(song.ExternalProvider) == NormalizeProvider(playing.ProviderId) &&
                song.ExternalId == playing.ExternalId)
            .ThenBy(song => DisplayProviderPriority(song.ExternalProvider))
            .ThenBy(song => ProviderPriority(order, song.ExternalProvider))
            .ThenBy(song => song.ExternalProvider, StringComparer.Ordinal)
            .ThenBy(song => song.ExternalId, StringComparer.Ordinal).First();
    }

    private async Task CacheSongsAsync(ProviderExecutionContext context, IReadOnlyList<Song> songs, bool detail = false)
    {
        await RememberShownCoversAsync(songs);
        foreach (var song in songs.Where(item => !item.IsLocal && !string.IsNullOrWhiteSpace(item.ExternalId)))
        {
            await CacheMetadataAsync(context, ProviderResourceKind.Track, song.ExternalId!, song);
            if (detail) await CacheMetadataAsync(context, ProviderResourceKind.Track, song.ExternalId!, song, true);
        }
    }

    private static void ApplyDisplaySource(Song song, Song source)
    {
        song.Title = source.Title;
        song.AlternateTitles = source.AlternateTitles?.ToList() ?? [];
        song.Artist = source.Artist;
        song.Artists = source.Artists.ToList();
        song.ArtistId = source.ArtistId;
        song.ArtistIds = source.ArtistIds.ToList();
        song.Album = source.Album;
        song.AlbumId = source.AlbumId;
        song.AlbumArtist = source.AlbumArtist;
        song.AlbumArtists = source.AlbumArtists.ToList();
        song.ProviderIds = new(source.ProviderIds);
        song.Year = source.Year;
        song.CoverArtUrl = source.CoverArtUrl;
        song.CoverArtUrlLarge = source.CoverArtUrlLarge;
        song.ExternalProvider = source.ExternalProvider;
        song.ExternalId = source.ExternalId;
        song.Isrc = source.Isrc;
        song.Track = source.Track;
        song.DiscNumber = source.DiscNumber;
        song.TotalTracks = source.TotalTracks;
        song.TotalDiscs = source.TotalDiscs;
        song.Upc = source.Upc;
        song.MusicalKey = source.MusicalKey;
        song.Notes = source.Notes;
        song.ReplayGain = source.ReplayGain;
        song.Genres = source.Genres.ToList();
        song.Genre = source.Genre;
        song.ReleaseDate = source.ReleaseDate;
        song.ExplicitContentLyrics = source.ExplicitContentLyrics;
        song.Composer = source.Composer;
        song.Label = source.Label;
        song.Copyright = source.Copyright;
        song.Contributors = source.Contributors.ToList();
        song.Bpm = source.Bpm;
        song.SpotifyId = source.SpotifyId;
        song.Size = source.Size;
        song.Container = source.Container;
        song.Codec = source.Codec;
        song.Bitrate = source.Bitrate;
        song.SampleRate = source.SampleRate;
        song.BitDepth = source.BitDepth;
        song.Channels = source.Channels;
    }

    private const int UploadPriority = 5;

    private static int DisplayProviderPriority(string? provider) => NormalizeProvider(provider) switch
    {
        ProviderIds.AppleMusicKit => 0,
        "deezer" => 1,
        "qobuz" => 2,
        "tidal" or "spotiflac-tidal-web" => 3,
        "soundcloud" or "spotiflac-soundcloud" or "youtube" or "spotiflac-youtube" => UploadPriority,
        _ => 4
    };

    private static void NormalizeDisplaySource(Song song)
    {
        var provider = NormalizeProvider(song.ExternalProvider);
        song.ExternalProvider = PublicProviderId(new(provider, ProviderResourceKind.Track, song.ExternalId!));
        if (song.CanonicalRecordingId == null && song.Id == $"ext-{provider}-song-{song.ExternalId}")
            song.Id = ProtocolItemId(new(provider, ProviderResourceKind.Track, song.ExternalId!));
        string? NormalizeResource(string? id)
        {
            if (id == null) return null;
            var parsed = LocalLibraryService.ParseExternalResource(id);
            if (!parsed.isExternal) return id;
            return ProtocolItemId(new(NormalizeProvider(parsed.provider), parsed.type == "album"
                ? ProviderResourceKind.Album : ProviderResourceKind.Artist, parsed.externalId!));
        }
        song.AlbumId = NormalizeResource(song.AlbumId);
        song.ArtistId = NormalizeResource(song.ArtistId);
        song.ArtistIds = song.ArtistIds.Select(id => NormalizeResource(id) ?? string.Empty).ToList();
    }

    public async Task RememberTrackAsync(ProtocolExecutionContext protocol, string itemId)
    {
        if (identities == null) return;
        var parsed = LocalLibraryService.ParseExternalResource(itemId);
        if (!parsed.isExternal || parsed.type != "song") return;
        try
        {
            var provider = registry.ResolveProviderId(NormalizeProvider(parsed.provider!));
            var track = new ProviderExternalResourceId(provider, ProviderResourceKind.Track, parsed.externalId!);
            var routed = await PlanExactAsync<IProviderMetadataCapability>(protocol, provider,
                ProviderCapabilityKind.Metadata, "remember-track", track);
            if (routed.Candidate is { } candidate)
                await RememberPlayedTrackAsync(candidate.Context, candidate.TrackId ?? track, itemId);
        }
        catch (Exception error)
        {
            logger?.LogWarning("Could not retain the track identity ({ErrorType})", error.GetType().Name);
        }
    }

    public async Task<bool> NameSongAsync(ProtocolExecutionContext protocol, string itemId)
    {
        var (external, provider, kind, externalId) = LocalLibraryService.ParseExternalResource(itemId);
        if (!external || kind != "song" || protocol.Actor == null) return false;
        var source = registry.ResolveProviderId(NormalizeProvider(provider!));
        if (source == "allstarr" || (await ResolveEffectivePolicyAsync(protocol))?.IsEnabled(source) == false) return false;
        return await RememberFailedSourceAsync(protocol, new(source, ProviderResourceKind.Track, externalId!), protocol.CancellationToken);
    }

    // A mix lists up to fifty songs at once, and remembering one can read its page at its service. A few at a time leave
    // the services to the songs being played.
    private readonly SemaphoreSlim _listedSlots = new(4);
    private const byte ListedTrack = 2;
    // Two mixes in a row list much the same songs. Each is remembered once: two at the same moment would store the same
    // new version of it.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _listedTracks = new(StringComparer.Ordinal);
    private static readonly TimeSpan ListedAgainAfter = TimeSpan.FromHours(1);

    public void RememberListedTrack(ProtocolExecutionContext protocol, string itemId) =>
        RememberBehindTheAnswer(protocol, itemId, TimeSpan.FromSeconds(30), detached => RememberTrackAsync(detached, itemId));

    private void RememberBehindTheAnswer(ProtocolExecutionContext protocol, string listed, TimeSpan time, Func<ProtocolExecutionContext, Task> remember)
    {
        var key = CacheKeyBuilder.BuildListedTrackKey(protocol.Actor?.EffectiveUserId, listed);
        if (identities == null || !_listedTracks.TryAdd(key, 0)) return;
        Task running;
        // Nothing of the request travels with it: the list has been answered long before the last song is remembered.
        using (ExecutionContext.SuppressFlow())
            running = Task.Run(async () =>
            {
                await _listedSlots.WaitAsync();
                try
                {
                    if (applicationCache?.IsEnabled == true && await applicationCache.ExistsAsync(key)) return;
                    using var timeout = new CancellationTokenSource(time, clock);
                    await remember(Detached(protocol, time, timeout.Token));
                    if (applicationCache?.IsEnabled == true) await applicationCache.SetStringAsync(key, "1", ListedAgainAfter);
                }
                finally
                {
                    _listedTracks.TryRemove(key, out _);
                    _listedSlots.Release();
                }
            });
        _remembering.TryAdd(running, ListedTrack);
        _ = running.ContinueWith(done => _remembering.TryRemove(done, out _), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    // The same listener and settings, with a time limit of its own in place of the request's.
    private ProtocolExecutionContext Detached(ProtocolExecutionContext protocol, TimeSpan time, CancellationToken cancellationToken) =>
        protocol.Detached(clock.GetUtcNow() + time, cancellationToken);

    // A service that is only used when somebody picks its song, such as ArtistGrid, names a recording with that song. Asked
    // for by the recording, the song is still that pick: the other services don't have it, and looking for its name there
    // finds the released version. One the household set to be used only by hand names recordings the others have too.
    // So the others are asked first, and that service, named with byHouseholdRule, only once none of them has the song.
    private async Task<ProviderExternalResourceId?> PickedSongAsync(ProtocolExecutionContext protocol, string providerId,
        string recording, EffectiveProviderPolicySnapshot? policy, bool byHouseholdRule = false)
    {
        if (providerId != "allstarr" || identities == null ||
            !byHouseholdRule && registry.Providers.All(provider => provider.DefaultUseMode != ProviderUseMode.ManualOnly))
            return null;
        var known = await identities.ResolveRecordingAsync(protocol.Actor ?? new ProviderActorContext(ProviderActorKind.PublicRead, null),
            $"ext-allstarr-song-{recording}", protocol.CancellationToken);
        if (LocalLibraryService.ParseExternalResource(known?.PublicId ?? "") is not { type: "song", provider: { } named, externalId: { } song })
            return null;
        named = NormalizeProvider(named);
        return registry.TryGet(named, out var source) &&
            (byHouseholdRule ? !RecordingOnlySongs.IsRecordingOnly(registry, named) : source!.DefaultUseMode == ProviderUseMode.ManualOnly) &&
            !IsAutomaticProvider(named, policy) && policy?.IsEnabled(named) != false ? new(named, ProviderResourceKind.Track, song) : null;
    }

    // A song from a service that can't play it plays and is added as its recording. One only shown so far, on an artist
    // page or in search, has no recording yet, so its own service is read once to name one by its ISRC.
    public async Task<CanonicalRecordingIdentity?> ResolveRecordingOnlySongAsync(ProtocolExecutionContext protocol, string providerId,
        string externalId)
    {
        providerId = NormalizeProvider(providerId);
        if (identities == null || !RecordingOnlySongs.IsRecordingOnly(registry, providerId)) return null;
        var actor = protocol.RequireActor();
        var publicId = $"ext-{providerId}-song-{externalId}";
        var known = await identities.ResolveRecordingAsync(actor, publicId, protocol.CancellationToken);
        // One named from its listing alone, while its service was away, has no ISRC, and some sources find a song by
        // nothing else. Its page is read once the service answers again.
        if (protocol.IsReadOnly || known != null && (known.Isrc != null || _songPagesRead.ContainsKey(publicId))) return known;
        var track = new ProviderExternalResourceId(providerId, ProviderResourceKind.Track, externalId);
        Song? song;
        bool fromPage;
        try
        {
            var reading = ReadExactSongAsync(protocol, providerId, externalId);
            (song, fromPage) = await (known == null ? reading : WithinAsync(reading, KnownSongPageWait, protocol.CancellationToken));
        }
        catch (Exception error) when (error is not UnauthorizedAccessException && !protocol.CancellationToken.IsCancellationRequested)
        {
            // Its service is paused or failing: what was shown of the song still names it. Only a song nothing names is
            // answered with the service's own failure.
            if ((known ?? await ShownAsync()) is { } shown) return shown;
            throw;
        }
        if (song == null) return known ?? await ShownAsync();
        if (_songPagesRead.Count >= 10_000) _songPagesRead.Clear();
        if (fromPage) _songPagesRead[publicId] = true;
        var routed = await PlanExactAsync<IProviderMetadataCapability>(protocol, providerId,
            ProviderCapabilityKind.Metadata, "remember-track", track);
        if (routed.Candidate is not { } candidate) return known;
        try
        {
            await identities.RememberSourceAsync(candidate.Context, track, publicId,
                candidate.Context.Account != null && !IsPublicMetadataProvider(providerId)
                    ? ProviderIdentityScope.Account : ProviderIdentityScope.Catalog, song.Isrc, protocol.CancellationToken);
            await identities.RememberPlaybackMetadataAsync(candidate.Context, track, song, protocol.CancellationToken);
        }
        catch (RecordingMergeConflictException) { }
        return await identities.ResolveRecordingAsync(actor, publicId, protocol.CancellationToken);

        async Task<CanonicalRecordingIdentity?> ShownAsync() =>
            await RememberFailedSourceAsync(protocol, track, protocol.CancellationToken, askSource: false)
                ? await identities.ResolveRecordingAsync(actor, publicId, protocol.CancellationToken) : null;
    }

    // Songs whose own page has been read since the start: one without an ISRC there isn't read again for it.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _songPagesRead = new(StringComparer.Ordinal);

    // How long a song that already has a name waits for its own page, which only adds to it.
    private static readonly TimeSpan KnownSongPageWait = TimeSpan.FromSeconds(3);

    private async Task<T> WithinAsync<T>(Task<T> reading, TimeSpan wait, CancellationToken cancellationToken)
    {
        return await FailQuietly(reading).WaitAsync(wait, clock, cancellationToken);
    }

    // What a started song is remembered by: its recording, its source and the metadata it was played with. None of it
    // changes the audio, so it runs beside the audio instead of in front of it: on every start, cached or not, it was
    // a transaction, a library check and several reads before the first byte.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Task, byte> _remembering = new();

    /// <summary>Completes once every started song has been remembered.</summary>
    internal Task WhenPlayedTracksRememberedAsync() => Task.WhenAll(_remembering.Keys);

    // Two streams of one song, such as an app's read-ahead beside its playback, remember it one after the other: the
    // second then finds what the first stored instead of storing the same new version of it at the same moment.
    private readonly Dictionary<string, Task> _rememberingTracks = new(StringComparer.Ordinal);

    private void RememberPlayedTrackBesideTheAudio(ProviderExecutionContext execution, ProviderExternalResourceId track,
        string requestedItemId)
    {
        if (identities == null) return;
        var key = $"{execution.Actor.EffectiveUserId:N}:{execution.Account?.AccountId:N}:{track.ProviderId}:{track.Value}";
        Task running;
        lock (_rememberingTracks)
        {
            var previous = _rememberingTracks.GetValueOrDefault(key) ?? Task.CompletedTask;
            // Nothing of the request travels with it: its timings and caller have moved on by the time it ends.
            using (ExecutionContext.SuppressFlow())
                running = Task.Run(async () =>
                {
                    await previous.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    // Its own deadline: the listener's request can end, or be skipped, long before this is done.
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30), clock);
                    await RememberPlayedTrackAsync(Until(execution, clock.GetUtcNow().AddSeconds(30), timeout.Token), track, requestedItemId);
                });
            _rememberingTracks[key] = running;
        }
        _remembering.TryAdd(running, 0);
        _ = running.ContinueWith(done =>
        {
            _remembering.TryRemove(done, out _);
            lock (_rememberingTracks)
                if (_rememberingTracks.TryGetValue(key, out var latest) && latest == done) _rememberingTracks.Remove(key);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task RememberPlayedTrackAsync(ProviderExecutionContext context,
        ProviderExternalResourceId track, string requestedItemId)
    {
        if (identities == null) return;
        try
        {
            var retained = await ReadPlaybackMetadataAsync(context, track);
            if (retained != null && (retained.IsLocal || NormalizeProvider(retained.ExternalProvider) != track.ProviderId ||
                    retained.ExternalId != track.Value)) retained = null;
            retained = await ReadPlayingSongDetailAsync(context, track) ?? retained;
            var scope = context.Account != null && !IsPublicMetadataProvider(context.ProviderId)
                ? ProviderIdentityScope.Account : ProviderIdentityScope.Catalog;
            // The song's ISRC joins it to the recording that already carries it. Without it every service copy of one
            // song played started a recording of its own.
            var isrc = NormalizeIsrc(retained?.Isrc);
            try { await identities.RememberSourceAsync(context, track, requestedItemId, scope, isrc, context.CancellationToken); }
            catch (Exception error) when (isrc != null && error is RecordingMergeConflictException or ArgumentException)
            {
                // A copy whose ISRC disagrees with its recording's, or isn't a valid one, is still remembered as before.
                await identities.RememberSourceAsync(context, track, requestedItemId, scope,
                    cancellationToken: context.CancellationToken);
            }
            if (retained != null)
                await identities.RememberPlaybackMetadataAsync(context, track, retained, context.CancellationToken);
        }
        catch (Exception error)
        {
            // Recording bookkeeping cannot turn an already opened audio response into a failure.
            logger?.LogWarning("Could not retain the playback identity ({ErrorType})", error.GetType().Name);
        }
    }

    // A song first seen in a search result is known only by what the result carried: no track number, often no year or
    // ISRC. Its own page is read once, beside the audio, so the next read of the playing song shows them and its ISRC
    // can join it to the recording that already carries it. Null when the page is already known or can't be read.
    private async Task<Song?> ReadPlayingSongDetailAsync(ProviderExecutionContext context, ProviderExternalResourceId track)
    {
        // The start and the bookkeeping beside the audio both want the page; whoever comes second waits for the first.
        var key = (context.Actor.EffectiveUserId, track.ProviderId, context.Account?.AccountId, track.Value);
        var reading = _playingDetails.GetOrAdd(key, _ => new(() => FetchPlayingSongDetailAsync(context, track)));
        _ = reading.Value.ContinueWith(_ => _playingDetails.TryRemove(new(key, reading)), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try { return await reading.Value.WaitAsync(context.CancellationToken); }
        catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
        {
            // The request that was reading it ended first.
            return await FetchPlayingSongDetailAsync(context, track);
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid? User, string Provider, Guid? Account, string Track), Lazy<Task<Song?>>> _playingDetails = new();

    private async Task<Song?> FetchPlayingSongDetailAsync(ProviderExecutionContext context, ProviderExternalResourceId track)
    {
        if (applicationCache?.IsEnabled != true ||
            !registry.TryGetCapability<IProviderMetadataCapability>(track.ProviderId, ProviderCapabilityKind.Metadata, out var metadata) ||
            metadata == null ||
            await ReadCachedMetadataAsync<Song>(context.Actor, track.ProviderId, ProviderResourceKind.Track, track.Value, true, context.Account) != null)
            return null;
        try
        {
            var outcome = await metadata.GetTrackAsync(context, new(track));
            if (!outcome.IsSuccess) return null;
            var song = Map(outcome.RequireValue());
            if (song.IsLocal || NormalizeProvider(song.ExternalProvider) != track.ProviderId || song.ExternalId != track.Value) return null;
            await CacheSongsAsync(context, [song], detail: true);
            return song;
        }
        catch (Exception error) when (!context.CancellationToken.IsCancellationRequested && error is not OutOfMemoryException)
        {
            logger?.LogDebug("Could not read the playing song's details ({ErrorType})", error.GetType().Name);
            return null;
        }
    }

    private async Task<Song?> GetKnownSongAsync(ProtocolExecutionContext protocol, string providerId, string externalId)
    {
        if (identities == null) return null;
        var policy = await ResolveEffectivePolicyAsync(protocol);
        if (providerId != "allstarr" && !IsAutomaticProvider(providerId, policy)) return null;
        var actor = protocol.Actor ?? new ProviderActorContext(ProviderActorKind.PublicRead, null);
        var recording = await identities.ResolveRecordingAsync(actor, $"ext-{providerId}-song-{externalId}",
            protocol.CancellationToken);
        if (recording == null) return null;
        var plan = await router.PlanAsync<IProviderMetadataCapability>(Request(protocol, actor,
            ProviderCapabilityKind.Metadata, "protocol-recording-metadata",
            ResolveProviderOrder(ProviderCapabilityKind.Metadata, policy),
            new ProviderExternalResourceId("allstarr", ProviderResourceKind.Track, recording.Id.ToString("D"))));
        var sources = (await identities.GetStoredSongsAsync(actor, recording.PublicId, protocol.CancellationToken)) ?? [];
        var displayOrder = plan.Candidates.Where(item => item.TrackId != null).Select(candidate =>
            sources.FirstOrDefault(song => NormalizeProvider(song.ExternalProvider) == candidate.Provider.Id &&
                song.ExternalId == candidate.TrackId!.Value) ?? new Song
                {
                    Id = recording.PublicId,
                    ExternalProvider = candidate.Provider.Id,
                    ExternalId = candidate.TrackId!.Value
                }).ToList();
        var candidates = new List<allstarr.Providers.Contracts.ProviderRouteCandidate<IProviderMetadataCapability>>();
        while (displayOrder.Count > 0)
        {
            var chosen = ChooseDisplaySource(protocol, displayOrder, ResolveProviderOrder(ProviderCapabilityKind.Metadata, policy));
            candidates.Add(plan.Candidates.First(item => item.TrackId?.Value == chosen.ExternalId &&
                item.Provider.Id == NormalizeProvider(chosen.ExternalProvider)));
            displayOrder.Remove(chosen);
        }
        foreach (var candidate in candidates)
        {
            if (candidate.TrackId == null) continue;
            var song = await ReadCachedSongAsync(candidate.Context.Actor, candidate.Provider.Id, candidate.TrackId.Value,
                candidate.Context.Account);
            if (song == null)
            {
                var outcome = await candidate.Implementation.GetTrackAsync(candidate.Context, new(candidate.TrackId));
                if (!outcome.IsSuccess)
                {
                    if (outcome.Error!.Kind == ProviderErrorKind.NotFound) continue;
                    ThrowRouteFailure(outcome.Error);
                }
                song = await EnrichRelationshipsAsync(candidate, outcome.RequireValue());
            }
            song.Id = recording.PublicId;
            song.CanonicalRecordingId = recording.Id;
            await CacheSongsAsync(candidate.Context, [song], true);
            return policy?.Includes(song) == false ? null : song;
        }
        return null;
    }

    private async Task ApplyKnownPublicIdsAsync(ProviderExecutionContext context, IReadOnlyList<Song> songs,
        ProtocolExecutionContext? protocol = null, EffectiveProviderPolicySnapshot? policy = null)
    {
        if (MediaFacts is { } store) await store.ApplyStoredMediaFactsAsync(context.Actor, songs, context.CancellationToken);
        await CacheSongsAsync(context, songs);
        if (identities == null || songs.Count == 0) return;
        if (policy == null && protocol != null)
            policy = await ResolveEffectivePolicyAsync(protocol);
        if (policy == null && effectivePolicies != null)
            policy = context.Actor.EffectiveUserId is { } userId
                ? await effectivePolicies.ResolveForUserAsync(userId, context.CancellationToken)
                : await effectivePolicies.ResolveAsync(context.CancellationToken);
        if (!IsAutomaticProvider(context.ProviderId, policy)) return;
        await UseKnownPublicIdsAsync(context, songs, protocol);
    }

    private async Task NameAlbumSongsAsync(IReadOnlyList<Album> albums, Func<List<Song>, Task> name)
    {
        var songs = albums.SelectMany(album => album.Songs).ToList();
        await KeepAlbumPlacesAsync(songs, name);
        await RememberShownCoversAsync(songs, albums);
    }

    // Album songs take on their recordings' ids and keep their place on the album. The source a recording is shown from often
    // knows it from the single, which numbers it 1 and names the single as its album.
    private static async Task KeepAlbumPlacesAsync(List<Song> songs, Func<List<Song>, Task> name)
    {
        var places = songs.Select(song => (Song: song, song.Track, song.DiscNumber, song.TotalTracks,
            song.TotalDiscs, song.Album, song.AlbumId, song.AlbumArtist, song.AlbumArtists, song.CoverArtUrl, song.CoverArtUrlLarge)).ToArray();
        await name(songs);
        foreach (var place in places)
        {
            var song = place.Song;
            song.Track = place.Track;
            song.DiscNumber = place.DiscNumber;
            song.TotalTracks = place.TotalTracks;
            song.TotalDiscs = place.TotalDiscs;
            if (!string.IsNullOrWhiteSpace(place.Album)) song.Album = place.Album;
            if (!string.IsNullOrWhiteSpace(place.AlbumId)) song.AlbumId = place.AlbumId;
            if (!string.IsNullOrWhiteSpace(place.AlbumArtist)) (song.AlbumArtist, song.AlbumArtists) = (place.AlbumArtist, place.AlbumArtists);
            if (!string.IsNullOrWhiteSpace(place.CoverArtUrl)) (song.CoverArtUrl, song.CoverArtUrlLarge) = (place.CoverArtUrl, place.CoverArtUrlLarge);
        }
    }

    // Songs already known as a recording go by that recording's id, wherever their album or list was read from.
    private async Task UseKnownPublicIdsAsync(ProviderExecutionContext context, IReadOnlyList<Song> songs, ProtocolExecutionContext? protocol)
    {
        if (identities == null || songs.Count == 0) return;
        var lookups = songs.Select(song => new TrackIdentityLookup(context,
            new ProviderExternalResourceId(context.ProviderId, ProviderResourceKind.Track, song.ExternalId!))).ToArray();
        var resolved = await identities.ResolveManyAsync(lookups, context.CancellationToken);
        using var displays = new SemaphoreSlim(4);
        await Task.WhenAll(Enumerable.Range(0, songs.Count).Select(async index =>
        {
            var identity = resolved[index];
            if (identity?.Verification == ProviderIdentityVerification.Verified &&
                identity.VerificationMethod is not ("automatic-suggestion" or
                    ManualTrackAuthorityPolicy.ReleasedProviderVerificationMethod or
                    ManualTrackAuthorityPolicy.ReplacedProviderVerificationMethod) &&
                !string.IsNullOrWhiteSpace(identity.PublicId))
            {
                songs[index].Id = identity.PublicId;
                songs[index].CanonicalRecordingId = identity.CanonicalRecordingId;
                if (protocol == null) return;
                await displays.WaitAsync(context.CancellationToken);
                try
                {
                    if (await GetStoredSongAsync(protocol, context.ProviderId, songs[index].ExternalId!) is { } display)
                        ApplyDisplaySource(songs[index], display);
                }
                finally { displays.Release(); }
            }
        }));
    }
}
