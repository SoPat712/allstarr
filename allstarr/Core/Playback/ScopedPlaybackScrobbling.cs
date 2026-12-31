using allstarr.Core.ListeningHistory;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Models.Settings;
using allstarr.Providers.Contracts;
using allstarr.Services.Jellyfin;
using Microsoft.Extensions.Options;

namespace allstarr.Core.Playback;

public enum PlaybackScrobbleDeliveryKind { NowPlaying, Completed }
public enum ScopedPlaybackScrobbleOutcome { Delivered, Ignored, Retrying, PermanentFailure }
public sealed record ScopedPlaybackScrobbleResult(
    ScopedPlaybackScrobbleOutcome Outcome,
    string? ProviderCode = null,
    string? SafeMessage = null,
    string DetailsJson = "{}",
    TimeSpan? RetryAfter = null,
    bool RequiresReauthentication = false)
{
    public static ScopedPlaybackScrobbleResult Delivered(string detailsJson = "{}") =>
        new(ScopedPlaybackScrobbleOutcome.Delivered, DetailsJson: detailsJson);
    public static ScopedPlaybackScrobbleResult Ignored(string? providerCode, string? safeMessage, string detailsJson) =>
        new(ScopedPlaybackScrobbleOutcome.Ignored, providerCode, safeMessage, detailsJson);
    public static ScopedPlaybackScrobbleResult Retrying(string? providerCode, string safeMessage,
        TimeSpan? retryAfter = null, string detailsJson = "{}") =>
        new(ScopedPlaybackScrobbleOutcome.Retrying, providerCode, safeMessage, detailsJson, retryAfter);
    public static ScopedPlaybackScrobbleResult Permanent(string? providerCode, string safeMessage,
        bool requiresReauthentication = false, string detailsJson = "{}") =>
        new(ScopedPlaybackScrobbleOutcome.PermanentFailure, providerCode, safeMessage, detailsJson,
            RequiresReauthentication: requiresReauthentication);
}
public sealed class ScopedPlaybackScrobbleDeliveryException(
    string code, string safeMessage, bool retryable, TimeSpan? retryAfter = null) : Exception(safeMessage)
{
    public string Code { get; } = code;
    public bool Retryable { get; } = retryable;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
public sealed record ScopedPlaybackTrack(string Title, string Artist, string? Album, long? DurationMilliseconds,
    string? AlbumArtist = null, string? RecordingMusicBrainzId = null, int? TrackNumber = null,
    bool ChosenByUser = true, string? ClientClass = null, string? DeviceClass = null, string? Isrc = null);
public interface IExactScopePlaybackScrobbleTarget
{
    string ProviderId { get; }
    Task<bool> IsConfiguredAsync(IntelligenceScope scope, CancellationToken cancellationToken);
    Task<ScopedPlaybackScrobbleResult> DeliverAsync(IntelligenceScope scope, PlaybackTransition transition, ScopedPlaybackTrack track,
        long? positionTicks, DateTimeOffset observedAt, string signalKey, CancellationToken cancellationToken);
}

public sealed class ScopedPlaybackScrobbleDelivery(IDbContextFactory<AllstarrDbContext> factory,
    IEnumerable<IExactScopePlaybackScrobbleTarget> targets,
    IPlaybackDeliveryCheckpointStore checkpoints,
    IPlaybackTrackResolver trackResolver,
    PlaybackDeliveryActivityStore? activity = null,
    ILogger<ScopedPlaybackScrobbleDelivery>? logger = null,
    IOptions<ScrobblingSettings>? scrobbling = null) : IScopedPlaybackScrobbleDelivery
{
    private static readonly TimeSpan JustPlayed = TimeSpan.FromMinutes(30);

    public async Task DeliverAsync(PlaybackSignalPayload payload, CancellationToken cancellationToken)
    {
        // With local scrobbling off, songs from the server's own library are left to its scrobbler
        // (for example Jellyfin's Last.fm or ListenBrainz plugin), so each play counts once.
        if (scrobbling?.Value.LocalTracksEnabled == false && payload.SourceKind == "protocol" &&
            !JellyfinItemIdComparer.IsExternalId(payload.ItemId))
        {
            await IgnoreLocalLibraryScrobbleAsync(payload, cancellationToken);
            return;
        }
        if (await SyntheticActivityPolicy.IsExcludedAsync(factory, payload, cancellationToken)) return;
        var timer = Stopwatch.StartNew();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var occurrenceKey = payload.OccurrenceKey ?? payload.SignalKey;
        if (await ListenAsync(db, payload, occurrenceKey, cancellationToken) is not var (track, occurredAt)) return;
        if (payload.Transition is PlaybackTransition.Progress or PlaybackTransition.Stop or PlaybackTransition.InferredStop &&
            !EligibleForCompletedScrobble(track.DurationMilliseconds, payload.PositionTicks)) return;
        var kind = payload.Transition is PlaybackTransition.Start or PlaybackTransition.InferredStart
            ? PlaybackScrobbleDeliveryKind.NowPlaying
            : PlaybackScrobbleDeliveryKind.Completed;
        var delivery = new Delivery(payload, occurrenceKey, CheckpointKey(payload), kind, track, occurredAt);
        foreach (var target in targets) await SendAsync(db, delivery, target, cancellationToken);
        if (delivery.Delivered) activity?.MarkDelivered(payload.Scope.OwnerUserId, payload.ItemId, payload.DeviceId);
        if (delivery.ProviderIds.Count > 0) await RecordActivityAsync(db, delivery, timer, cancellationToken);
        if (delivery.RetryableFailure != null) ExceptionDispatchInfo.Capture(delivery.RetryableFailure).Throw();
        if (delivery.PermanentFailure != null) ExceptionDispatchInfo.Capture(delivery.PermanentFailure).Throw();
    }

    /// <summary>One listen on its way to every target, and what each of them answered.</summary>
    private sealed record Delivery(PlaybackSignalPayload Payload, string OccurrenceKey, string CheckpointKey,
        PlaybackScrobbleDeliveryKind Kind, ScopedPlaybackTrack Track, DateTimeOffset OccurredAt)
    {
        public bool Completion => Kind == PlaybackScrobbleDeliveryKind.Completed;
        public ScopedPlaybackScrobbleDeliveryException? PermanentFailure { get; set; }
        public ScopedPlaybackScrobbleDeliveryException? RetryableFailure { get; set; }
        public bool Delivered { get; set; }
        public HashSet<string> ProviderIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int DeliveredCount { get; set; }
        public int IgnoredCount { get; set; }
        public int RetryingCount { get; set; }
        public int FailedCount { get; set; }
        public int CheckpointedCount { get; set; }

        public void Count(ScopedPlaybackScrobbleResult result)
        {
            switch (result.Outcome)
            {
                case ScopedPlaybackScrobbleOutcome.Delivered:
                    Delivered |= Completion;
                    DeliveredCount++;
                    break;
                case ScopedPlaybackScrobbleOutcome.Ignored:
                    Delivered |= Completion;
                    IgnoredCount++;
                    break;
                case ScopedPlaybackScrobbleOutcome.Retrying:
                    RetryingCount++;
                    RetryableFailure ??= new("playback_scrobble_retrying",
                        result.SafeMessage ?? "The scoped scrobble target asked Allstarr to retry.", true,
                        result.RetryAfter);
                    break;
                case ScopedPlaybackScrobbleOutcome.PermanentFailure:
                    FailedCount++;
                    PermanentFailure ??= new(result.RequiresReauthentication
                            ? "playback_scrobble_unauthorized"
                            : "playback_scrobble_rejected",
                        result.SafeMessage ?? "The scoped scrobble target rejected this listen.", false);
                    break;
            }
        }
    }

    // What to send: the submission saved by an earlier attempt, or the recorded play with the player's details where it has none.
    private async Task<(ScopedPlaybackTrack Track, DateTimeOffset OccurredAt)?> ListenAsync(AllstarrDbContext db, PlaybackSignalPayload payload,
        string occurrenceKey, CancellationToken cancellationToken)
    {
        var occurrence = await db.ListeningEvents.AsNoTracking().SingleOrDefaultAsync(item =>
            item.OwnerUserId == payload.Scope.OwnerUserId &&
            item.Protocol == payload.Scope.Protocol && item.BackendInstanceId == payload.Scope.BackendInstanceId &&
            item.OccurrenceKey == occurrenceKey, cancellationToken);
        var savedJson = await db.PlaybackDeliveryCheckpoints.AsNoTracking().Where(x =>
            x.OwnerUserId == payload.Scope.OwnerUserId && x.SignalKey == CheckpointKey(payload) && x.SubmissionJson != null)
            .Select(x => x.SubmissionJson).FirstOrDefaultAsync(cancellationToken);
        var saved = savedJson == null ? null : JsonSerializer.Deserialize<PlaybackScrobbleSubmission>(savedJson);
        var item = saved != null ? null : occurrence == null || string.IsNullOrWhiteSpace(occurrence.Title) || string.IsNullOrWhiteSpace(occurrence.Artist)
            ? payload.SubmittedTrack ?? await trackResolver.ResolveAsync(payload, cancellationToken)
            : null;
        var title = saved?.Track.Title ?? (string.IsNullOrWhiteSpace(occurrence?.Title) ? item?.Title : occurrence.Title);
        var artist = saved?.Track.Artist ?? (string.IsNullOrWhiteSpace(occurrence?.Artist) ? item?.Artist : occurrence.Artist);
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist)) return null;
        var track = saved?.Track ?? new ScopedPlaybackTrack(title, artist, occurrence?.Album ?? item?.Album,
            occurrence?.DurationMilliseconds ?? item?.DurationMilliseconds,
            occurrence?.AlbumArtist ?? item?.AlbumArtist,
            occurrence?.RecordingMusicBrainzId ?? item?.RecordingMusicBrainzId,
            occurrence?.TrackNumber ?? item?.TrackNumber,
            occurrence?.ChosenByUser ?? true,
            occurrence?.ClientClass ?? payload.ClientClass,
            occurrence?.DeviceClass ?? payload.DeviceClass, occurrence?.Isrc ?? item?.Isrc);
        return (track, saved?.OccurredAt ?? occurrence?.ListenedAt ?? occurrence?.StartedAt ?? OriginalStart(payload));
    }

    private async Task SendAsync(AllstarrDbContext db, Delivery delivery, IExactScopePlaybackScrobbleTarget target, CancellationToken cancellationToken)
    {
        // A listen somebody just made goes ahead of background requests to the same service; an old one waits like they do.
        using var ahead = DateTimeOffset.UtcNow - delivery.OccurredAt < JustPlayed ? ProviderRequestPriority.SomebodyWaits() : null;
        try
        {
            ScopedPlaybackScrobbleResult result;
            if (target is IBoundPlaybackScrobbleTarget bound)
            {
                if (delivery.Payload.DestinationTargets != null && !delivery.Payload.DestinationTargets.Contains(target.ProviderId)) return;
                if (await db.PlaybackDeliveryCheckpoints.AnyAsync(x => x.OwnerUserId == delivery.Payload.Scope.OwnerUserId &&
                        x.SignalKey == delivery.CheckpointKey && x.TargetId == target.ProviderId && x.State == ScopedPlaybackScrobbleOutcome.Ignored &&
                        (x.ProviderCode == "listen-incomplete" || x.ProviderCode == "listen-not-completed" || x.ProviderCode == "dismissed"), cancellationToken)) return;
                if (await checkpoints.IsCompletedAsync(delivery.Payload.Scope.OwnerUserId, delivery.CheckpointKey, target.ProviderId, cancellationToken))
                {
                    delivery.ProviderIds.Add(target.ProviderId);
                    delivery.Delivered |= delivery.Completion;
                    delivery.CheckpointedCount++;
                    return;
                }
                var savedResult = await new BoundPlaybackScrobbleDelivery(factory, checkpoints)
                    .DeliverAsync(bound, delivery.Payload, delivery.Track, delivery.OccurredAt, cancellationToken);
                if (savedResult == null) return;
                result = savedResult;
                delivery.ProviderIds.Add(target.ProviderId);
            }
            else
            {
                if (!await target.IsConfiguredAsync(delivery.Payload.Scope, cancellationToken)) return;
                delivery.ProviderIds.Add(target.ProviderId);
                if (await checkpoints.IsCompletedAsync(delivery.Payload.Scope.OwnerUserId, delivery.CheckpointKey, target.ProviderId, cancellationToken))
                {
                    delivery.Delivered |= delivery.Completion;
                    delivery.CheckpointedCount++;
                    return;
                }
                result = await target.DeliverAsync(delivery.Payload.Scope, delivery.Payload.Transition, delivery.Track, delivery.Payload.PositionTicks,
                    delivery.OccurredAt, delivery.CheckpointKey, cancellationToken);
                result = EfPlaybackDeliveryCheckpointStore.ExpireNotice(delivery.Kind, result);
                await checkpoints.RecordAsync(delivery.Payload.Scope.OwnerUserId,
                    delivery.OccurrenceKey, delivery.CheckpointKey, delivery.Kind, target.ProviderId, result, cancellationToken);
            }
            delivery.Count(result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception) when (!delivery.Completion)
        {
            delivery.ProviderIds.Add(target.ProviderId);
            delivery.IgnoredCount++;
            await checkpoints.RecordAsync(delivery.Payload.Scope.OwnerUserId, delivery.OccurrenceKey, delivery.CheckpointKey, delivery.Kind, target.ProviderId,
                EfPlaybackDeliveryCheckpointStore.ExpireNotice(delivery.Kind,
                    ScopedPlaybackScrobbleResult.Permanent("notice-failed", "The now-playing notice could not be sent.")), cancellationToken);
        }
        catch (Exception) when (target is IBoundPlaybackScrobbleTarget)
        {
            delivery.ProviderIds.Add(target.ProviderId);
            delivery.RetryingCount++;
            delivery.RetryableFailure ??= new("playback_scrobble_retrying",
                "The saved destination outcome could not be recorded yet.", true);
        }
        catch (UnauthorizedAccessException)
        {
            await RecordFailureAsync(delivery, target, "playback_scrobble_unauthorized", ScopedPlaybackScrobbleResult.Permanent("unauthorized",
                "Reconnect the selected scrobble account and replace its expired or revoked credentials.", true), cancellationToken);
        }
        catch (InvalidOperationException)
        {
            await RecordFailureAsync(delivery, target, "playback_scrobble_account_incomplete", ScopedPlaybackScrobbleResult.Permanent("account-incomplete",
                "The selected scrobble account needs configuration."), cancellationToken);
        }
        catch (Exception)
        {
            await RecordFailureAsync(delivery, target, "playback_scrobble_retrying", ScopedPlaybackScrobbleResult.Retrying("transport-failure",
                "The scoped scrobble target could not be reached."), cancellationToken);
        }
    }

    private async Task RecordFailureAsync(Delivery delivery, IExactScopePlaybackScrobbleTarget target, string code,
        ScopedPlaybackScrobbleResult result, CancellationToken cancellationToken)
    {
        var retryable = result.Outcome == ScopedPlaybackScrobbleOutcome.Retrying;
        delivery.ProviderIds.Add(target.ProviderId);
        if (retryable) delivery.RetryingCount++;
        else delivery.FailedCount++;
        await checkpoints.RecordAsync(delivery.Payload.Scope.OwnerUserId, delivery.OccurrenceKey, delivery.CheckpointKey, delivery.Kind,
            target.ProviderId, result, cancellationToken);
        var failure = new ScopedPlaybackScrobbleDeliveryException(code, result.SafeMessage!, retryable);
        if (retryable) delivery.RetryableFailure ??= failure;
        else delivery.PermanentFailure ??= failure;
    }

    private async Task RecordActivityAsync(AllstarrDbContext db, Delivery delivery, Stopwatch timer, CancellationToken cancellationToken)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            var recordedProviderIds = delivery.ProviderIds
                .OrderBy(providerId => providerId, StringComparer.OrdinalIgnoreCase)
                .Take(16)
                .ToArray();
            var providerNames = recordedProviderIds.Select(providerId => providerId.ToLowerInvariant() switch
            {
                "lastfm" => "Last.fm",
                "listenbrainz" => "ListenBrainz",
                "multi-scrobbler" => "multi-scrobbler",
                "koito" => "Koito",
                _ => providerId
            }).ToArray();
            var reasonCode = delivery.RetryableFailure?.Code ?? delivery.PermanentFailure?.Code ??
                (delivery.IgnoredCount > 0 && delivery.DeliveredCount == 0
                    ? "playback_scrobble_ignored"
                    : delivery.CheckpointedCount > 0 && delivery.DeliveredCount == 0
                        ? "playback_scrobble_checkpointed"
                        : delivery.Completion ? "playback_scrobble_delivered" : "playback_now_playing_delivered");
            var outcome = delivery.RetryableFailure != null
                ? "retrying"
                : delivery.PermanentFailure != null
                    ? delivery.DeliveredCount + delivery.IgnoredCount + delivery.CheckpointedCount > 0 ? "partial-failure" : "failed"
                    : "success";
            var destination = string.Join(", ", providerNames);
            var message = outcome switch
            {
                "success" => $"Allstarr sent the listening update to {destination}.",
                "retrying" => $"Allstarr could not send the listening update to {destination} yet and will retry.",
                "partial-failure" => $"Allstarr could not send the listening update to every selected service ({destination}).",
                _ => $"Allstarr could not send the listening update to {destination}."
            };
            db.AuditEvents.Add(new AuditEventRecord
            {
                Id = Guid.CreateVersion7(),
                ActorUserId = delivery.Payload.Scope.OwnerUserId,
                Category = "scrobble",
                Action = delivery.Completion ? "delivered" : "now-playing",
                Outcome = outcome,
                CorrelationId = delivery.CheckpointKey,
                DetailsJson = JsonSerializer.Serialize(new
                {
                    providerIds = recordedProviderIds,
                    providerNames,
                    providerCount = delivery.ProviderIds.Count,
                    attemptedCount = delivery.DeliveredCount + delivery.IgnoredCount + delivery.RetryingCount + delivery.FailedCount,
                    deliveredCount = delivery.DeliveredCount,
                    ignoredCount = delivery.IgnoredCount,
                    retryingCount = delivery.RetryingCount,
                    failedCount = delivery.FailedCount,
                    checkpointedCount = delivery.CheckpointedCount,
                    durationMilliseconds = timer.ElapsedMilliseconds,
                    reasonCode,
                    transition = delivery.Payload.Transition.ToString(),
                    message
                }),
                CreatedAt = now
            });
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Completed scrobble delivery succeeded but its activity event could not be recorded");
        }
    }

    private async Task IgnoreLocalLibraryScrobbleAsync(PlaybackSignalPayload payload, CancellationToken cancellationToken)
    {
        var checkpointKey = CheckpointKey(payload);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var pending = await db.PlaybackDeliveryCheckpoints.Where(x =>
            x.OwnerUserId == payload.Scope.OwnerUserId && x.SignalKey == checkpointKey &&
            x.State == ScopedPlaybackScrobbleOutcome.Retrying).ToArrayAsync(cancellationToken);
        if (pending.Length == 0) return;
        var now = DateTimeOffset.UtcNow;
        var message = "Allstarr skipped this listen because local scrobbling is turned off and the server handles library songs.";
        foreach (var row in pending)
        {
            row.State = ScopedPlaybackScrobbleOutcome.Ignored;
            row.ProviderCode = "local-library-scrobble-disabled";
            row.SafeMessage = message;
            row.RetryAfter = null;
            row.AttemptStartedAt = null;
            row.RequiresReauthentication = false;
            row.UpdatedAt = now;
            row.Revision++;
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    private static DateTimeOffset OriginalStart(PlaybackSignalPayload payload)
    {
        if (payload.Transition == PlaybackTransition.Submission || payload.PositionTicks is not > 0) return payload.ObservedAt;
        try { return payload.ObservedAt - TimeSpan.FromTicks(payload.PositionTicks.Value); }
        catch (ArgumentOutOfRangeException) { return payload.ObservedAt; }
    }

    internal static string CheckpointKey(PlaybackSignalPayload payload) =>
        payload.Transition is PlaybackTransition.Start or PlaybackTransition.InferredStart
            ? payload.SignalKey
            : CompletedListenKey(payload);

    private static string CompletedListenKey(PlaybackSignalPayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.OccurrenceKey))
            return PlaybackSignalPipeline.Hash($"{payload.OccurrenceKey}|completed");
        var inferredStart = payload.ObservedAt - TimeSpan.FromTicks(Math.Max(0, payload.PositionTicks ?? 0));
        var occurrence = payload.PlaySessionId ??
                         $"{payload.DeviceId}:{inferredStart.ToUnixTimeSeconds() / 30}";
        var identity = $"{payload.Scope.OwnerUserId:N}|{occurrence}|{payload.ItemId}|completed";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    public static bool EligibleForCompletedScrobble(long? durationMilliseconds, long? positionTicks)
    {
        if (positionTicks is null || positionTicks < 0) return false;
        var playedSeconds = positionTicks.Value / (double)TimeSpan.TicksPerSecond;
        if (durationMilliseconds is not > 0) return playedSeconds >= 30;
        var durationSeconds = durationMilliseconds.Value / 1000d;
        if (durationSeconds < 30) return false;
        return playedSeconds >= Math.Min(durationSeconds / 2d, 240d);
    }
}
