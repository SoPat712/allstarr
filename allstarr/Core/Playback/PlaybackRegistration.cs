using allstarr.Providers.ListenBrainz;
using allstarr.Core.Jobs;
using allstarr.Core.Intelligence;
using allstarr.Services.Scrobbling;

namespace allstarr.Core.Playback;

public static class PlaybackRegistration
{
    public static IServiceCollection AddDurablePlaybackSignals(this IServiceCollection services)
    {
        services.AddSingleton<IUpcomingTrackPreparation, UpcomingTrackPreparation>();
        services.AddSingleton<UpcomingSongPreparation>();
        services.AddHostedService<UpcomingSongPreparation>(provider => provider.GetRequiredService<UpcomingSongPreparation>());
        services.AddSingleton<PlaybackDeliveryActivityStore>();
        services.AddSingleton<IPlaybackDeliveryActivitySource>(provider =>
            provider.GetRequiredService<PlaybackDeliveryActivityStore>());
        services.AddSingleton<PlaybackScrobbleAcceptance>();
        services.AddSingleton<PlaybackScrobbleRepair>();
        services.AddHostedService<PlaybackScrobbleRecovery>();
        services.AddSingleton<IPlaybackSignalPipeline, PlaybackSignalPipeline>();
        services.AddSingleton<ListeningStatsService>();
        services.AddSingleton<RecapArtworkReader>();
        services.AddSingleton<RecapArtworkWarmUp>();
        services.AddHostedService<RecapArtworkWarmUp>(provider => provider.GetRequiredService<RecapArtworkWarmUp>());
        services.AddSingleton<IPlaybackTrackResolver, PlaybackTrackResolver>();
        services.AddSingleton<IPlaybackLyricsPrefetch, PlaybackLyricsPrefetch>();
        services.AddSingleton<IScopedPlaybackScrobbleDelivery, ScopedPlaybackScrobbleDelivery>();
        services.AddSingleton<IPlaybackDeliveryCheckpointStore, EfPlaybackDeliveryCheckpointStore>();
        services.AddHttpClient<IExactScopePlaybackScrobbleTarget, LastFmScopedPlaybackScrobbleTarget>(client => client.Timeout = TimeSpan.FromSeconds(10))
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddHttpClient<IExactScopePlaybackScrobbleTarget, ListenBrainzScopedPlaybackScrobbleTarget>(client => client.Timeout = TimeSpan.FromSeconds(10))
            .RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(ListenBrainzServiceEndpoint.CreateHttpHandler);
        services.AddHttpClient<IExactScopePlaybackScrobbleTarget, MultiScrobblerPlaybackScrobbleTarget>(client => client.Timeout = TimeSpan.FromSeconds(10))
            .RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(ListenBrainzServiceEndpoint.CreateHttpHandler);
        services.AddHttpClient<IExactScopePlaybackScrobbleTarget, KoitoPlaybackScrobbleTarget>(client => client.Timeout = TimeSpan.FromSeconds(10))
            .RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(ListenBrainzServiceEndpoint.CreateHttpHandler);
        services.AddSingleton<IDurableJobHandler, PlaybackSignalJobHandler>();
        return services;
    }
}
