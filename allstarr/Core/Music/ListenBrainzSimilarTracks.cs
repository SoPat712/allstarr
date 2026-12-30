using allstarr.Core.ListeningHistory;
using allstarr.Core.Identity;
using allstarr.Core.Caching;
using System.Text.Json;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Models.Settings;
using Microsoft.Extensions.Options;

namespace allstarr.Core.Music;

/// <summary>
/// Optional public ListenBrainz suggestions: similar recordings for an already-known recording and tag radio for a
/// tag. Never discovers or writes identity. Reads are anonymous; a listener's own ListenBrainz token goes with them
/// when one is connected, since ListenBrainz is closing anonymous access to some endpoints.
/// </summary>
public sealed class ListenBrainzSimilarTracks(
    IHttpClientFactory clients,
    ITrackIdentityService identities,
    IApplicationCache cache,
    ILogger<ListenBrainzSimilarTracks> logger,
    IOptions<PlaybackSettings>? playback = null,
    IScopedRecommendationAccountAccessor? accounts = null)
{
    private const string Algorithm = "session_based_days_7500_session_300_contribution_5_threshold_15_limit_50_skip_30_top_n_listeners_1000";
    private static readonly TimeSpan RequestInterval = TimeSpan.FromMilliseconds(250);
    private readonly PlaybackSettings _playback = playback?.Value ?? new();
    private readonly SemaphoreSlim _pace = new(1, 1);
    private DateTimeOffset _lastRequestAt = DateTimeOffset.MinValue;

    internal bool Enabled => _playback.ListenBrainzSimilarEnabled;

    public async Task<IReadOnlyList<SimilarTrackSuggestion>> FindAsync(ProtocolExecutionContext context, string publicId,
        int limit, CancellationToken cancellationToken) =>
        (await FindWithStateAsync(context, publicId, limit, cancellationToken)).Suggestions;

    internal async Task<(IReadOnlyList<SimilarTrackSuggestion> Suggestions, string State)> FindWithStateAsync(
        ProtocolExecutionContext context, string publicId, int limit, CancellationToken cancellationToken)
    {
        if (!_playback.ListenBrainzSimilarEnabled) return ([], "disabled");
        cancellationToken.ThrowIfCancellationRequested();
        if (context.Actor == null || limit <= 0 || string.IsNullOrWhiteSpace(publicId)) return ([], "invalid-seed");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var identity = await identities.ResolveRecordingAsync(context.Actor, publicId, deadline.Token);
            if (!Guid.TryParse(identity?.MusicBrainzRecordingId, out var mbid)) return ([], "no-recording-id");
            var key = $"music:listenbrainz:similar:{mbid:D}";
            var cached = await cache.GetAsync<SimilarTrackSuggestion[]>(key);
            if (cached != null) return (cached.Take(Math.Min(limit, 50)).ToArray(), cached.Length > 0 ? "ok" : "empty");
            using var document = await GetAsync(context,
                $"https://labs.api.listenbrainz.org/similar-recordings/json?algorithm={Algorithm}&recording_mbids={mbid:D}", deadline.Token);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return ([], "unavailable");
            var seen = new HashSet<Guid> { mbid };
            var result = new List<SimilarTrackSuggestion>();
            foreach (var row in document.RootElement.EnumerateArray())
            {
                if (!Guid.TryParse(Text(row, "reference_mbid"), out var reference) || reference != mbid ||
                    !Guid.TryParse(Text(row, "recording_mbid"), out var recording) || !seen.Add(recording)) continue;
                var artist = Text(row, "artist_credit_name");
                var title = Text(row, "recording_name");
                if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title)) continue;
                result.Add(new(artist, title));
                if (result.Count == 50) break;
            }
            await cache.SetAsync(key, result.ToArray(), TimeSpan.FromMinutes(15));
            return (result.Take(limit).ToArray(), result.Count > 0 ? "ok" : "empty");
        }
        catch (PublicSourceException error) { return ([], error.State); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return ([], "timeout"); }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug("ListenBrainz similar recordings were unavailable ({ExceptionType})", error.GetType().Name);
            return ([], "unavailable");
        }
    }

    /// <summary>
    /// Recordings ListenBrainz's tag radio finds for a tag, named through one batched metadata read. The tag radio
    /// answers recording ids only.
    /// </summary>
    internal async Task<(IReadOnlyList<SimilarTrackSuggestion> Suggestions, string State)> TagTracksAsync(
        ProtocolExecutionContext? context, string tag, CancellationToken cancellationToken)
    {
        if (!_playback.ListenBrainzSimilarEnabled) return ([], "disabled");
        if (string.IsNullOrWhiteSpace(tag)) return ([], "invalid-seed");
        var key = "music:listenbrainz:tag:" + tag.Trim().ToLowerInvariant();
        if (await cache.GetAsync<SimilarTrackSuggestion[]>(key) is { } cached) return (cached, cached.Length > 0 ? "ok" : "empty");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var radio = await GetAsync(context, "https://api.listenbrainz.org/1/lb-radio/tags?operator=or&pop_begin=0&pop_end=100&count=50&tag=" +
                Uri.EscapeDataString(tag.Trim()), deadline.Token);
            var ids = radio.RootElement.ValueKind != JsonValueKind.Array ? [] : radio.RootElement.EnumerateArray()
                .Select(row => Guid.TryParse(Text(row, "recording_mbid"), out var id) ? id : Guid.Empty)
                .Where(id => id != Guid.Empty).Distinct().Take(50).ToArray();
            var result = new List<SimilarTrackSuggestion>();
            if (ids.Length > 0)
            {
                using var metadata = await GetAsync(context, "https://api.listenbrainz.org/1/metadata/recording/?inc=artist&recording_mbids=" +
                    string.Join(',', ids.Select(id => id.ToString("D"))), deadline.Token);
                foreach (var id in ids)
                {
                    if (metadata.RootElement.ValueKind != JsonValueKind.Object ||
                        !metadata.RootElement.TryGetProperty(id.ToString("D"), out var row) || row.ValueKind != JsonValueKind.Object) continue;
                    var title = row.TryGetProperty("recording", out var recording) ? Text(recording, "name") : null;
                    var artist = row.TryGetProperty("artist", out var credit) ? Text(credit, "name") : null;
                    if (!string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(artist)) result.Add(new(artist, title));
                }
            }
            await cache.SetAsync(key, result.ToArray(), TimeSpan.FromHours(6));
            return (result, result.Count > 0 ? "ok" : "empty");
        }
        catch (PublicSourceException error) { return ([], error.State); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return ([], "timeout"); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogDebug("ListenBrainz tag radio was unavailable ({ExceptionType})", error.GetType().Name);
            return ([], "unavailable");
        }
    }

    private async Task<JsonDocument> GetAsync(ProtocolExecutionContext? context, string url, CancellationToken token)
    {
        var listenerToken = await ListenerTokenAsync(context, token);
        await PaceAsync(token);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(AppIdentity.ContactUserAgent);
        if (listenerToken != null) request.Headers.TryAddWithoutValidation("Authorization", "Token " + listenerToken);
        using var client = clients.CreateClient(nameof(ListenBrainzSimilarTracks));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            throw new PublicSourceException("token-required", "ListenBrainz asks for a user token for this read.");
        if ((int)response.StatusCode == 429) throw new PublicSourceException("rate-limited", "ListenBrainz is limiting requests.");
        if (!response.IsSuccessStatusCode) throw new PublicSourceException("unavailable", $"ListenBrainz answered HTTP {(int)response.StatusCode}.");
        await response.Content.LoadIntoBufferAsync(512 * 1024, token);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
    }

    private async Task<string?> ListenerTokenAsync(ProtocolExecutionContext? context, CancellationToken token)
    {
        if (accounts == null || context?.Actor?.EffectiveUserId is not { } owner) return null;
        var scope = new IntelligenceScope(owner, context.Protocol.ToString().ToLowerInvariant(), context.BackendInstanceId);
        try
        {
            if (!await accounts.HasAccountAsync(scope, "listenbrainz", token)) return null;
            return await accounts.UseAsync(scope, "listenbrainz", (secret, _) => Task.FromResult(
                secret.ValueKind == JsonValueKind.Object ? secret.EnumerateObject()
                    .FirstOrDefault(item => item.Name.Equals("token", StringComparison.OrdinalIgnoreCase)).Value is { ValueKind: JsonValueKind.String } value &&
                    value.GetString()?.Trim() is { Length: > 0 } text ? text : null : null), token);
        }
        catch (Exception error) when (error is KeyNotFoundException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }

    // ListenBrainz asks clients to keep to a few requests per second.
    private async Task PaceAsync(CancellationToken token)
    {
        await _pace.WaitAsync(token);
        try
        {
            var delay = RequestInterval - (DateTimeOffset.UtcNow - _lastRequestAt);
            if (delay > TimeSpan.Zero) await Task.Delay(delay, token);
            _lastRequestAt = DateTimeOffset.UtcNow;
        }
        finally { _pace.Release(); }
    }

    private static string? Text(JsonElement row, string property) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}
