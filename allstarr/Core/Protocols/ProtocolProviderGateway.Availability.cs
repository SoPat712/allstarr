using allstarr.Core.Caching;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Routing;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Services.Spotify;

namespace allstarr.Core.Protocols;

public sealed partial class ProtocolProviderGateway
{
    private readonly ConcurrentDictionary<string, Lazy<Task<bool>>> availabilityLookups = new(StringComparer.Ordinal);
    // A granted lease says the song streams; the answer is reused while that lease would still be valid, at most this
    // long, so a radio or autoplay asking about the same songs again doesn't resolve each lease again.
    private static readonly TimeSpan PlayableRouteKept = TimeSpan.FromMinutes(10);
    // What a lookup of a song at one source came to: the source doesn't have it, or it couldn't say.
    private const string NotThere = "1", LookupFailed = "failed";
    // A song is looked for at this many services at once, each asked this long after the one before it in the listener's order.
    private const int SourceLookupsAtOnce = 3;
    private static readonly TimeSpan SourceLookupHeadStart = TimeSpan.FromMilliseconds(250);

    /// <summary>A source that may be asked for a song, and whether it failed to answer the last time.</summary>
    private sealed record PreparedLookup(Func<Task<bool>> Ask, bool FailedLast);

    /// <summary>The source and account whose lease showed a song streams, and until when that holds.</summary>
    internal sealed record PlayableRoute(string ProviderId, Guid? AccountId, long? AccountRevision, DateTimeOffset Until);

    public async Task<bool> CanPlaySongAsync(ProtocolExecutionContext protocol, Song song)
    {
        if (protocol.Actor == null || !ExternalTrackPlaybackPolicy.CanUseForPlayback(song) ||
            string.IsNullOrWhiteSpace(song.ExternalProvider) || string.IsNullOrWhiteSpace(song.ExternalId)) return false;
        var policy = await ResolveEffectivePolicyAsync(protocol);
        var provider = NormalizeProvider(song.ExternalProvider);
        if (policy?.Includes(song) == false || provider != "allstarr" && policy?.IsEnabled(provider) == false) return false;
        var source = new ProviderExternalResourceId(provider, ProviderResourceKind.Track, song.ExternalId);
        if (keptFiles != null && await keptFiles.FindBySourceAsync(protocol.Actor, source, protocol.CancellationToken) != null) return true;
        var order = ResolveProviderOrder(ProviderCapabilityKind.Streaming, policy);
        var quality = policy == null ? ProviderAudioQuality.Any : AudioQualityPolicy.RequestedQuality(policy.AudioQuality);
        var request = Request(protocol, protocol.Actor, ProviderCapabilityKind.Streaming, "protocol-radio-availability",
            order, source, quality, allowFallback: true, allowManagedDownloads: true);
        var plan = await router.PlanAsync<IProviderStreamingCapability>(request);
        // Nobody waits to hear this song yet, and a radio asks about many: its sources are asked one at a time.
        if (plan.Candidates.Count == 0 && await TryResolvePlaybackAvailabilityAsync(plan,
                StoredStreamingOrder(policy), source, CacheKeyBuilder.BuildPlaybackRouteNegativeKey(
                    protocol.Actor.EffectiveUserId, provider, song.ExternalId, quality.ToString()), policy, quality, atOnce: 1))
            plan = await router.PlanAsync<IProviderStreamingCapability>(request);
        var clock = timeProvider ?? TimeProvider.System;
        var availableKey = CacheKeyBuilder.BuildPlaybackRouteAvailableKey(protocol.Actor.EffectiveUserId, provider, song.ExternalId,
            quality.ToString());
        // The plan is made every time, so a source now cooling down, unhealthy or turned off is never vouched for by an
        // earlier answer: only a source and account the plan still offers count.
        if (applicationCache?.IsEnabled == true && await applicationCache.GetAsync<PlayableRoute>(availableKey) is { } known &&
            known.Until > clock.GetUtcNow() && plan.Candidates.Any(candidate => candidate.Context.ProviderId == known.ProviderId &&
                candidate.Context.Account?.AccountId == known.AccountId && candidate.Context.Account?.Revision == known.AccountRevision))
            return true;
        for (var index = 0; index < plan.Candidates.Count; index++)
        {
            var candidate = plan.Candidates[index];
            // Resolving a lease checks availability without opening or probing audio.
            var outcome = await candidate.Implementation.GetStreamLeaseAsync(candidate.Context,
                new(candidate.TrackId ?? source, quality));
            var now = clock.GetUtcNow();
            if (outcome.IsSuccess && outcome.RequireValue().ExpiresAt > now)
            {
                var until = outcome.RequireValue().ExpiresAt;
                if (until > now + PlayableRouteKept) until = now + PlayableRouteKept;
                if (applicationCache?.IsEnabled == true)
                    await applicationCache.SetAsync(availableKey, new PlayableRoute(candidate.Context.ProviderId,
                        candidate.Context.Account?.AccountId, candidate.Context.Account?.Revision, until), until - now);
                return true;
            }
            if (outcome.IsSuccess || router.EvaluateFallback(plan, index, outcome.Error!)?.Disposition != ProviderFallbackDisposition.Advance) break;
        }
        return false;
    }

    public async Task<IReadOnlyList<Song>> ListPlayableSongsAsync(ProtocolExecutionContext protocol, IReadOnlyList<Song> songs)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        ArgumentNullException.ThrowIfNull(songs);
        if (songs.All(song => song.IsLocal)) return songs;
        var actor = protocol.Actor ?? new ProviderActorContext(ProviderActorKind.PublicRead, null);
        var policy = await ResolveEffectivePolicyAsync(protocol);
        // The same decision search makes: a source that streams to this listener now, and a song it plays in full.
        var playable = (await ResolvePlayableProviderOrderAsync(protocol, actor,
            ResolveProviderOrder(ProviderCapabilityKind.Streaming, policy))).ToHashSet(StringComparer.Ordinal);
        return songs.Where(song => song.IsLocal || !string.IsNullOrWhiteSpace(song.ExternalProvider) &&
            playable.Contains(NormalizeProvider(song.ExternalProvider)) && IsListable(song, policy)).ToList();
    }

    /// <summary>Whether a song from a playable source is listed: the listener's settings allow it and it plays in full.</summary>
    private bool IsListable(Song song, EffectiveProviderPolicySnapshot? policy) =>
        policy?.Includes(song) != false && unplayableSongs?.Contains(song) != true;

    private IReadOnlyList<string> StoredStreamingOrder(EffectiveProviderPolicySnapshot? policy)
    {
        var definition = ProviderOrderPolicyCatalog.Find(ProviderCapabilityKind.Streaming)!;
        var order = policy?.GetProviderOrder(ProviderCapabilityKind.Streaming) ??
            (configuration?[definition.SettingKey] ?? configuration?[definition.BootstrapKey] ?? definition.DefaultValue)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var available = ResolveProviderOrder(ProviderCapabilityKind.Streaming, policy);
        return order.Select(NormalizeProvider).Select(registry.ResolveProviderId)
            .Where(id => available.Contains(id, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).ToArray();
    }

    private async Task<bool> TryResolvePlaybackAvailabilityAsync(ProviderRoutePlan<IProviderStreamingCapability> plan,
        IReadOnlyList<string> storedOrder, ProviderExternalResourceId source, string exactMissKey,
        EffectiveProviderPolicySnapshot? effectivePolicy, ProviderAudioQuality quality, TimeSpan? lookupBudget = null,
        int atOnce = SourceLookupsAtOnce, Func<Task<bool>>? name = null)
    {
        if (identities is not { } known || !plan.Request.Policy.AllowFallback || !plan.Request.Policy.AllowManagedDownloads) return false;
        var resolvingProviders = storedOrder.Concat(plan.Request.ProviderPriority.Where(id => id == "monochrome")).Distinct(StringComparer.Ordinal).Where(id => plan.Request.ProviderPriority.Contains(id, StringComparer.Ordinal) &&
            plan.Decision.Candidates.Any(item => item.ProviderId == id && item.ReasonCode == "verified-identity-required") &&
            registry.TryGetCapability<IProviderStreamingCapability>(id, ProviderCapabilityKind.Streaming, out var implementation) &&
            implementation is IProviderRecordingStreamingCapability { SupportsRecordingAvailability: true }).ToArray();
        if (resolvingProviders.Length == 0) return false;
        var request = plan.Request;
        var policy = request.Policy;
        var clock = timeProvider ?? TimeProvider.System;
        var deadline = clock.GetUtcNow().Add(lookupBudget ?? TimeSpan.FromSeconds(10));
        if (request.Deadline < deadline) deadline = request.Deadline;
        // The sources share one time limit. One whose last lookup failed is asked after the others, so a source that is down
        // doesn't use up their time, and is still asked when they don't have the song.
        var lookups = (await Task.WhenAll(resolvingProviders.Select(PrepareAsync))).OfType<PreparedLookup>()
            .OrderBy(lookup => lookup.FailedLast).Select(lookup => lookup.Ask).ToArray();
        var found = await PlaybackStartRace.FirstFoundAsync(lookups, atOnce, SourceLookupHeadStart, clock, request.CancellationToken);
        if (found && applicationCache?.IsEnabled == true) await applicationCache.DeleteAsync(exactMissKey);
        return found;

        // Whether this listener may use the source, and what is known about the song: read without asking the source anything,
        // unless the play can name a song nothing is known about yet.
        async Task<PreparedLookup?> PrepareAsync(string provider)
        {
            request.CancellationToken.ThrowIfCancellationRequested();
            var authorization = await router.PlanAsync<IProviderStreamingCapability>(new(
                request.Capability, request.Actor,
                new(policy.Quality, policy.ExplicitContent, policy.AllowFallback, policy.AllowSharedAccount,
                    policy.AllowManagedDownloads, [provider]),
                request.OperationId, request.CorrelationId, request.Deadline, [provider], request.ProviderStates.Values,
                sourceTrackId: null, idempotencyKey: request.IdempotencyKey, cancellationToken: request.CancellationToken));
            var candidate = authorization.Candidates.SingleOrDefault();
            if (candidate?.Implementation is not IProviderRecordingStreamingCapability { SupportsRecordingAvailability: true }) return null;
            var evidence = await known.GetRecordingAvailabilityAsync(candidate.Context, ProtocolItemId(source), request.CancellationToken);
            // A song only ever listed, on an album's page say, at a source that cannot play it was never remembered, and
            // a source that finds songs by what they are has nothing to look for until it is.
            if (evidence == null && name != null && await name())
                evidence = await known.GetRecordingAvailabilityAsync(candidate.Context, ProtocolItemId(source), request.CancellationToken);
            if (evidence == null || effectivePolicy?.Includes(evidence.ExplicitContentLyrics) == false ||
                !Guid.TryParse(evidence.SampleId, out var recordingId)) return null;
            var keyMaterial = JsonSerializer.Serialize(new
            {
                request.Actor,
                recordingId,
                provider,
                quality,
                candidate.Context.Account?.AccountId,
                candidate.Context.Account?.Revision,
                policy,
                States = request.ProviderStates.Values,
                Order = request.ProviderPriority,
                effectivePolicy?.PreferenceRevision,
                effectivePolicy?.Preferences,
                effectivePolicy?.AudioQuality
            });
            var key = "playback:availability:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyMaterial)));
            var failedLast = applicationCache?.IsEnabled == true && await applicationCache.GetStringAsync(key) == LookupFailed;
            return new(AskAsync, failedLast);

            async Task<bool> AskAsync()
            {
                if (clock.GetUtcNow() >= deadline) return false;
                var pending = availabilityLookups.GetOrAdd(key, _ => new(() => ResolveAndLinkAsync(candidate, evidence, recordingId, provider, key)));
                var task = pending.Value;
                _ = task.ContinueWith(_ => availabilityLookups.TryRemove(new KeyValuePair<string, Lazy<Task<bool>>>(key, pending)),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                try { return await task.WaitAsync(request.CancellationToken); }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    logger?.LogDebug("A playback lookup failed at {Provider} ({ErrorType})", provider, error.GetType().Name);
                    return false;
                }
            }
        }

        async Task<bool> ResolveAndLinkAsync(ProviderRouteCandidate<IProviderStreamingCapability> authorized,
            ProviderRecordingAvailabilityRequest recording, Guid id, string provider, string missKey)
        {
            var context = authorized.Context;
            var target = new ProviderTrackIdentityTarget(provider, catalog: request.ProviderStates.GetValueOrDefault(provider)?.TrackCatalog);
            if (await known.ResolveTargetAsync(context, id, target, context.CancellationToken) != null) return true;
            if (applicationCache?.IsEnabled == true && await applicationCache.GetStringAsync(missKey) == NotThere) return false;
            var remaining = deadline - clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero) return false;
            using var timeout = new CancellationTokenSource(remaining, clock);
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, timeout.Token);
            var execution = new ProviderExecutionContext(context.Actor, context.ProviderId, context.Account, context.Policy,
                context.OperationId, context.CorrelationId, deadline, bounded.Token, context.IdempotencyKey);
            var miss = LookupFailed;
            try
            {
                var outcome = await ((IProviderRecordingStreamingCapability)authorized.Implementation)
                    .ResolveRecordingAsync(execution, recording, quality).WaitAsync(bounded.Token);
                bounded.Token.ThrowIfCancellationRequested();
                if (outcome.IsSuccess || outcome.Error!.Kind == ProviderErrorKind.NotFound) miss = NotThere;
                if (outcome.IsSuccess && outcome.RequireValue().TrackId is { } track &&
                    track.ProviderId == provider && track.ResourceKind == ProviderResourceKind.Track && track.Catalog == target.Catalog)
                {
                    // Recheck manual authority after the external operation before persisting its result.
                    if (await known.GetRecordingAvailabilityAsync(execution, ProtocolItemId(source), bounded.Token) == null) return false;
                    var linked = await known.LinkAsync(execution, new(id, track,
                        execution.Account == null ? ProviderIdentityScope.Catalog : ProviderIdentityScope.Account,
                        ProviderIdentityVerification.Verified, "availability", 1), bounded.Token);
                    if (linked.Status is TrackIdentityLinkStatus.Created or TrackIdentityLinkStatus.AlreadyLinked)
                    {
                        if (applicationCache?.IsEnabled == true) await applicationCache.DeleteAsync(missKey);
                        return true;
                    }
                }
            }
            catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested) { }
            catch (TimeoutException) { }
            catch (HttpRequestException) { }
            context.CancellationToken.ThrowIfCancellationRequested();
            if (lookupBudget == null && applicationCache?.IsEnabled == true) await applicationCache.SetStringAsync(missKey, miss, ExactRouteMissTtl);
            return false;
        }
    }
}
