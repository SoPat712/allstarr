using allstarr.Core.Matching;
using allstarr.Core.Protocols;

namespace allstarr.Core.Music;

/// <summary>
/// Service artists as the listener's own sources read them. A library artist is tied to a service's id by its songs, under
/// whichever source had those songs, such as "spotify" for a playlist's; the listener may read that service another way.
/// </summary>
internal static class ListenerArtistSources
{
    /// <summary>The artists in the listener's source order. One at a service the listener has no source for stays as it is, last.</summary>
    internal static async Task<IReadOnlyList<ArtistServiceLink>> OwnAsync(IProtocolProviderGateway providers,
        ProtocolExecutionContext context, IReadOnlyList<ArtistServiceLink> links)
    {
        if (links.Count == 0) return links;
        string[] sources;
        try { sources = (await providers.GetAlbumSourcesAsync(context) ?? []).Select(source => source.ProviderId).ToArray(); }
        catch (Exception error) when (error is not OperationCanceledException || !context.CancellationToken.IsCancellationRequested) { return links; }
        return links.Select(link =>
            {
                if (sources.Contains(link.Provider, StringComparer.Ordinal) ||
                    sources.FirstOrDefault(source => ServiceCatalog.Of(source) == ServiceCatalog.Of(link.Provider)) is not { } source) return link;
                return link with { Provider = source, ArtistId = ServiceCatalog.IdAt(source, link.Provider, link.ArtistId) };
            })
            .OrderBy(link => Array.IndexOf(sources, link.Provider) is >= 0 and var place ? place : int.MaxValue)
            .DistinctBy(link => ServiceCatalog.Key(link.Provider, link.ArtistId)).ToArray();
    }
}
