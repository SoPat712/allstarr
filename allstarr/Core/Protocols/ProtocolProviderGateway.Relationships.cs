using allstarr.Core.Caching;
using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.ClientApi;
using allstarr.Core.Health;
using allstarr.Core.Music;
using allstarr.Core.Routing;
using allstarr.Core.Storage;
using allstarr.Core.Settings;
using allstarr.Core.ManagedFiles;
using allstarr.Models.Domain;

namespace allstarr.Core.Protocols;

public sealed partial class ProtocolProviderGateway
{
    private async Task<List<T>> ReadKnownRelationshipsAsync<T>(ProtocolExecutionContext protocol, string provider,
        string artistId, string relationship)
    {
        if (applicationCache?.IsEnabled != true ||
            (await ResolveEffectivePolicyAsync(protocol))?.IsEnabled(provider) == false) return [];
        try
        {
            var payload = await applicationCache.GetStringAsync(RelationshipCacheKey(protocol, provider, artistId, relationship));
            if (payload == null) return [];
            var stored = JsonSerializer.Deserialize<KnownRelationships<T>>(payload);
            if (stored == null) return [];
            if (stored.AccountId.HasValue)
            {
                var routed = await PlanExactAsync<IProviderMetadataCapability>(protocol, provider,
                    ProviderCapabilityKind.Metadata, "protocol-metadata-read-relationships");
                if (routed.Candidate?.Context.Account is not { } account || account.AccountId != stored.AccountId ||
                    account.Revision != stored.AccountRevision) return [];
            }
            protocol.CancellationToken.ThrowIfCancellationRequested();
            return stored.Items;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger?.LogDebug("Could not read known artist relationships ({ErrorType})", error.GetType().Name);
            return [];
        }
    }

    private async Task CacheKnownRelationshipsAsync<T>(ProtocolExecutionContext protocol, ProviderExecutionContext source,
        string artistId, string relationship, List<T> items)
    {
        if (applicationCache?.IsEnabled != true) return;
        try
        {
            await applicationCache.SetStringAsync(RelationshipCacheKey(protocol, source.ProviderId, artistId, relationship),
                JsonSerializer.Serialize(new KnownRelationships<T>(items, source.Account?.AccountId, source.Account?.Revision)),
                MetadataRetention);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger?.LogDebug("Could not cache artist relationships ({ErrorType})", error.GetType().Name);
        }
    }

    private static string RelationshipCacheKey(ProtocolExecutionContext context, string provider, string artistId, string relationship) =>
        CacheKeyBuilder.BuildProtocolMetadataKey(provider,
            JsonSerializer.Serialize(new { context.Actor, context.Protocol, context.BackendInstanceId, context.VerifiedBackendPrincipalId }),
            $"artist:{relationship}", artistId);

    private sealed record KnownRelationships<T>(List<T> Items, Guid? AccountId, long? AccountRevision);

    private async Task<Song> EnrichRelationshipsAsync(
        ProviderRouteCandidate<IProviderMetadataCapability> candidate,
        ProviderTrackMetadata item)
    {
        var song = Map(item);
        if (!string.IsNullOrWhiteSpace(song.AlbumId) &&
            song.ArtistIds.All(id => !string.IsNullOrWhiteSpace(id)))
            return song;

        async Task<IReadOnlyList<T>> Search<T>(Func<Task<ProviderOutcome<ProviderPage<T>>>> action)
        {
            try
            {
                var outcome = await action();
                return outcome.IsSuccess ? outcome.RequireValue().Items : [];
            }
            catch (OperationCanceledException) when (candidate.Context.CancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                logger?.LogDebug(
                    "Optional metadata relationship enrichment failed for provider {ProviderId}",
                    candidate.Provider.Id);
                return [];
            }
        }

        var missingArtists = item.Artists
            .Where(artist => artist.ArtistId == null)
            .Select(artist => artist.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(RelationshipSearchLimit)
            .Select(name => Search(() => candidate.Implementation.SearchArtistsAsync(
                candidate.Context,
                new ProviderMetadataSearchRequest(name, new ProviderPageRequest(RelationshipSearchLimit)))))
            .ToArray();
        var albumTask = item.AlbumId == null && !string.IsNullOrWhiteSpace(item.AlbumTitle)
            ? Search(() => candidate.Implementation.SearchAlbumsAsync(
                candidate.Context,
                new ProviderMetadataSearchRequest(
                    item.AlbumTitle,
                    new ProviderPageRequest(RelationshipSearchLimit))))
            : Task.FromResult<IReadOnlyList<ProviderAlbumMetadata>>([]);

        var artistTask = Task.WhenAll(missingArtists);
        await Task.WhenAll(artistTask, albumTask);
        return EnrichRelationships(
            song,
            await albumTask,
            (await artistTask).SelectMany(artists => artists));
    }

    private static Song EnrichRelationships(
        Song song,
        IEnumerable<ProviderAlbumMetadata> albums,
        IEnumerable<ProviderArtistMetadata> artists)
    {
        ProviderAlbumMetadata? album = null;
        if (string.IsNullOrWhiteSpace(song.AlbumId) && !string.IsNullOrWhiteSpace(song.Album))
        {
            var artistNames = song.Artists
                .Append(song.AlbumArtist)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var matches = albums.Where(candidate =>
                    candidate.Title.Equals(song.Album, StringComparison.OrdinalIgnoreCase) &&
                    candidate.Artists.Any(credit => artistNames.Contains(credit.Name)))
                .Take(2)
                .ToArray();
            if (matches.Length == 1)
            {
                album = matches[0];
                song.AlbumId = ProtocolItemId(album.Id);
            }
        }

        for (var index = 0; index < song.Artists.Count && index < song.ArtistIds.Count; index++)
        {
            if (!string.IsNullOrWhiteSpace(song.ArtistIds[index])) continue;
            var name = song.Artists[index];
            var ids = artists
                .Where(candidate => candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                .Select(candidate => candidate.Id)
                .Concat((album?.Artists ?? [])
                    .Where(credit => credit.ArtistId != null &&
                                     credit.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    .Select(credit => credit.ArtistId!))
                .Distinct()
                .Take(2)
                .ToArray();
            if (ids.Length == 1) song.ArtistIds[index] = ProtocolItemId(ids[0]);
        }

        if (song.ArtistIds.Count > 0 && !string.IsNullOrWhiteSpace(song.ArtistIds[0]))
            song.ArtistId = song.ArtistIds[0];
        return song;
    }
}
