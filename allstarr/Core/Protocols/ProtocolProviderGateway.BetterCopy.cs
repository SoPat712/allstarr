using allstarr.Core.Caching;
using allstarr.Core.Capabilities;
using allstarr.Core.Health;
using allstarr.Core.Music;
using allstarr.Core.Routing;
using allstarr.Core.Settings;

namespace allstarr.Core.Protocols;

// A play starts from whatever works and is quick, which can be a lower quality than the listener asked for.
public sealed partial class ProtocolProviderGateway
{
    private static readonly TimeSpan BetterCopyAskedAgainAfter = TimeSpan.FromDays(1);
    private static readonly TimeSpan BetterCopyTriedAgainAfter = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan BetterCopySearchTime = TimeSpan.FromSeconds(30);
    private const byte SearchForBetterCopy = 1;

    /// <summary>Whether this is known to be less than the listener asked for: lossy audio where lossless is wanted.</summary>
    private static bool IsBelow(ProviderAudioQuality asked, ProviderMediaFormat? media) => media != null &&
        !PlaybackStartPolicy.IsLossless(media) && asked is not (ProviderAudioQuality.Lossy or ProviderAudioQuality.DataSaver);

    // A service that says it only has lossy audio has nothing better.
    private bool MayBeBetter(string provider) =>
        !registry.TryGetCapability<IProviderStreamingCapability>(provider, ProviderCapabilityKind.Streaming, out var streaming) ||
        !IsBelow(ProviderAudioQuality.Lossless, (streaming as IProviderAudioFormatSource)?.PreferredFormat(ProviderAudioQuality.Lossless));

    /// <summary>
    /// The services worth asking for a better copy of a song: those that have been delivering, aren't among its sources and
    /// don't say they only have lossy audio. None when one of its sources is known to deliver it lossless.
    /// </summary>
    private string[] BetterServices(IReadOnlyList<ProviderRouteCandidate<IProviderStreamingCapability>> sources,
        IReadOnlyList<string> order, ProviderAudioQuality quality)
    {
        if (identities == null || outcomes == null || applicationCache is not { IsEnabled: true } ||
            sources.Any(source => outcomes.GetPlaybackTrust(source.Context) == PlaybackTrust.Proven &&
                PlaybackStartPolicy.IsLossless(outcomes.GetPlaybackStart(source.Context, quality)?.Media))) return [];
        var known = sources.Select(source => source.Provider.Id).ToHashSet(StringComparer.Ordinal);
        var proven = outcomes.ProvenPlaybackProviders();
        return order.Where(provider => proven.Contains(provider) && !known.Contains(provider) && MayBeBetter(provider)).ToArray();
    }

    /// <summary>
    /// Asks these services for the song, once a day for each listener and song, and sooner when one of them didn't answer.
    /// </summary>
    private async Task<bool> FindBetterCopyAsync(ProtocolExecutionContext context, ProviderExternalResourceId track, string[] services,
        ProviderExternalResourceId[] linked, EffectiveProviderPolicySnapshot policy, ProviderAudioQuality quality, AlternativeAnswers answers)
    {
        var key = CacheKeyBuilder.BuildBetterCopyAskedKey(context.RequireActor().EffectiveUserId, track.ProviderId, track.Value);
        // Without a note of it, every play of the song would ask again.
        if (await applicationCache!.ExistsAsync(key) || !await applicationCache.SetStringAsync(key, "1", BetterCopyTriedAgainAfter)) return false;
        var found = await TryMatchPlaybackAlternativeAsync(context, track, services, policy, quality, answers, linked);
        if (answers.Settled(services)) await applicationCache.SetStringAsync(key, "1", BetterCopyAskedAgainAfter);
        return found;
    }

    /// <summary>
    /// Looks for a better copy of a song that just started in a lower quality than asked for, beside the audio, so the next
    /// play has one to start from.
    /// </summary>
    private void LookForBetterCopyBesideTheAudio(ProtocolExecutionContext protocol, ProviderExternalResourceId track,
        ProtocolProviderStream played, IReadOnlyList<ProviderRouteCandidate<IProviderStreamingCapability>> sources,
        IReadOnlyList<string> order, EffectiveProviderPolicySnapshot policy, ProviderAudioQuality quality, AlternativeAnswers answers)
    {
        if (!IsBelow(quality, played.FileFacts.Media ?? played.Lease.Media)) return;
        var services = BetterServices(sources, order, quality).Where(provider => provider != played.ServingProviderId).ToArray();
        if (services.Length == 0) return;
        var clock = timeProvider ?? TimeProvider.System;
        var linked = LinksOf(sources);
        // What the play itself teaches about the song is stored first, since the search goes by it. Other searches aren't waited for.
        var remembered = Task.WhenAll(_remembering.Where(item => item.Value != SearchForBetterCopy).Select(item => item.Key));
        Task running;
        // Nothing of the request travels with it: the listener can be done with the song long before this is.
        using (ExecutionContext.SuppressFlow())
            running = Task.Run(async () =>
            {
                try
                {
                    await remembered.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    using var timeout = new CancellationTokenSource(BetterCopySearchTime, clock);
                    var context = new ProtocolExecutionContext(protocol.Protocol, protocol.BackendInstanceId, protocol.VerifiedBackendPrincipalId,
                        protocol.Principal, protocol.CorrelationId, clock.GetUtcNow() + BetterCopySearchTime, timeout.Token, protocol.Client)
                    { Policy = protocol.Policy, RequestedItemId = protocol.RequestedItemId };
                    await FindBetterCopyAsync(context, track, services, linked, policy, quality, answers);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                { logger?.LogDebug("A better copy could not be looked for ({ErrorType})", error.GetType().Name); }
            });
        _remembering.TryAdd(running, SearchForBetterCopy);
        _ = running.ContinueWith(done => _remembering.TryRemove(done, out _), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
