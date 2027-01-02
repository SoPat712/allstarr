using allstarr.Core.Artwork;
using allstarr.Core.Caching;
using System.Collections.Concurrent;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Storage;
using allstarr.Core.Settings;
using allstarr.Models.Domain;
using allstarr.Services.Local;

namespace allstarr.Core.Protocols;

public sealed partial class ProtocolProviderGateway
{
    private static readonly JsonSerializerOptions MetadataJson = new()
    {
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver
        {
            Modifiers =
            {
                info =>
                {
                    if (info.Type != typeof(Song)) return;
                    info.Properties.Remove(info.Properties.First(property => property.Name == nameof(Song.PreciseDuration)));
                    var duration = info.CreateJsonPropertyInfo(typeof(TimeSpan?), nameof(Song.PreciseDuration));
                    duration.Get = value => ((Song)value).PreciseDuration;
                    duration.Set = (value, duration) => ((Song)value).PreciseDuration = (TimeSpan?)duration;
                    info.Properties.Add(duration);
                }
            }
        }
    };
    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> metadataWork = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> foregroundMetadata = new(StringComparer.Ordinal);
    private static readonly TimeSpan MetadataFreshFor = TimeSpan.FromHours(24);
    private static readonly TimeSpan PartialAlbumFreshFor = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MetadataRetention = TimeSpan.FromDays(7);
    private static readonly TimeSpan SongPageWait = TimeSpan.FromSeconds(3);

    private async Task<T?> FullMetadataAsync<T>(ProviderExecutionContext source, ProviderResourceKind kind,
        string externalId, Func<ProviderExecutionContext, Task<T?>> fetch, bool prefetch = false) where T : class
    {
        var key = MetadataCacheKey(source.Actor, source.ProviderId, kind, externalId, true, source.Account);
        var cached = await ReadCachedMetadataAsync<T>(source.Actor, source.ProviderId, kind, externalId, true, source.Account);
        var stamp = applicationCache?.IsEnabled == true ? await applicationCache.GetStringAsync(key + ":fetched") : null;
        // An album whose service cut its song list short is asked for again soon, not kept that way for a day.
        var freshFor = cached is Album album && Music.ServiceAlbumReads.IsPartial(album) ? PartialAlbumFreshFor : MetadataFreshFor;
        if (cached != null && DateTimeOffset.TryParse(stamp, out var at) && clock.GetUtcNow() - at < freshFor)
            return cached;
        var work = metadataWork.GetOrAdd(key, _ => new(() => Task.Run(FetchAsync)));
        if (cached != null)
        {
            _ = work.Value;
            return cached;
        }
        if (!prefetch) foregroundMetadata.AddOrUpdate(source.ProviderId, 1, (_, count) => count + 1);
        try
        {
            var payload = await work.Value.WaitAsync(source.CancellationToken);
            return payload == null ? null : JsonSerializer.Deserialize<T>(payload, MetadataJson);
        }
        finally
        {
            if (!prefetch) foregroundMetadata.AddOrUpdate(source.ProviderId, 0, (_, count) => count - 1);
        }

        async Task<string?> FetchAsync()
        {
            try
            {
                if (cached == null && await ReadCachedMetadataAsync<T>(source.Actor, source.ProviderId, kind, externalId, true, source.Account) is { } ready &&
                    DateTimeOffset.TryParse(await applicationCache!.GetStringAsync(key + ":fetched"), out var refreshed) && clock.GetUtcNow() - refreshed < MetadataFreshFor)
                    return JsonSerializer.Serialize(ready, MetadataJson);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30), clock);
                var execution = new ProviderExecutionContext(source.Actor, source.ProviderId, source.Account, source.Policy,
                    source.OperationId, source.CorrelationId, clock.GetUtcNow().AddSeconds(30), timeout.Token)
                { IsReadOnly = source.IsReadOnly };
                var value = await fetch(execution).WaitAsync(timeout.Token);
                if (value == null) return null;
                // A song list the service cut short this time never replaces the whole one: that stays for as long as it
                // was stored for, and the service is asked again soon.
                if (value is Album read && Music.ServiceAlbumReads.IsPartial(read) &&
                    await ReadCachedMetadataAsync<Album>(source.Actor, source.ProviderId, kind, externalId, true, source.Account) is { Songs.Count: > 0 } whole &&
                    !Music.ServiceAlbumReads.IsPartial(whole))
                {
                    await applicationCache!.SetStringAsync(key + ":fetched",
                        (clock.GetUtcNow() - MetadataFreshFor + PartialAlbumFreshFor).ToString("O"), MetadataRetention);
                    return JsonSerializer.Serialize(whole, MetadataJson);
                }
                await CacheMetadataAsync(execution, kind, externalId, value);
                await CacheMetadataAsync(execution, kind, externalId, value, true);
                return JsonSerializer.Serialize(value, MetadataJson);
            }
            catch (Exception error) when (cached != null)
            {
                logger?.LogDebug("Metadata refresh was unavailable ({ErrorType})", error.GetType().Name);
                return null;
            }
            finally { metadataWork.TryRemove(key, out _); }
        }
    }

    private ProtocolExecutionContext BackgroundMetadataContext(ProtocolExecutionContext protocol) =>
        new(protocol.Protocol, protocol.BackendInstanceId, protocol.VerifiedBackendPrincipalId, protocol.Principal,
            protocol.CorrelationId, clock.GetUtcNow().AddSeconds(30), CancellationToken.None, protocol.Client)
        { Policy = protocol.Policy, IsReadOnly = protocol.IsReadOnly };

    private async Task RefreshSongDetailAsync(ProtocolExecutionContext protocol, string provider, string externalId)
    {
        if (applicationCache?.IsEnabled != true || provider == "allstarr") return;
        var actor = protocol.Actor ?? new ProviderActorContext(ProviderActorKind.PublicRead, null);
        var accountPayload = await applicationCache.GetStringAsync(MetadataAccountKey(actor, provider, ProviderResourceKind.Track, externalId, true));
        var account = accountPayload == null ? null : JsonSerializer.Deserialize<MetadataAccount>(accountPayload);
        var key = MetadataCacheKey(actor, provider, ProviderResourceKind.Track, externalId, true);
        if (account != null)
            key = CacheKeyBuilder.BuildProtocolMetadataKey(provider,
                JsonSerializer.Serialize(new { Actor = actor, AccountId = (Guid?)account.Id, AccountRevision = (long?)account.Revision }), "Track:detail", externalId);
        var stamp = await applicationCache.GetStringAsync(key + ":fetched");
        if (!DateTimeOffset.TryParse(stamp, out var at) || clock.GetUtcNow() - at < MetadataFreshFor) return;
        _ = ReadSongDetailAsync(protocol, provider, externalId);
    }

    /// <summary>
    /// A song for a page about it. A search keeps only what it listed (no date, genre or place on the album), so a song
    /// nobody has opened yet is read from its service first, unless that takes too long.
    /// </summary>
    public async Task<Song?> GetSongPageAsync(ProtocolExecutionContext protocol, string providerId, string externalId)
    {
        var song = await GetSongAsync(protocol, providerId, externalId);
        if (song is not { IsLocal: false, ExternalId: { Length: > 0 } sourceId } || applicationCache?.IsEnabled != true) return song;
        var source = NormalizeProvider(song.ExternalProvider);
        if (source is "" or "allstarr") return song;
        var actor = protocol.Actor ?? new ProviderActorContext(ProviderActorKind.PublicRead, null);
        var page = await ReadCachedMetadataAsync<Song>(actor, source, ProviderResourceKind.Track, sourceId, true) ??
            await ReadAccountMetadataAsync<Song>(protocol, actor, source, ProviderResourceKind.Track, sourceId, true);
        if (page == null)
        {
            try
            {
                page = await ReadSongDetailAsync(protocol, source, sourceId)
                    .WaitAsync(SongPageWait, clock, protocol.CancellationToken);
            }
            catch (TimeoutException) { }
        }
        if (page == null || string.IsNullOrWhiteSpace(page.AlbumId) && !string.IsNullOrWhiteSpace(song.AlbumId)) return song;
        // What is known about the file came from playing it, not from the service's page.
        page.Size ??= song.Size;
        page.Container ??= song.Container;
        page.Codec ??= song.Codec;
        page.Bitrate ??= song.Bitrate;
        page.SampleRate ??= song.SampleRate;
        page.BitDepth ??= song.BitDepth;
        page.Channels ??= song.Channels;
        ApplyDisplaySource(song, page);
        NormalizeDisplaySource(song);
        return await ShownAsync(song, NormalizeProvider(providerId), externalId);
    }

    // Reads a song's own page from its service, on a time limit of its own, and keeps it.
    private Task<Song?> ReadSongDetailAsync(ProtocolExecutionContext protocol, string provider, string externalId) => Task.Run(async () =>
    {
        try
        {
            var background = BackgroundMetadataContext(protocol);
            var routed = await PlanExactAsync<IProviderMetadataCapability>(background, provider, ProviderCapabilityKind.Metadata, "protocol-metadata-get-track");
            if (routed.Candidate is not { } candidate) return null;
            return await FullMetadataAsync<Song>(candidate.Context, ProviderResourceKind.Track, externalId, async execution =>
            {
                var outcome = await candidate.Implementation.GetTrackAsync(execution, new(new(provider, ProviderResourceKind.Track, externalId)));
                return outcome.IsSuccess ? await EnrichRelationshipsAsync(candidate with { Context = execution }, outcome.RequireValue()) : null;
            });
        }
        catch (Exception error)
        {
            logger?.LogDebug("Song refresh was unavailable ({ErrorType})", error.GetType().Name);
            return null;
        }
    });

    internal async Task<ProtocolCachedSongFacts?> ReadCachedSongFactsAsync(ProviderActorContext actor, string providerId,
        string externalId, ProviderAccountContext? account = null)
    {
        var provider = NormalizeProvider(providerId);
        if (actor.Kind is not (ProviderActorKind.User or ProviderActorKind.Administrator) ||
            actor.EffectiveUserId == null || actor.BackendPrincipal == null || account != null &&
            (!account.Enabled || NormalizeProvider(account.ProviderId) != provider ||
             account.Scope == ProviderAccountScope.Personal && account.OwnerUserId != actor.EffectiveUserId)) return null;
        var song = await ReadCachedSongAsync(actor, provider, externalId, account);
        if (song == null || song.IsLocal || NormalizeProvider(song.ExternalProvider) != provider || song.ExternalId != externalId) return null;
        return new(song.Title, song.Artist, song.Album,
            song.Duration is > 0 and <= 604800 ? song.Duration.Value * 1000L : null, song.CanonicalRecordingId);
    }

    public async Task<string?> GetStoredSongArtworkAsync(ProtocolExecutionContext protocol, string providerId, string externalId)
    {
        providerId = NormalizeProvider(providerId);
        var policy = await ResolveEffectivePolicyAsync(protocol);
        if ((providerId == "allstarr" || policy?.IsEnabled(providerId) != false) &&
            await shownCovers.ReadSharedAsync(providerId, externalId) is { } shared) return shared;
        if (providerId == "allstarr")
            return applicationCache == null || !Guid.TryParse(externalId, out var recording) ? null :
                await applicationCache.GetStringAsync(SongArtworkKey(protocol, policy, recording.ToString("D")));
        if (policy?.IsEnabled(providerId) == false) return null;
        var actor = protocol.Actor ?? new ProviderActorContext(ProviderActorKind.PublicRead, null);
        var song = await ReadCachedSongAsync(actor, providerId, externalId) ??
            await ReadAccountMetadataAsync<Song>(protocol, actor, providerId, ProviderResourceKind.Track, externalId, true) ??
            await ReadAccountMetadataAsync<Song>(protocol, actor, providerId, ProviderResourceKind.Track, externalId, false);
        if (song == null || policy?.Includes(song) == false ||
            ProviderArtworkFallback.IsFallback(providerId, song.CoverArtUrl, "song")) return null;
        return song.CoverArtUrl;
    }

    /// <summary>The cover a search, an artist page or a read of the album left behind, without asking the service again.</summary>
    public async Task<string?> GetStoredAlbumArtworkAsync(ProtocolExecutionContext protocol, string providerId, string externalId)
    {
        providerId = NormalizeProvider(providerId);
        if ((await ResolveEffectivePolicyAsync(protocol))?.IsEnabled(providerId) == false) return null;
        var actor = protocol.Actor ?? new ProviderActorContext(ProviderActorKind.PublicRead, null);
        foreach (var detail in new[] { false, true })
        {
            var cover = (await ReadCachedMetadataAsync<Album>(actor, providerId, ProviderResourceKind.Album, externalId, detail) ??
                await ReadAccountMetadataAsync<Album>(protocol, actor, providerId, ProviderResourceKind.Album, externalId, detail))?.CoverArtUrl;
            if (!ProviderArtworkFallback.IsFallback(providerId, cover, "album")) return cover;
        }
        return null;
    }

    private static string SongArtworkKey(ProtocolExecutionContext protocol, EffectiveProviderPolicySnapshot? policy, string recordingId) =>
        CacheKeyBuilder.BuildProtocolMetadataKey("allstarr", JsonSerializer.Serialize(new { protocol.Actor, policy }), "song-artwork", recordingId);

    private async Task RememberSongArtworkAsync(ProtocolExecutionContext protocol, EffectiveProviderPolicySnapshot? policy, Song song)
    {
        if (applicationCache?.IsEnabled != true || song.CanonicalRecordingId is not { } recording ||
            string.IsNullOrWhiteSpace(song.CoverArtUrl) || ProviderArtworkFallback.IsFallback(song.ExternalProvider, song.CoverArtUrl, "song")) return;
        try { await applicationCache.SetStringAsync(SongArtworkKey(protocol, policy, recording.ToString("D")), song.CoverArtUrl, TimeSpan.FromMinutes(1)); }
        catch (Exception error) { logger?.LogDebug("Could not retain song artwork ({ErrorType})", error.GetType().Name); }
        await RememberShownCoversAsync([song]);
    }

    private readonly ShownCovers shownCovers = new(applicationCache);

    // Notes the covers of what a listener is shown, under the ids the app will ask for them by. Like Jellyfin's own pictures
    // they load without a sign-in, whichever service they came from: most apps never send one with a picture.
    private async Task RememberShownCoversAsync(IEnumerable<Song> songs, IEnumerable<Album>? albums = null)
    {
        try
        {
            foreach (var album in albums ?? [])
                RememberShownCover(ProviderResourceKind.Album, album.Id, album.ExternalProvider, album.CoverArtUrl);
            foreach (var song in songs)
            {
                if (RememberShownCover(ProviderResourceKind.Track, song.Id, song.ExternalProvider, song.CoverArtUrl) is { } recording)
                    await shownCovers.KeepSongAsync("allstarr", recording, song.CoverArtUrl);
                if (!ProviderArtworkFallback.IsFallback(song.ExternalProvider, song.CoverArtUrl, "song") && song.AlbumId is { } albumId &&
                    LocalLibraryService.ParseExternalResource(albumId) is { isExternal: true, type: "album", provider: { } provider, externalId: { } album })
                    shownCovers.RememberAlbumOf(NormalizeProvider(provider), album, song.CoverArtUrl);
            }
        }
        catch (Exception error) { logger?.LogDebug("Could not retain shown artwork ({ErrorType})", error.GetType().Name); }
    }

    // The recording this id names, whose cover isn't one service's alone.
    private string? RememberShownCover(ProviderResourceKind kind, string itemId, string? source, string? cover)
    {
        if (string.IsNullOrWhiteSpace(cover) || ProviderArtworkFallback.IsFallback(source, cover, kind == ProviderResourceKind.Album ? "album" : "song") ||
            LocalLibraryService.ParseExternalResource(itemId) is not { isExternal: true, provider: { } provider, externalId: { } externalId }) return null;
        if (provider == "allstarr") return kind == ProviderResourceKind.Track ? externalId : null;
        shownCovers.Remember(kind, NormalizeProvider(provider), externalId, cover);
        return null;
    }

    private async Task<Uri?> ShownCoverAsync(ProviderResourceKind kind, string providerId, string externalId, CancellationToken token) =>
        kind is ProviderResourceKind.Track or ProviderResourceKind.Album && (providerId == "allstarr" ||
            (await ResolveEffectivePolicyAsync(PublicMetadataContext(token)))?.IsEnabled(providerId) != false)
            ? await shownCovers.ReadAsync(kind, providerId, externalId) : null;

    // A song goes by the id it was asked for and by the one it has now, and an app may load its cover under either.
    private async Task<Song?> ShownAsync(Song? song, string providerId, string externalId)
    {
        if (song == null) return null;
        // Its details may have just been read from one service, with that service's cover.
        if (await shownCovers.ReadSharedAsync(providerId, externalId) is { } shared && song.CoverArtUrl != shared)
            song.CoverArtUrl = song.CoverArtUrlLarge = shared;
        await RememberShownCoversAsync([song]);
        if (providerId != "allstarr" && !ProviderArtworkFallback.IsFallback(song.ExternalProvider, song.CoverArtUrl, "song"))
            await shownCovers.KeepSongAsync(providerId, externalId, song.CoverArtUrl);
        return song;
    }

    public async Task<Album?> GetStoredAlbumAsync(ProtocolExecutionContext protocol, string providerId, string externalId)
    {
        var album = await ReadStoredMetadataAsync<Album>(protocol, providerId, ProviderResourceKind.Album, externalId);
        // A search or an artist page stores an album's line over the album itself, and that line goes first; the album
        // read in full is kept longer, with its songs.
        if ((album is not { Songs.Count: > 0 } || Music.ServiceAlbumReads.IsPartial(album)) &&
            await ReadStoredMetadataAsync<Album>(protocol, providerId, ProviderResourceKind.Album, externalId, true) is { } full &&
            full.Songs.Count > (album?.Songs.Count ?? 0))
            album = full;
        if (album == null || string.IsNullOrWhiteSpace(album.Id)) return null;
        var policy = await ResolveEffectivePolicyAsync(protocol);
        Music.ServiceAlbumReads.KeepAllowed(album, policy);
        await NameAlbumSongsAsync([album], songs => UseStoredPublicIdsAsync(protocol, NormalizeProvider(providerId), songs, policy));
        return album;
    }

    public async Task UseKnownSongIdsAsync(ProtocolExecutionContext protocol, IReadOnlyList<Song> songs)
    {
        var policy = await ResolveEffectivePolicyAsync(protocol);
        foreach (var service in songs.Where(song => !string.IsNullOrWhiteSpace(song.ExternalProvider)).GroupBy(song => NormalizeProvider(song.ExternalProvider!)))
            await KeepAlbumPlacesAsync(service.ToList(), album => UseStoredPublicIdsAsync(protocol, service.Key, album, policy));
    }

    // Stored songs go by the ids a read from the service gives them, so an app sees the same songs while it is unavailable.
    private async Task UseStoredPublicIdsAsync(ProtocolExecutionContext protocol, string provider, List<Song> songs, EffectiveProviderPolicySnapshot? policy)
    {
        var named = songs.Where(song => !string.IsNullOrWhiteSpace(song.ExternalId)).ToArray();
        if (identities == null || named.Length == 0 || protocol.Actor?.EffectiveUserId == null || !IsAutomaticProvider(provider, policy)) return;
        try
        {
            if (await StoredReadContextAsync(protocol, protocol.Actor, provider) is { } context) await UseKnownPublicIdsAsync(context, named, protocol);
        }
        catch (Exception error) when (!protocol.CancellationToken.IsCancellationRequested)
        {
            logger?.LogDebug("Could not name stored album songs ({ErrorType})", error.GetType().Name);
        }
    }

    public async Task<Artist?> GetStoredArtistAsync(ProtocolExecutionContext protocol, string providerId, string externalId)
    {
        var artist = await ReadStoredMetadataAsync<Artist>(protocol, providerId, ProviderResourceKind.Artist, externalId);
        if (artist != null)
            await ArtistArtworkCache.PrepareSearchAsync(applicationCache, protocol, [], [artist]);
        return string.IsNullOrWhiteSpace(artist?.Id) ? null : artist;
    }

    private async Task<T?> ReadStoredMetadataAsync<T>(ProtocolExecutionContext protocol, string providerId,
        ProviderResourceKind kind, string externalId, bool detail = false) where T : class
    {
        var provider = NormalizeProvider(providerId);
        if ((await ResolveEffectivePolicyAsync(protocol))?.IsEnabled(provider) == false) return null;
        var actor = protocol.Actor ?? new ProviderActorContext(ProviderActorKind.PublicRead, null);
        if (await ReadCachedMetadataAsync<T>(actor, provider, kind, externalId, detail) is { } cached) return cached;
        if (await ReadAccountMetadataAsync<T>(protocol, actor, provider, kind, externalId, detail) is { } accountMetadata) return accountMetadata;
        if (detail) return null;
        var payload = identities == null ? null : await identities.GetStoredMetadataAsync(
            actor, new(provider, kind, externalId), protocol.CancellationToken);
        if (payload == null) return null;
        try { return JsonSerializer.Deserialize<T>(payload, MetadataJson); }
        catch (JsonException) { return null; }
    }

    private async Task CacheResourcesAsync(ProviderExecutionContext context, IReadOnlyList<Album> albums,
        IReadOnlyList<Artist> artists, bool detail = false)
    {
        await RememberShownCoversAsync([], albums);
        foreach (var album in albums.Where(item => !item.IsLocal && !string.IsNullOrWhiteSpace(item.ExternalId)))
        {
            await CacheMetadataAsync(context, ProviderResourceKind.Album, album.ExternalId!, album);
            if (detail) await CacheMetadataAsync(context, ProviderResourceKind.Album, album.ExternalId!, album, true);
        }
        foreach (var artist in artists.Where(item => !item.IsLocal && !string.IsNullOrWhiteSpace(item.ExternalId)))
        {
            await CacheMetadataAsync(context, ProviderResourceKind.Artist, artist.ExternalId!, artist);
            if (detail) await CacheMetadataAsync(context, ProviderResourceKind.Artist, artist.ExternalId!, artist, true);
            if (sharedTags != null && artist.Genres.Count > 0 && context.Actor.EffectiveUserId is { } owner)
            {
                try { await sharedTags.CaptureArtistAsync(owner, artist, context.ProviderId, context.CancellationToken); }
                catch (Exception error) when (error is not OperationCanceledException)
                { logger?.LogDebug("Could not retain artist genres ({ErrorType})", error.GetType().Name); }
            }
        }
    }

    private async Task CacheMetadataAsync<T>(ProviderExecutionContext context, ProviderResourceKind kind,
        string externalId, T value, bool detail = false) where T : class
    {
        if (applicationCache?.IsEnabled != true) return;
        try
        {
            await applicationCache.SetStringAsync(MetadataCacheKey(context.Actor, context.ProviderId, kind, externalId, detail, context.Account),
                JsonSerializer.Serialize(value, MetadataJson), detail ? MetadataRetention : MetadataFreshFor);
            if (detail)
                await applicationCache.SetStringAsync(MetadataCacheKey(context.Actor, context.ProviderId, kind, externalId, true, context.Account) + ":fetched",
                    clock.GetUtcNow().ToString("O"), MetadataRetention);
            if (context.Account is { } account)
                await applicationCache.SetStringAsync(MetadataAccountKey(context.Actor, context.ProviderId, kind, externalId, detail),
                    JsonSerializer.Serialize(new MetadataAccount(account.AccountId, account.Revision)), detail ? MetadataRetention : MetadataFreshFor);
        }
        catch (Exception error)
        {
            logger?.LogDebug("Could not cache resource metadata ({ErrorType})", error.GetType().Name);
        }
    }

    private async Task<T?> ReadAccountMetadataAsync<T>(ProtocolExecutionContext protocol, ProviderActorContext actor,
        string provider, ProviderResourceKind kind, string externalId, bool detail) where T : class
    {
        if (applicationCache?.IsEnabled != true) return null;
        try
        {
            var payload = await applicationCache.GetStringAsync(MetadataAccountKey(actor, provider, kind, externalId, detail));
            var source = payload == null ? null : JsonSerializer.Deserialize<MetadataAccount>(payload);
            if (source == null) return null;
            if ((await StoredReadContextAsync(protocol, actor, provider))?.Account is not { } account || account.AccountId != source.Id ||
                account.Revision != source.Revision) return null;
            return await ReadCachedMetadataAsync<T>(actor, provider, kind, externalId, detail, account);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger?.LogDebug("Could not read account metadata ({ErrorType})", error.GetType().Name);
            return null;
        }
    }

    // What a source gave for a page before it was paused, for as long as that is kept. A source that only fails still has
    // a route and answers from the same store; a paused one has none, so its page went empty until the pause was over.
    // Whether the listener may still see it is decided as for every stored read: by the source, the account and its revision.
    private async Task<T?> ReadWhilePausedAsync<T>(ProtocolExecutionContext protocol, string provider, ProviderResourceKind kind,
        string externalId) where T : class
    {
        if (applicationCache?.IsEnabled != true) return null;
        var actor = protocol.Actor ?? new ProviderActorContext(ProviderActorKind.PublicRead, null);
        return await StoredReadContextAsync(protocol, actor, provider) is { } context
            ? await ReadCachedMetadataAsync<T>(actor, provider, kind, externalId, true, context.Account) : null;
    }

    // Who a stored read is for. Nothing is asked of the source, so this is no route to it and it reads while the source
    // cools down; the source must be on and the account must still be the listener's to use, at its current revision.
    private async Task<ProviderExecutionContext?> StoredReadContextAsync(ProtocolExecutionContext protocol, ProviderActorContext actor, string provider)
    {
        var request = Request(protocol, actor, ProviderCapabilityKind.Metadata, "protocol-metadata-read-stored", [provider], null,
            purpose: ProviderRoutePurpose.ManualSelection);
        if (accounts == null) return (await router.PlanAsync<IProviderMetadataCapability>(request)).Candidates.SingleOrDefault()?.Context;
        if ((await ResolveEffectivePolicyAsync(protocol))?.IsEnabled(provider) == false || !registry.TryGet(provider, out var source) ||
            source!.Capabilities.FirstOrDefault(item => item.Capability == ProviderCapabilityKind.Metadata) is not { } metadata) return null;
        ProviderAccountContext? account = null;
        if (actor.Kind == ProviderActorKind.PublicRead)
        {
            if (metadata.AccountRequirement != ProviderAccountRequirement.None && !metadata.SupportsPublicRead) return null;
        }
        else if (metadata.AccountRequirement != ProviderAccountRequirement.None)
        {
            try
            {
                var resolved = await accounts.ResolveAsync(new ProviderRouteAccountRequest(actor, provider, ProviderCapabilityKind.Metadata, null,
                    metadata.AllowedAccountScopes, request.Policy.AllowSharedAccount), protocol.CancellationToken);
                account = resolved?.Account;
                if (account != null && (!account.Enabled || account.Revision != resolved!.CurrentRevision ||
                                        !metadata.AllowedAccountScopes.Contains(account.Scope))) return null;
            }
            // An account that is only another listener's leaves a source that also reads without one.
            catch (ProviderAccountAudienceDeniedException) { }
            catch (UnauthorizedAccessException) { return null; }
            if (account == null && metadata.AccountRequirement == ProviderAccountRequirement.Required) return null;
        }
        return new(actor, provider, account, request.Policy, request.OperationId, request.CorrelationId, request.Deadline, request.CancellationToken);
    }

    private static string MetadataAccountKey(ProviderActorContext actor, string provider, ProviderResourceKind kind,
        string externalId, bool detail) => MetadataCacheKey(actor, provider, kind, externalId, detail) + ":account";

    private sealed record MetadataAccount(Guid Id, long Revision);

    private async Task<T?> ReadCachedMetadataAsync<T>(ProviderActorContext actor, string provider,
        ProviderResourceKind kind, string externalId, bool detail = false, ProviderAccountContext? account = null) where T : class
    {
        if (applicationCache?.IsEnabled != true) return null;
        try
        {
            var payload = await applicationCache.GetStringAsync(MetadataCacheKey(actor, provider, kind, externalId, detail, account));
            return payload == null ? null : JsonSerializer.Deserialize<T>(payload, MetadataJson);
        }
        catch (Exception error)
        {
            logger?.LogDebug("Could not read cached resource metadata ({ErrorType})", error.GetType().Name);
            return null;
        }
    }

    private async Task<Song?> ReadCachedSongAsync(ProviderActorContext actor, string provider, string externalId,
        ProviderAccountContext? account = null) =>
        await ReadCachedMetadataAsync<Song>(actor, provider, ProviderResourceKind.Track, externalId, true, account) ??
        await ReadCachedMetadataAsync<Song>(actor, provider, ProviderResourceKind.Track, externalId, false, account);

    internal static string MetadataCacheKey(ProviderActorContext actor, string provider,
        ProviderResourceKind kind, string externalId, bool detail = false, ProviderAccountContext? account = null) => CacheKeyBuilder.BuildProtocolMetadataKey(
            NormalizeProvider(provider), JsonSerializer.Serialize(new { Actor = actor, AccountId = account?.AccountId, AccountRevision = account?.Revision }), detail ? $"{kind}:detail" : kind.ToString(), externalId);
}

internal sealed record ProtocolCachedSongFacts(string? Title, string? Artist, string? Album,
    long? DurationMilliseconds, Guid? CanonicalRecordingId);
