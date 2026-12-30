using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Playlists.Sources;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Playlists;

public interface IProviderPlaylistSourceGateway
{
    Task<CollectedPlaylistSourceSnapshot> CollectArtworkSummaryAsync(ProtocolExecutionContext context,
        PlaylistLinkRecord link, CancellationToken cancellationToken) => CollectAsync(context, link, cancellationToken);
    Task<CollectedPlaylistSourceSnapshot> CollectAsync(
        ProtocolExecutionContext context,
        PlaylistLinkRecord link,
        CancellationToken cancellationToken);

    Task<ProviderOutcome<ProviderPlaylistArtwork>> ResolveArtworkAsync(
        ProtocolExecutionContext context,
        PlaylistLinkRecord link,
        ProviderPlaylistArtworkRequest request,
        CancellationToken cancellationToken) => Task.FromResult(
            ProviderOutcome<ProviderPlaylistArtwork>.Failure(
                new ProviderError(ProviderErrorKind.CapabilityUnavailable)));
}

public sealed class ProviderPlaylistSourceGateway(
    IProviderRegistry registry,
    ProviderPlaylistSnapshotCollector collector,
    IDbContextFactory<AllstarrDbContext> contextFactory,
    IPlatformClock clock,
    ITrackIdentityService? identities = null) : IProviderPlaylistSourceGateway
{
    public async Task<CollectedPlaylistSourceSnapshot> CollectArtworkSummaryAsync(ProtocolExecutionContext context,
        PlaylistLinkRecord link, CancellationToken cancellationToken)
    {
        var actor = context.RequireActor();
        PersistenceGuard.RequireLinkContext(context, actor, link);
        var sourceContext = await SourceContextAsync(context, actor, link, "playlist-artwork-summary", cancellationToken)
            ?? throw new PlaylistSourceUnavailableException("source_unavailable");
        var capability = registry.GetRequiredCapability<IProviderPlaylistCapability>(link.SourceProviderId, ProviderCapabilityKind.Playlist);
        var resource = new ProviderExternalResourceId(link.SourceProviderId, ProviderResourceKind.Playlist, link.SourcePlaylistId);
        var outcome = await capability.GetPlaylistTracksAsync(sourceContext, new(resource, new ProviderPageRequest(1)));
        if (!outcome.IsSuccess) throw new PlaylistSourceUnavailableException("source_unavailable", outcome.Error, link.SourceProviderId);
        var summary = outcome.RequireValue().Playlist;
        if (summary.Id != resource) throw new UnauthorizedAccessException("The artwork summary is outside the playlist scope.");
        return new(link.SourceProviderId, link.ProviderAccountId, ProviderPlaylistSnapshotCollector.HashResource(resource),
            summary.SourceRevision, summary.SourceETag, summary.Name, summary.Description,
            ProviderPlaylistSnapshotCollector.StableArtworkReference(summary.Artwork), [])
        { SourceOwnerId = summary.Owner.ProviderUserId };
    }

    public async Task<CollectedPlaylistSourceSnapshot> CollectAsync(
        ProtocolExecutionContext context,
        PlaylistLinkRecord link,
        CancellationToken cancellationToken)
    {
        var actor = context.RequireActor();
        PersistenceGuard.RequireLinkContext(context, actor, link);
        var providerContext = await SourceContextAsync(context, actor, link, "playlist-snapshot", cancellationToken);
        if (providerContext == null)
        {
            if (link.SourceProviderId == "lastfm")
                throw new PlaylistSourceUnavailableException("source_unavailable", ProviderError.LastFmNotConnected(), link.SourceProviderId);
            throw new UnauthorizedAccessException("The selected playlist account is unavailable.");
        }
        var capability = registry.GetRequiredCapability<IProviderPlaylistCapability>(link.SourceProviderId, ProviderCapabilityKind.Playlist);
        var result = await collector.CollectAsync(
            capability, providerContext,
            new ProviderPlaylistSnapshotRequest(new ProviderExternalResourceId(
                link.SourceProviderId, ProviderResourceKind.Playlist, link.SourcePlaylistId)));
        if (!result.IsSuccess || result.Snapshot == null)
            throw new PlaylistSourceUnavailableException("source_unavailable", result.Error, link.SourceProviderId);
        var collected = result.Snapshot with
        {
            SourceKind = await SourceKindAsync(capability, providerContext, link, result.Snapshot.SourceOwnerId)
        };
        if (identities == null) return collected;
        // Remembering each song is bookkeeping with its own time, not the source read's: a playlist of a thousand songs
        // can take longer than the read allows. Songs it doesn't reach stay unresolved for this run, as a playlist
        // file's songs are, and the next sync picks up where this one stopped, since remembered songs are kept.
        var identityDeadline = clock.UtcNow.Add(IdentityBudget);
        var identityContext = new ProviderExecutionContext(
            actor, providerContext.ProviderId, link.ProviderAccountId.HasValue ? providerContext.Account : null,
            providerContext.Policy, link.ProviderAccountId.HasValue ? providerContext.OperationId : "playlist-source-identity",
            providerContext.CorrelationId, identityDeadline, cancellationToken);
        // A playlist's songs are mostly the ones of the last sync, so those are read and linked together. One at a time
        // they took a write lock and a look through the library each, minutes for a thousand songs that hadn't changed.
        var remembered = new Dictionary<ProviderExternalResourceId, Guid?>();
        if (link.SourceProviderId != PlaylistFiles.ProviderId)
        {
            var songs = collected.Entries.Where(entry => entry.TrackId != null).Select(entry => (entry.TrackId!, entry.Isrc)).ToArray();
            var known = await identities.GetRememberedSourcesAsync(identityContext, songs, cancellationToken);
            if (known is { Count: > 0 } && (await identities.LinkLibraryRecordingsAsync(actor, providerContext.CorrelationId,
                    known.Values.ToArray(), cancellationToken)) is { Linked: > 0 })
                known = await identities.GetRememberedSourcesAsync(identityContext, songs, cancellationToken);
            foreach (var (track, recording) in known ?? new Dictionary<ProviderExternalResourceId, Guid>()) remembered[track] = recording;
        }
        var entries = new List<CollectedPlaylistSourceEntry>(collected.Entries.Count);
        foreach (var entry in collected.Entries)
        {
            // A playlist file's songs are words only; they have no song of their own to remember.
            if (entry.TrackId is not { } track || link.SourceProviderId == PlaylistFiles.ProviderId)
            {
                entries.Add(entry);
                continue;
            }
            if (!remembered.TryGetValue(track, out var recordingId))
            {
                if (identityDeadline - clock.UtcNow < IdentityReserve)
                {
                    entries.Add(entry);
                    continue;
                }
                try
                {
                    recordingId = await identities.RememberSourceAsync(identityContext, track,
                        $"ext-{track.ProviderId}-song-{track.Value}",
                        link.ProviderAccountId.HasValue ? ProviderIdentityScope.Account : ProviderIdentityScope.Catalog,
                        entry.Isrc, cancellationToken);
                }
                catch (RecordingMergeConflictException)
                {
                    // Ambiguous identity leaves this entry unresolved, not the entire snapshot.
                    recordingId = null;
                }
                catch (TimeoutException) when (!cancellationToken.IsCancellationRequested)
                {
                    entries.Add(entry);
                    continue;
                }
                remembered.Add(track, recordingId);
            }
            entries.Add(entry with { CanonicalRecordingId = recordingId });
        }
        return collected with { Entries = entries };
    }

    internal static readonly TimeSpan IdentityBudget = TimeSpan.FromMinutes(4);
    internal static readonly TimeSpan IdentityReserve = TimeSpan.FromSeconds(15);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid Account, long Revision), string> SourceUsers = new();

    // Who owns the playlist compared with whose account reads it. The account's user is looked up once per account version;
    // not knowing it never stops a sync, the playlist just stays unclassified until a later one.
    private static async Task<string?> SourceKindAsync(IProviderPlaylistCapability capability, ProviderExecutionContext context,
        PlaylistLinkRecord link, string? ownerId)
    {
        var kind = PlaylistSourceKinds.Classify(link.SourceProviderId, link.SourcePlaylistId, ownerId, null);
        if (kind != null || context.Account is not { } account || string.IsNullOrWhiteSpace(ownerId)) return kind;
        if (!SourceUsers.TryGetValue((account.AccountId, account.Revision), out var user))
        {
            ProviderOutcome<string>? outcome;
            try { outcome = await capability.GetSourceUserAsync(context); }
            catch (Exception exception) when (exception is not OperationCanceledException) { return null; }
            if (outcome is not { IsSuccess: true }) return null;
            user = outcome.RequireValue();
            SourceUsers[(account.AccountId, account.Revision)] = user;
        }
        return PlaylistSourceKinds.Classify(link.SourceProviderId, link.SourcePlaylistId, ownerId, user);
    }

    public async Task<ProviderOutcome<ProviderPlaylistArtwork>> ResolveArtworkAsync(
        ProtocolExecutionContext context, PlaylistLinkRecord link,
        ProviderPlaylistArtworkRequest request, CancellationToken cancellationToken)
    {
        var actor = context.RequireActor();
        PersistenceGuard.RequireLinkContext(context, actor, link);
        ProviderExecutionContext? providerContext;
        try { providerContext = await SourceContextAsync(context, actor, link, "playlist-artwork", cancellationToken); }
        catch (UnauthorizedAccessException) { return ProviderOutcome<ProviderPlaylistArtwork>.Failure(new(ProviderErrorKind.Forbidden)); }
        if (providerContext == null) return ProviderOutcome<ProviderPlaylistArtwork>.Failure(new(ProviderErrorKind.AccountNeedsConfiguration));
        var capability = registry.GetRequiredCapability<IProviderPlaylistCapability>(link.SourceProviderId, ProviderCapabilityKind.Playlist);
        return await capability.ResolveArtworkAsync(providerContext, request);
    }

    private async Task<ProviderExecutionContext?> SourceContextAsync(ProtocolExecutionContext context,
        ProviderActorContext actor, PlaylistLinkRecord link, string operation, CancellationToken cancellationToken)
    {
        ProviderAccountContext? accountContext = null;
        if (link.ProviderAccountId.HasValue)
        {
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            var account = await db.ProviderAccounts.AsNoTracking().SingleOrDefaultAsync(item =>
                item.Id == link.ProviderAccountId && item.ProviderId == link.SourceProviderId && item.Enabled,
                cancellationToken);
            if (account == null) return null;
            if (account.Scope == ProviderAccountScope.Personal &&
                (account.OwnerUserId != link.OwnerUserId || account.OwnerUserId != actor.EffectiveUserId))
                throw new UnauthorizedAccessException("The playlist account is outside the link scope.");
            accountContext = new(account.Id, account.ProviderId, account.Scope, account.Revision, account.Enabled,
                account.OwnerUserId, operation, account.SecretReferenceId);
        }
        else
        {
            PersistenceGuard.RequirePublicPlaylistSource(registry, link.SourceProviderId);
            actor = new ProviderActorContext(ProviderActorKind.PublicRead, null);
        }
        return new(actor, link.SourceProviderId, accountContext,
            new ProviderExecutionPolicy(new ProviderQualityPolicy(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true),
                ProviderExplicitContentPolicy.Allow, false, accountContext?.Scope == ProviderAccountScope.Shared, false, [link.SourceProviderId]),
            operation, context.CorrelationId, clock.UtcNow.AddMinutes(5), cancellationToken);
    }
}

public sealed class PlaylistSourceUnavailableException(string code, ProviderError? error = null, string? providerId = null)
    : Exception(error?.SafeMessage ?? "The playlist source is unavailable.")
{
    public string Code { get; } = error?.Code ?? code;
    public ProviderError? Error { get; } = error;
    public string? ProviderId { get; } = providerId;
}
