using allstarr.Core.Playback;
using allstarr.Core.Providers.Lyrics;
using System.Diagnostics;
using allstarr.Core.Health;

namespace allstarr.Providers.Contracts;

public static class ObservedProviderCapabilities
{
    public static TCapability Wrap<TCapability>(TCapability implementation, IProviderOutcomeObserver observer)
        where TCapability : class, IProviderCapability
    {
        ArgumentNullException.ThrowIfNull(implementation);
        ArgumentNullException.ThrowIfNull(observer);
        IProviderCapability? wrapped = implementation switch
        {
            IProviderMetadataCapability metadata when CanReturn<Metadata>() => new Metadata(metadata, observer),
            IProviderPlaylistCapability playlist when CanReturn<Playlist>() => new Playlist(playlist, observer),
            IProviderDownloadCapability download when CanReturn<Download>() => new Download(download, observer),
            IProviderLyricsCapability lyrics when CanReturn<Lyrics>() => new Lyrics(lyrics, observer),
            IProviderDownloadStreamingCapability streaming when CanReturn<DownloadStreaming>() => new DownloadStreaming(streaming, observer),
            IProviderRecordingStreamingCapability recording when CanReturn<RecordingStreaming>() => new RecordingStreaming(recording, observer),
            IProviderStreamingCapability streaming when CanReturn<Streaming>() => new Streaming(streaming, observer),
            IProviderIntelligenceCapability intelligence when CanReturn<Intelligence>() => new Intelligence(intelligence, observer),
            IProviderHealthProbeCapability health when CanReturn<Health>() => new Health(health, observer),
            _ => null
        };
        return wrapped is TCapability result ? result : implementation;

        static bool CanReturn<TWrapper>() => typeof(TCapability).IsAssignableFrom(typeof(TWrapper));
    }

    private abstract class ObservedCapability<TCapability>(TCapability implementation, IProviderOutcomeObserver observer)
        : IProviderUrlCapability where TCapability : class, IProviderCapability
    {
        protected TCapability Implementation { get; } = implementation;
        protected IProviderOutcomeObserver Observer => observer;
        public string ProviderId => Implementation.ProviderId;
        public ProviderCapabilityKind Capability => Implementation.Capability;
        public IReadOnlyList<string> UrlPatterns => (Implementation as IProviderUrlCapability)?.UrlPatterns ?? [];

        public Task<ProviderOutcome<ProviderExternalResourceId>> ResolveUrlAsync(
            ProviderExecutionContext context, string url) =>
            Implementation is IProviderUrlCapability capability
                ? InvokeAsync(context, () => capability.ResolveUrlAsync(context, url))
                : Task.FromResult(ProviderOutcome<ProviderExternalResourceId>.Failure(new(ProviderErrorKind.NotSupported)));

        protected async Task<ProviderOutcome<T>> InvokeAsync<T>(
            ProviderExecutionContext context, Func<Task<ProviderOutcome<T>>> operation, bool observeSuccess = true,
            ProviderCapabilityKind? observedCapability = null,
            Func<ProviderOutcome<T>, ProviderError?>? observationError = null, bool observeRateLimit = true)
        {
            var started = Stopwatch.GetTimestamp();
            ProviderOutcome<T> outcome;
            try
            {
                outcome = await operation();
            }
            catch (Exception exception)
            {
                if (!LocalCapacityException.IsLocal(exception) && (exception is not OperationCanceledException || !context.CancellationToken.IsCancellationRequested))
                {
                    Observe(context, new ProviderError(exception is UnauthorizedAccessException
                        ? ProviderErrorKind.Unauthorized
                        : ProviderErrorKind.TransientFailure), started, observedCapability);
                }
                throw;
            }

            if (!observeRateLimit && outcome.Error?.Kind == ProviderErrorKind.RateLimited) return outcome;
            if (observeSuccess || !outcome.IsSuccess)
                Observe(context, observationError == null ? outcome.Error : observationError(outcome), started, observedCapability);
            return outcome;
        }

        private void Observe(ProviderExecutionContext context, ProviderError? error, long started,
            ProviderCapabilityKind? observedCapability)
        {
            if (context.IsReadOnly) return;
            try
            {
                observer.Observe(context, observedCapability ?? Capability, error, Stopwatch.GetElapsedTime(started));
            }
            catch (Exception)
            {
                // Status observation must never replace a provider result or exception.
            }
        }
    }

    private sealed class Metadata(IProviderMetadataCapability implementation, IProviderOutcomeObserver observer)
        : ObservedCapability<IProviderMetadataCapability>(implementation, observer), IProviderMetadataCapability
    {
        // Not observed: a song without a picture, or a file host that is slow to give one, says nothing about the source.
        public Task<ProviderOutcome<ProviderTrackCover>> ReadTrackCoverAsync(
            ProviderExecutionContext context, ProviderExternalResourceId trackId, int maximumBytes) =>
            Implementation.ReadTrackCoverAsync(context, trackId, maximumBytes);

        public Task<ProviderOutcome<ProviderArtworkReference>> GetPlaylistArtworkAsync(
            ProviderExecutionContext context, ProviderExternalResourceId playlistId) =>
            InvokeAsync(context, () => Implementation.GetPlaylistArtworkAsync(context, playlistId));

        public Task<ProviderOutcome<ProviderPage<ProviderTrackMetadata>>> SearchTracksAsync(
            ProviderExecutionContext context, ProviderMetadataSearchRequest request) =>
            InvokeAsync(context, () => Implementation.SearchTracksAsync(context, request), observeRateLimit: false);

        public Task<ProviderOutcome<ProviderTrackMetadata>> GetTrackAsync(
            ProviderExecutionContext context, ProviderTrackLookupRequest request) =>
            InvokeAsync(context, () => Implementation.GetTrackAsync(context, request));

        public Task<ProviderOutcome<ProviderTrackMetadata>> LookupByIsrcAsync(
            ProviderExecutionContext context, ProviderIsrcLookupRequest request) =>
            InvokeAsync(context, () => Implementation.LookupByIsrcAsync(context, request));

        public Task<ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>> SearchAlbumsAsync(
            ProviderExecutionContext context, ProviderMetadataSearchRequest request) =>
            InvokeAsync(context, () => Implementation.SearchAlbumsAsync(context, request), observeRateLimit: false);

        public Task<ProviderOutcome<ProviderAlbumMetadata>> GetAlbumAsync(
            ProviderExecutionContext context, ProviderAlbumLookupRequest request) =>
            InvokeAsync(context, () => Implementation.GetAlbumAsync(context, request));

        public Task<ProviderOutcome<ProviderPage<ProviderArtistMetadata>>> SearchArtistsAsync(
            ProviderExecutionContext context, ProviderMetadataSearchRequest request) =>
            InvokeAsync(context, () => Implementation.SearchArtistsAsync(context, request), observeRateLimit: false);

        public Task<ProviderOutcome<ProviderArtistMetadata>> GetArtistAsync(
            ProviderExecutionContext context, ProviderArtistLookupRequest request) =>
            InvokeAsync(context, () => Implementation.GetArtistAsync(context, request));

        public Task<ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>> GetArtistAlbumsAsync(
            ProviderExecutionContext context, ProviderArtistItemsRequest request) =>
            InvokeAsync(context, () => Implementation.GetArtistAlbumsAsync(context, request));

        public Task<ProviderOutcome<ProviderPage<ProviderTrackMetadata>>> GetArtistTracksAsync(
            ProviderExecutionContext context, ProviderArtistItemsRequest request) =>
            InvokeAsync(context, () => Implementation.GetArtistTracksAsync(context, request));

        public Task<ProviderOutcome<ProviderPage<ProviderTrackMetadata>>> GetSimilarTracksAsync(
            ProviderExecutionContext context, ProviderSimilarTracksRequest request) =>
            InvokeAsync(context, () => Implementation.GetSimilarTracksAsync(context, request));

        public Task<ProviderOutcome<ProviderPage<ProviderArtistMetadata>>> GetSimilarArtistsAsync(
            ProviderExecutionContext context, ProviderSimilarArtistsRequest request) =>
            InvokeAsync(context, () => Implementation.GetSimilarArtistsAsync(context, request));
    }

    private sealed class Playlist(IProviderPlaylistCapability implementation, IProviderOutcomeObserver observer)
        : ObservedCapability<IProviderPlaylistCapability>(implementation, observer), IProviderPlaylistCapability
    {
        public ProviderPlaylistMutationSupport MutationSupport => Implementation.MutationSupport;

        public Task<ProviderOutcome<string>> GetSourceUserAsync(ProviderExecutionContext context) =>
            InvokeAsync(context, () => Implementation.GetSourceUserAsync(context));

        public Task<ProviderOutcome<ProviderLibraryPage>> GetLibraryResourcesAsync(ProviderExecutionContext context,
            string kind, ProviderPageRequest page) =>
            InvokeAsync(context, () => Implementation.GetLibraryResourcesAsync(context, kind, page));

        public Task<ProviderOutcome<ProviderPage<ProviderPlaylistSummary>>> GetUserPlaylistsAsync(
            ProviderExecutionContext context, ProviderUserPlaylistsRequest request) =>
            InvokeAsync(context, () => Implementation.GetUserPlaylistsAsync(context, request));

        public Task<ProviderOutcome<ProviderPlaylistTrackPage>> GetPlaylistTracksAsync(
            ProviderExecutionContext context, ProviderPlaylistTracksRequest request) =>
            InvokeAsync(context, () => Implementation.GetPlaylistTracksAsync(context, request));

        public Task<ProviderOutcome<ProviderPage<ProviderPlaylistSummary>>> SearchPlaylistsAsync(
            ProviderExecutionContext context, ProviderPlaylistSearchRequest request) =>
            InvokeAsync(context, () => Implementation.SearchPlaylistsAsync(context, request));

        public Task<ProviderOutcome<ProviderPlaylistArtwork>> ResolveArtworkAsync(
            ProviderExecutionContext context, ProviderPlaylistArtworkRequest request) =>
            InvokeAsync(context, () => Implementation.ResolveArtworkAsync(context, request));

        public Task<ProviderOutcome<ProviderPlaylistMutationReceipt>> MutatePlaylistAsync(
            ProviderExecutionContext context, ProviderPlaylistMutationRequest request) =>
            InvokeAsync(context, () => Implementation.MutatePlaylistAsync(context, request));
    }

    private sealed class Download(IProviderDownloadCapability implementation, IProviderOutcomeObserver observer)
        : ObservedCapability<IProviderDownloadCapability>(implementation, observer), IProviderDownloadCapability
    {
        public Task<ProviderOutcome<ProviderDownloadAvailability>> CheckAvailabilityAsync(
            ProviderExecutionContext context, ProviderDownloadAvailabilityRequest request) =>
            InvokeAsync(context, () => Implementation.CheckAvailabilityAsync(context, request));

        public Task<ProviderOutcome<ProviderDownloadedArtifact>> DownloadAsync(
            ProviderExecutionContext context, ProviderDownloadRequest request,
            IProgress<ProviderDownloadProgress>? progress = null) =>
            InvokeAsync(context, () => Implementation.DownloadAsync(context, request, progress));
    }

    private sealed class Lyrics(IProviderLyricsCapability implementation, IProviderOutcomeObserver observer)
        : ObservedCapability<IProviderLyricsCapability>(implementation, observer), IProviderLyricsCapability, IInternalLyricsCapability
    {
        public ValueTask<LyricsSourceSnapshot> CaptureSourceAsync(CancellationToken token) =>
            Implementation is IInternalLyricsCapability source ? source.CaptureSourceAsync(token) :
                ValueTask.FromResult(LyricsAwait.Static(ProviderId, LyricsSpeculationMode.ForegroundOnly));
        public async Task<ProviderOutcome<ProviderLyricsResult>> FetchLyricsAsync(
            ProviderExecutionContext context, ProviderLyricsRequest request)
        {
            LyricsSourceSnapshot snapshot;
            try { snapshot = await CaptureSourceAsync(context.CancellationToken); }
            catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
            { return ProviderOutcome<ProviderLyricsResult>.Failure(new(ProviderErrorKind.Canceled)); }
            catch (UnauthorizedAccessException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch (ArgumentException) { return ProviderOutcome<ProviderLyricsResult>.Failure(new(ProviderErrorKind.AccountNeedsConfiguration)); }
            catch (Exception) { return ProviderOutcome<ProviderLyricsResult>.Failure(new(ProviderErrorKind.TransientFailure)); }
            return await FetchAsync(context, request, new(LyricsCompletionMode.RequestBound, snapshot));
        }
        public async Task<ProviderOutcome<ProviderLyricsResult>> FetchAsync(
            ProviderExecutionContext context, ProviderLyricsRequest request, LyricsExecution execution)
        {
            if (execution.Completion == LyricsCompletionMode.CacheOnly)
                return Implementation is IInternalLyricsCapability cached
                    ? await cached.FetchAsync(context, request, execution)
                    : ProviderOutcome<ProviderLyricsResult>.Success(new(ProviderLyricsAvailabilityState.Unavailable, context.ProviderId));
            if (Implementation is not IInternalLyricsCapability source)
                return await InvokeAsync(context, () => Implementation.FetchLyricsAsync(context, request));
            var started = Stopwatch.GetTimestamp();
            try
            {
                var outcome = await source.FetchAsync(context, request, execution);
                await ObserveLyricsAsync(outcome.Error);
                return outcome;
            }
            catch (Exception exception)
            {
                if (!LocalCapacityException.IsLocal(exception) && (exception is not OperationCanceledException || !context.CancellationToken.IsCancellationRequested))
                    await ObserveLyricsAsync(new(exception is UnauthorizedAccessException ? ProviderErrorKind.Unauthorized : ProviderErrorKind.TransientFailure));
                throw;
            }
            async Task ObserveLyricsAsync(ProviderError? error)
            {
                if (context.IsReadOnly || context.CancellationToken.IsCancellationRequested) return;
                try
                {
                    if ((await source.CaptureSourceAsync(context.CancellationToken)).ConfigurationId != execution.Source.ConfigurationId) return;
                    if (Observer is ILyricsOutcomeObserver lyricsObserver)
                        lyricsObserver.ObserveLyrics(context, error, Stopwatch.GetElapsedTime(started), execution.Source.ConfigurationId);
                    else Observer.Observe(context, Capability, error, Stopwatch.GetElapsedTime(started));
                }
                catch (Exception) { }
            }
        }
    }

    private class Streaming(IProviderStreamingCapability implementation, IProviderOutcomeObserver observer)
        : ObservedCapability<IProviderStreamingCapability>(implementation, observer), IProviderStreamingCapability, IProviderAudioFormatSource
    {
        // What a source says it can deliver decides how long a start waits for it, so it has to be readable from here.
        public ProviderMediaFormat? PreferredFormat(ProviderAudioQuality quality) =>
            (Implementation as IProviderAudioFormatSource)?.PreferredFormat(quality);

        public Task<ProviderOutcome<ProviderStreamLease>> GetStreamLeaseAsync(
            ProviderExecutionContext context, ProviderStreamLeaseRequest request) =>
            InvokeAsync(context, () => Implementation.GetStreamLeaseAsync(context, request), observeSuccess: false);

        public Task<ProviderOutcome<ProviderStreamProbeResult>> ProbeStreamAsync(
            ProviderExecutionContext context, ProviderStreamLeaseRequest request) =>
            InvokeAsync(context, () => Implementation.ProbeStreamAsync(context, request),
                observationError: outcome => !outcome.IsSuccess ? outcome.Error :
                    outcome.RequireValue().Available ? null : new ProviderError(ProviderErrorKind.NotFound));
    }

    private class RecordingStreaming(IProviderRecordingStreamingCapability implementation, IProviderOutcomeObserver observer)
        : Streaming(implementation, observer), IProviderRecordingStreamingCapability, IProviderDiagnosticSampleSearch
    {
        public Task<ProviderOutcome<ProviderRecordingAvailability>> DiscoverSampleAsync(
            ProviderExecutionContext context, string query, ProviderAudioQuality quality) =>
            implementation is IProviderDiagnosticSampleSearch search ? search.DiscoverSampleAsync(context, query, quality) :
                Task.FromResult(ProviderOutcome<ProviderRecordingAvailability>.Failure(new ProviderError(ProviderErrorKind.NotSupported)));

        public bool SupportsRecordingAvailability => implementation.SupportsRecordingAvailability;

        public Task<ProviderOutcome<ProviderRecordingAvailability>> ResolveRecordingAsync(
            ProviderExecutionContext context, ProviderRecordingAvailabilityRequest recording, ProviderAudioQuality quality) =>
            InvokeAsync(context, () => implementation.ResolveRecordingAsync(context, recording, quality), observeSuccess: false);
    }

    private sealed class DownloadStreaming(IProviderDownloadStreamingCapability implementation, IProviderOutcomeObserver observer)
        : RecordingStreaming(implementation, observer), IProviderDownloadStreamingCapability;

    private sealed class Intelligence(IProviderIntelligenceCapability implementation, IProviderOutcomeObserver observer)
        : ObservedCapability<IProviderIntelligenceCapability>(implementation, observer), IProviderIntelligenceCapability
    {
        public Task<ProviderOutcome<ProviderAnalysisProgress>> StartAnalysisAsync(
            ProviderExecutionContext context, bool rebuild = false) =>
            InvokeAsync(context, () => Implementation.StartAnalysisAsync(context, rebuild));

        public Task<ProviderOutcome<ProviderAnalysisProgress>> GetAnalysisProgressAsync(
            ProviderExecutionContext context, string jobId) =>
            InvokeAsync(context, () => Implementation.GetAnalysisProgressAsync(context, jobId));

        public Task<ProviderOutcome<IReadOnlyList<ProviderIntelligenceCluster>>> GetClustersAsync(
            ProviderExecutionContext context, int limit = 50) =>
            InvokeAsync(context, () => Implementation.GetClustersAsync(context, limit));

        public Task<ProviderOutcome<IReadOnlyList<ProviderIntelligenceTrack>>> RecommendAsync(
            ProviderExecutionContext context, IReadOnlyList<string> seedTrackIds, int limit) =>
            InvokeAsync(context, () => Implementation.RecommendAsync(context, seedTrackIds, limit));

        public Task<ProviderOutcome<IReadOnlyList<ProviderIntelligenceTrack>>> SearchAsync(
            ProviderExecutionContext context, string query, bool includeLyrics, int limit) =>
            InvokeAsync(context, () => Implementation.SearchAsync(context, query, includeLyrics, limit));

        public Task<ProviderOutcome<ProviderIntelligencePath>> FindPathAsync(
            ProviderExecutionContext context, string startTrackId, string endTrackId, int limit) =>
            InvokeAsync(context, () => Implementation.FindPathAsync(context, startTrackId, endTrackId, limit));

        public Task<ProviderOutcome<IReadOnlyList<ProviderIntelligenceTrack>>> BlendAsync(
            ProviderExecutionContext context, IReadOnlyList<string> positiveSeedTrackIds,
            IReadOnlyList<string> negativeSeedTrackIds, int limit) =>
            InvokeAsync(context, () => Implementation.BlendAsync(context, positiveSeedTrackIds, negativeSeedTrackIds, limit));

        public Task<ProviderOutcome<ProviderIntelligenceMapPage>> GetMapAsync(
            ProviderExecutionContext context, ProviderPageRequest page) =>
            InvokeAsync(context, () => Implementation.GetMapAsync(context, page));

        public Task<ProviderOutcome<bool>> DisconnectAsync(ProviderExecutionContext context) =>
            InvokeAsync(context, () => Implementation.DisconnectAsync(context));
    }

    private sealed class Health(IProviderHealthProbeCapability implementation, IProviderOutcomeObserver observer)
        : ObservedCapability<IProviderHealthProbeCapability>(implementation, observer), IProviderHealthProbeCapability
    {
        public Task<ProviderOutcome<ProviderHealthProbeResult>> ProbeAsync(
            ProviderExecutionContext context, ProviderHealthProbeRequest request) =>
            InvokeAsync(context, () => Implementation.ProbeAsync(context, request),
                observedCapability: request.TargetCapability,
                observationError: outcome => !outcome.IsSuccess ? outcome.Error :
                    allstarr.Core.Providers.ProviderRuntimeStatus.IsNeutralReason(outcome.RequireValue().SafeCode)
                        ? new ProviderError(ProviderErrorKind.NotFound) : outcome.RequireValue().Status switch
                        {
                            ProviderProbeStatus.Healthy => null,
                            ProviderProbeStatus.Unauthorized => new ProviderError(ProviderErrorKind.Unauthorized),
                            _ => new ProviderError(ProviderErrorKind.TransientFailure)
                        });
    }
}
