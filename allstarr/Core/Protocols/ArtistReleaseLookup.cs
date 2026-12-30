using allstarr.Models.Domain;

namespace allstarr.Core.Protocols;

/// <summary>An artist's first albums and songs, whose covers can stand in for a missing picture. Gives up after three seconds.</summary>
internal static class ArtistReleaseLookup
{
    public static async Task<(List<Album> Albums, List<Song> Tracks)?> ReadAsync(IProtocolProviderGateway gateway,
        ProtocolExecutionContext? protocol, string provider, string externalId, ILogger logger, CancellationToken token)
    {
        if (protocol == null) return null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        try
        {
            var albumsTask = gateway.GetArtistAlbumsAsync(protocol, provider, externalId, 10);
            var tracksTask = gateway.GetArtistTracksAsync(protocol, provider, externalId, 10);
            await Task.WhenAll(albumsTask, tracksTask).WaitAsync(linked.Token);
            return (await albumsTask, await tracksTask);
        }
        catch (Exception error) when (error is not OperationCanceledException || timeout.IsCancellationRequested)
        {
            logger.LogDebug("Artist release lookup was unavailable for {Provider}/{Id} ({Error})", provider, externalId, error.GetType().Name);
            return null;
        }
    }
}
