using allstarr.Providers.Apple;
using allstarr.Services.Common;
using allstarr.Core.Caching;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Identity;
using allstarr.Core.Operations;
using allstarr.Core.Settings;
using Microsoft.Extensions.Options;

namespace allstarr.Core.Matching;

public sealed record CrossProviderLinkCandidate(
    string ProviderId, string ExternalId, bool Verified, double Confidence, string Method)
{
    public ProviderExternalResourceId Id => new(ProviderId, ProviderResourceKind.Track, ExternalId);
}

public interface ICrossProviderLinkResolver
{
    Task<IReadOnlyList<CrossProviderLinkCandidate>> ResolveAsync(ExternalTrackMatchSnapshot recording,
        IReadOnlyList<ProviderExternalResourceId> verifiedIdentities, ProviderActorContext actor,
        string correlationId, CancellationToken cancellationToken);
}

public sealed class CrossProviderLinkResolver(
    IProviderRegistry registry, IEffectiveProviderPolicyResolver policies, TrackMatchDecisionEngine scorer,
    IApplicationCache cache, IOptions<OdesliSettings> settings, IPlatformClock clock,
    OdesliService? odesli = null, ProviderAccountResolver? accounts = null,
    ApplicationCacheRequestCoalescer? coalescer = null) : ICrossProviderLinkResolver
{
    private readonly ApplicationCacheRequestCoalescer _coalescer = coalescer ?? new(new ApplicationCacheActivityMetrics());

    public async Task<IReadOnlyList<CrossProviderLinkCandidate>> ResolveAsync(ExternalTrackMatchSnapshot recording,
        IReadOnlyList<ProviderExternalResourceId> verifiedIdentities, ProviderActorContext actor,
        string correlationId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Exact ISRC lookups and searches at the listener's own services need no outside help; only the Odesli step is optional.
        if (actor.EffectiveUserId is not { } userId) return [];
        var policy = await policies.ResolveForUserAsync(userId, cancellationToken);
        if (!policy.IsAutomatic(recording.ProviderId)) return [];
        var allowMusicBrainz = policy.IsAutomatic("musicbrainz");
        var disabled = policy.DisabledProviders.Select(AppleMusicClient.NormalizeProviderId).ToHashSet(StringComparer.Ordinal);
        // Only services that can play the song for this listener are worth a link, which keeps each lookup to a few calls.
        var playable = policy.GetProviderOrder(ProviderCapabilityKind.Streaming)
            .Select(AppleMusicClient.NormalizeProviderId).ToHashSet(StringComparer.Ordinal);
        var order = policy.GetProviderOrder(ProviderCapabilityKind.Metadata)
            .Select(AppleMusicClient.NormalizeProviderId)
            .Where(id => !disabled.Contains(id) && policy.IsAutomatic(id) && playable.Contains(id))
            .Distinct(StringComparer.Ordinal).Take(32).ToArray();
        var known = verifiedIdentities.Select(item => AppleMusicClient.NormalizeProviderId(item.ProviderId))
            .Append(AppleMusicClient.NormalizeProviderId(recording.ProviderId)).ToHashSet(StringComparer.Ordinal);
        var results = new List<CrossProviderLinkCandidate>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        // A source without an ISRC, such as a ListenBrainz play, borrows the one a linked service reports, so the missing
        // services can be asked for that exact recording instead of only searched by title.
        if (string.IsNullOrWhiteSpace(recording.Isrc) && order.Any(id => !known.Contains(id)) &&
            await LinkedIsrcAsync(verifiedIdentities, actor, correlationId, order, timeout.Token) is { } borrowed)
            recording = recording with { Isrc = borrowed };
        var lookup = new Lookup(recording, verifiedIdentities, actor, userId, correlationId, order, allowMusicBrainz, timeout.Token);
        foreach (var providerId in order.Where(id => !known.Contains(id)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested) break;
            if (MetadataSource(providerId, need => need != ProviderAccountRequirement.Required || accounts != null) is not var (descriptor, metadata))
                continue;
            try
            {
                results.AddRange(await FindAsync(lookup, providerId, descriptor, metadata));
            }
            catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Optional metadata cannot prevent other configured sources from resolving links.
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return results;
    }

    // One recording's lookup at every service without a link; the link service is asked once for all of them.
    private sealed class Lookup(ExternalTrackMatchSnapshot recording, IReadOnlyList<ProviderExternalResourceId> verifiedIdentities,
        ProviderActorContext actor, Guid userId, string correlationId, string[] order, bool allowMusicBrainz, CancellationToken token)
    {
        public ExternalTrackMatchSnapshot Recording => recording;
        public IReadOnlyList<ProviderExternalResourceId> VerifiedIdentities => verifiedIdentities;
        public ProviderActorContext Actor => actor;
        public Guid UserId => userId;
        public string CorrelationId => correlationId;
        public string[] Order => order;
        public bool AllowMusicBrainz => allowMusicBrainz;
        public CancellationToken Token => token;
        public IReadOnlyDictionary<string, string>? OptionalLinks { get; set; }
    }

    private (ProviderCapabilityDescriptor Descriptor, IProviderMetadataCapability Metadata)? MetadataSource(string providerId,
        Func<ProviderAccountRequirement, bool> usable)
    {
        var descriptor = registry.Providers.FirstOrDefault(item => item.Id == providerId)?.Capabilities
            .FirstOrDefault(item => item.Capability == ProviderCapabilityKind.Metadata);
        return descriptor is { HasUsableImplementation: true } && usable(descriptor.AccountRequirement) &&
            registry.TryGetCapability<IProviderMetadataCapability>(providerId, ProviderCapabilityKind.Metadata, out var metadata) && metadata != null
            ? (descriptor, metadata) : null;
    }

    private async Task<IReadOnlyList<CrossProviderLinkCandidate>> FindAsync(Lookup lookup, string providerId,
        ProviderCapabilityDescriptor descriptor, IProviderMetadataCapability metadata)
    {
        var recording = lookup.Recording;
        var account = descriptor.AccountRequirement == ProviderAccountRequirement.None ? null
            : await AccountAsync(providerId, descriptor, lookup.Actor, lookup.UserId, lookup.Token);
        if (descriptor.AccountRequirement == ProviderAccountRequirement.Required && account == null) return [];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lookup.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var context = new ProviderExecutionContext(lookup.Actor, providerId, account,
            new(new(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true),
                ProviderExplicitContentPolicy.Allow, false, true, false, lookup.Order),
            "cross-provider-evidence", lookup.CorrelationId, clock.UtcNow.AddSeconds(10), deadline.Token);
        // The names are part of the key: another one would read every recording's links again.
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            recording.Title,
            recording.Artist,
            recording.Album,
            recording.AlbumArtist,
            recording.DurationMilliseconds,
            recording.Isrc,
            recording.IsExplicit,
            userId = lookup.UserId,
            allowMusicBrainz = lookup.AllowMusicBrainz,
            account = account?.AccountId,
            revision = account?.Revision,
            version = TrackMatchDecisionEngine.AlgorithmVersion
        }))));
        var key = $"cross-links:v2:{providerId}:{digest}";
        return await cache.GetAsync<List<CrossProviderLinkCandidate>>(key) ??
            await _coalescer.RunAsync(key, () => SearchAsync(lookup, key, metadata, context), lookup.Token);
    }

    private async Task<List<CrossProviderLinkCandidate>> SearchAsync(Lookup lookup, string key, IProviderMetadataCapability metadata,
        ProviderExecutionContext context)
    {
        var (recording, providerId, token) = (lookup.Recording, context.ProviderId, context.CancellationToken);
        var tracks = new List<ProviderTrackMetadata>();
        var transient = false;
        if (!string.IsNullOrWhiteSpace(recording.Isrc))
        {
            var exact = await metadata.LookupByIsrcAsync(context, new(recording.Isrc)).WaitAsync(token);
            transient |= IsTransient(exact.Error);
            if (exact.IsSuccess) tracks.Add(exact.RequireValue());
            else if (exact.Error?.Kind is ProviderErrorKind.NotSupported or ProviderErrorKind.CapabilityUnavailable)
            {
                var search = await metadata.SearchTracksAsync(context, new(recording.Isrc, new(10))).WaitAsync(token);
                transient |= IsTransient(search.Error);
                if (search.IsSuccess) tracks.AddRange(search.RequireValue().Items);
            }
        }
        var exactMatch = tracks.FirstOrDefault(track => track.Id.ProviderId == providerId &&
            FuzzyMatcher.IdentifiersEqual(recording.Isrc, track.Isrc));
        if (exactMatch != null)
        {
            var exactResult = new List<CrossProviderLinkCandidate> { new(providerId, exactMatch.Id.Value, true, 0.99, "isrc-lookup") };
            await cache.SetAsync(key, exactResult, TimeSpan.FromDays(7));
            return exactResult;
        }
        if (!string.IsNullOrWhiteSpace(recording.Title) && !string.IsNullOrWhiteSpace(recording.Artist))
        {
            var query = (recording.Title + " " + recording.Artist);
            if (query.Length > 500) query = query[..500];
            var search = await metadata.SearchTracksAsync(context, new(query, new(10))).WaitAsync(token);
            transient |= IsTransient(search.Error);
            if (search.IsSuccess) tracks.AddRange(search.RequireValue().Items);
        }
        List<CrossProviderLinkCandidate> Scored() => Score(recording, tracks.Where(track => track.Id.ProviderId == providerId)
            .DistinctBy(track => track.Id).Take(20).ToArray(), lookup.UserId);
        var found = Scored();
        if (!found.Any(item => item.Verified))
        {
            var linked = await LinkedTrackAsync(lookup, metadata, context);
            transient |= linked.Transient;
            if (linked.Track != null)
            {
                tracks.Insert(0, linked.Track);
                found = Scored();
            }
        }
        if (!transient) await cache.SetAsync(key, found, found.Count == 0 ? TimeSpan.FromMinutes(15) : TimeSpan.FromDays(1));
        return found;
    }

    // When the searches found no sure copy, a link service may know it; its target must pass the same match rules.
    private async Task<(ProviderTrackMetadata? Track, bool Transient)> LinkedTrackAsync(Lookup lookup, IProviderMetadataCapability metadata,
        ProviderExecutionContext context)
    {
        if (odesli == null || !settings.Value.Enabled) return default;
        var recording = lookup.Recording;
        var url = lookup.VerifiedIdentities.Select(id => OdesliService.BuildTrackUrl(id.ProviderId, id.Value)).FirstOrDefault(url => url != null);
        if (url == null) return default;
        var transient = false;
        try
        {
            lookup.OptionalLinks ??= await odesli.GetTrackLinksAsync(url, lookup.Token, recording.Isrc,
                recording.Title, recording.Artist, lookup.AllowMusicBrainz);
        }
        catch (OdesliLookupException) { transient = true; }
        if (lookup.OptionalLinks?.TryGetValue(OdesliService.NormalizeProviderId(context.ProviderId), out var id) != true) return (null, transient);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lookup.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var linkContext = new ProviderExecutionContext(lookup.Actor, context.ProviderId, context.Account, context.Policy,
            context.OperationId, lookup.CorrelationId, clock.UtcNow.AddSeconds(10), deadline.Token);
        var track = await metadata.GetTrackAsync(linkContext, new(new(context.ProviderId, ProviderResourceKind.Track, id!))).WaitAsync(deadline.Token);
        return (track.IsSuccess ? track.RequireValue() : null, transient || IsTransient(track.Error));
    }

    private async Task<ProviderAccountContext?> AccountAsync(string providerId, ProviderCapabilityDescriptor descriptor, ProviderActorContext actor,
        Guid userId, CancellationToken cancellationToken)
    {
        if (accounts == null) return null;
        var principal = actor.BackendPrincipal;
        var resolved = await accounts.ResolveAsync(new(new(userId, principal?.BackendType ?? "allstarr",
            principal?.BackendInstanceId ?? "cross-links", principal?.PrincipalId ?? userId.ToString("N"),
            "", false), providerId, "metadata", AllowedScopes: descriptor.AllowedAccountScopes), cancellationToken);
        return resolved?.Account is { } saved
            ? new(saved.Id, saved.ProviderId, saved.Scope, saved.Revision, saved.Enabled, saved.OwnerUserId, resolved.Reason, saved.SecretReferenceId)
            : null;
    }

    private List<CrossProviderLinkCandidate> Score(ExternalTrackMatchSnapshot source, ProviderTrackMetadata[] tracks, Guid userId)
    {
        if (tracks.Length == 0) return [];
        if (string.IsNullOrWhiteSpace(source.Title) || string.IsNullOrWhiteSpace(source.Artist)) return [];
        var candidates = tracks.Select(track => new LocalTrackMatchCandidate(Guid.NewGuid(), null, "cross-links", null,
            track.Id.Value, null, track.Title, string.Join(", ", track.Artists.Select(artist => artist.Name)),
            track.AlbumTitle, track.AlbumArtist, (long?)track.Duration?.TotalMilliseconds, track.Isrc, null, track.IsExplicit,
            new Dictionary<string, string> { [track.Id.ProviderId] = track.Id.Value }, IsLocal: false)).ToArray();
        var decision = scorer.Decide(new(userId, "cross-links", null, 1, 1, new HashSet<string>()), source, candidates);
        return decision.Candidates.Select(score =>
        {
            var index = Array.FindIndex(candidates, candidate => candidate.LibraryTrackId == score.LibraryTrackId);
            var track = tracks[index];
            var verified = decision.State == TrackMatchReviewState.Accepted && decision.SelectedLibraryTrackId == score.LibraryTrackId;
            return new CrossProviderLinkCandidate(track.Id.ProviderId, track.Id.Value, verified, score.Confidence,
                verified && FuzzyMatcher.IdentifiersEqual(source.Isrc, track.Isrc) ? "isrc-lookup" : "cross-service-match");
        }).ToList();
    }

    private async Task<string?> LinkedIsrcAsync(IReadOnlyList<ProviderExternalResourceId> identities, ProviderActorContext actor,
        string correlationId, IReadOnlyList<string> order, CancellationToken token)
    {
        foreach (var identity in identities.Take(3))
        {
            var providerId = AppleMusicClient.NormalizeProviderId(identity.ProviderId);
            if (MetadataSource(providerId, need => need == ProviderAccountRequirement.None) is not var (_, metadata)) continue;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                var context = new ProviderExecutionContext(actor, providerId, null,
                    new(new(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true),
                        ProviderExplicitContentPolicy.Allow, false, true, false, order),
                    "cross-provider-evidence", correlationId, clock.UtcNow.AddSeconds(10), deadline.Token);
                var track = await metadata.GetTrackAsync(context, new(new(providerId, ProviderResourceKind.Track, identity.Value)))
                    .WaitAsync(deadline.Token);
                if (track.IsSuccess && track.RequireValue().Isrc is { Length: > 0 } isrc) return isrc;
            }
            catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested) { }
        }
        return null;
    }

    private static bool IsTransient(ProviderError? error) => error?.Kind is ProviderErrorKind.RateLimited or
        ProviderErrorKind.TransientFailure or ProviderErrorKind.Canceled;
}
