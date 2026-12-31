using allstarr.Core.Jobs;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace allstarr.Core.Matching;

public static class TrackIdentityRegistration
{
    public static IServiceCollection AddTrackIdentity(this IServiceCollection services)
    {
        services.TryAddSingleton<ITrackIdentityService, TrackIdentityService>();
        services.TryAddSingleton<ILibraryIndexService, LibraryIndexService>();
        services.TryAddSingleton<TrackMatchDecisionEngine>();
        services.TryAddSingleton<TrackMatchPlayableSearch>();
        services.TryAddSingleton<LibraryArtistIndex>();
        services.TryAddSingleton<LibraryArtistReview>();
        services.TryAddSingleton<LibraryArtistReviewJob>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDurableJobHandler, LibraryArtistReviewJob>());
        services.TryAddSingleton<ILibraryArtistLinks, LibraryArtistLinks>();
        services.TryAddSingleton<LibraryAlbumLinks>();
        services.TryAddSingleton<AlbumPlaceSuggestions>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDurableJobHandler, LibraryArtistLinkJobHandler>());
        services.AddHttpClient(JellyfinMatchLibraryClient.HttpClientName);
        services.TryAddSingleton<IMatchLibraryClient, JellyfinMatchLibraryClient>();
        services.TryAddSingleton<MatchLibrarySearch>();
        services.TryAddSingleton<TrackMatchCommandService>();
        services.TryAddSingleton<TrackMatchReviewMemo>();
        services.AddSingleton<Core.Operations.IQuietMemoryHolder>(provider => provider.GetRequiredService<TrackMatchCommandService>());
        services.AddSingleton<Core.Operations.IQuietMemoryHolder>(provider => provider.GetRequiredService<TrackMatchReviewMemo>());
        services.TryAddSingleton<PlaylistRematchService>();
        services.TryAddSingleton<PlaylistMatchPublication>();
        services.TryAddSingleton<TrackRematchAllService>();
        services.TryAddSingleton<ITrackMatchRepository>(provider =>
            provider.GetRequiredService<TrackMatchCommandService>());
        services.TryAddSingleton<PlaylistRematchJobHandler>();
        services.TryAddSingleton<TrackRematchAllJobHandler>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDurableJobHandler, TrackRematchJobHandler>());
        services.AddHostedService<TrackMatchAlgorithmRolloutService>();
        services.AddHostedService<RecordingCrossLinkBackfillService>();
        services.TryAddSingleton<CatalogIdentityMaintenance>();
        services.AddHostedService<CatalogIdentityMaintenanceService>();
        services.TryAddSingleton<RecordingMusicBrainzEnrichmentQueue>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDurableJobHandler, RecordingMusicBrainzEnrichmentJobHandler>());
        services.AddUpkeepTask<RecordingMusicBrainzDiscovery>();
        services.TryAddSingleton<LibraryRecordingLinkQueue>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDurableJobHandler, LibraryRecordingLinkJobHandler>());
        services.AddHostedService<LibraryRecordingLinkDiscoveryService>();
        services.TryAddSingleton<IsrcRecordingMergeQueue>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDurableJobHandler, IsrcRecordingMergeJobHandler>());
        services.AddHostedService<IsrcRecordingMergeDiscoveryService>();
        services.AddSingleton<Enrichment.SharedTagStore>();
        services.AddSingleton<Enrichment.SharedTagSources>();
        services.AddSingleton<Enrichment.SharedTagQueue>();
        services.AddHttpClient(nameof(Enrichment.SharedTagSources));
        services.AddSingleton<IDurableJobHandler, Enrichment.SharedTagJobHandler>();
        services.AddHostedService<Enrichment.SharedTagDiscoveryService>();
        services.TryAddSingleton<RecordingOdesliEnrichmentQueue>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDurableJobHandler, RecordingOdesliEnrichmentJobHandler>());
        services.TryAddSingleton<Playlists.IPlaylistPersistenceService, Playlists.PlaylistPersistenceService>();
        return services;
    }
}
