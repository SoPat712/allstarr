using allstarr.Core.ListeningHistory;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using allstarr.Core.Jobs;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Providers.MusicBrainz;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Playback;

public enum PlaybackTransition { Start, Progress, Stop, InferredStart, InferredStop, Submission }
// A dated play is a whole play reported afterwards by an app that was offline: a Stop without a Start, observed when it
// ended, with PositionTicks the time heard. ItemMetadata is what the media server said in the listener's own request,
// for a listener whose library can't be read outside one.
public sealed record PlaybackSignalRequest(ProtocolExecutionContext ExecutionContext, PlaybackTransition Transition,
    string ItemId, string? DeviceId, string? PlaySessionId, long? PositionTicks, DateTimeOffset ObservedAt,
    PlaybackTrackSnapshot? SubmittedTrack = null, bool RelayExternally = true, string SourceKind = "protocol", bool Paused = false, bool Failed = false,
    bool Dated = false, long? DurationMilliseconds = null, PlaybackTrackMetadata? ItemMetadata = null);
public sealed record PlaybackSignalPayload(IntelligenceScope Scope, PlaybackTransition Transition, string ItemId,
    string? DeviceId, string? PlaySessionId, long? PositionTicks, DateTimeOffset ObservedAt, string SignalKey,
    string? OccurrenceKey = null, string? ClientClass = null, string? DeviceClass = null,
    PlaybackTrackSnapshot? SubmittedTrack = null, bool RelayExternally = true, string SourceKind = "protocol",
    PlaybackStreamSource? StreamSource = null, IReadOnlyList<string>? DestinationTargets = null, long? ReportedPositionTicks = null, bool Paused = false, bool Failed = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Dated = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long? DurationMilliseconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] PlaybackTrackMetadata? ItemMetadata = null);
public interface IPlaybackSignalPipeline { Task<bool> RecordAsync(PlaybackSignalRequest request, CancellationToken cancellationToken = default); }
public interface IScopedPlaybackScrobbleDelivery
{
    Task DeliverAsync(PlaybackSignalPayload payload, CancellationToken cancellationToken);
}
public interface IPlaybackLyricsPrefetch
{
    Task PrefetchAsync(PlaybackSignalPayload payload, CancellationToken cancellationToken);
}

public sealed class PlaybackSignalPipeline(
    DurableJobQueue jobs,
    IPlaybackDeliveryActivitySource? playbackActivity = null,
    PlaybackScrobbleAcceptance? scrobbleAcceptance = null,
    IDbContextFactory<AllstarrDbContext>? factory = null) : IPlaybackSignalPipeline
{
    public const string JobType = "playback.signal.process";
    private readonly OngoingPlays plays = new();
    public async Task<bool> RecordAsync(PlaybackSignalRequest request, CancellationToken cancellationToken = default)
    {
        var execution = request.ExecutionContext;
        var (scope, deviceId) = Identify(request); var owner = scope.OwnerUserId;
        if (string.IsNullOrWhiteSpace(request.ItemId) || request.ItemId.Length > 500 || request.ObservedAt == default ||
            request.DeviceId?.Length > 200 || request.PlaySessionId?.Length > 500 || request.PositionTicks is < 0)
            throw new ArgumentException("Playback signal is invalid.");
        if (request.SourceKind is not ("protocol" or "listenbrainz-api"))
            throw new ArgumentException("Playback signal source is invalid.");
        if (await SyntheticActivityPolicy.IsExcludedAsync(factory, execution, request.ItemId, cancellationToken))
            return false;
        var bucket = request.Transition == PlaybackTransition.Progress ? (request.PositionTicks ?? 0) / TimeSpan.TicksPerSecond / 10 : 0;
        // A dated play ended before this report, so the device's current stream says nothing about it.
        var streamSource = request.Dated ? null : playbackActivity?.StreamFor(owner, deviceId, request.ItemId);
        if (streamSource?.Matches(scope.Protocol, scope.BackendInstanceId) != true ||
            streamSource?.OpenedAt > request.ObservedAt)
            streamSource = null;
        var occurrenceKey = plays.KeyFor(scope, deviceId, request, CreateOccurrenceKey(scope, request.ItemId, deviceId,
            request.PlaySessionId, request.PositionTicks, request.ObservedAt));
        var normalizedTicks = request.Transition == PlaybackTransition.Progress ? TimeSpan.FromSeconds(bucket * 10).Ticks : request.PositionTicks;
        var payload = new PlaybackSignalPayload(scope, request.Transition, request.ItemId, deviceId,
            request.PlaySessionId, normalizedTicks, request.ObservedAt, string.Empty, occurrenceKey,
            execution.Client.ClientId, execution.Client.DeviceName, request.SubmittedTrack,
            request.RelayExternally, request.SourceKind, streamSource, ReportedPositionTicks: request.PositionTicks, Paused: request.Paused, Failed: request.Failed || streamSource?.Interrupted == true ||
                !request.Dated && playbackActivity?.WasInterrupted(execution, deviceId, request.ItemId, request.ObservedAt) == true,
            Dated: request.Dated, DurationMilliseconds: request.DurationMilliseconds, ItemMetadata: request.ItemMetadata);
        // A paused or repeated position can still be a new observation. Only identical
        // observations share a job; listening effects deduplicate by occurrence separately.
        var key = Hash(JsonSerializer.Serialize(payload));
        var enqueue = new DurableJobEnqueueRequest<PlaybackSignalPayload>(PlaybackSignalPipeline.JobType, key,
            payload with { SignalKey = key }, scope.OwnerUserId, CorrelationId: execution.CorrelationId);
        var result = scrobbleAcceptance == null
            ? await jobs.EnqueueAsync(enqueue, cancellationToken)
            : await scrobbleAcceptance.EnqueueAsync(enqueue, cancellationToken);
        return result.Created;
    }

    /// <summary>The occurrence a request records into, as the job will key it.</summary>
    internal static string OccurrenceKey(PlaybackSignalRequest request)
    {
        var (scope, deviceId) = Identify(request);
        return CreateOccurrenceKey(scope, request.ItemId, deviceId, request.PlaySessionId, request.PositionTicks, request.ObservedAt);
    }

    private static (IntelligenceScope Scope, string? DeviceId) Identify(PlaybackSignalRequest request)
    {
        var execution = request.ExecutionContext;
        var owner = execution.RequireActor().EffectiveUserId ?? throw new UnauthorizedAccessException();
        return (new(owner, execution.Protocol.ToString().ToLowerInvariant(), execution.BackendInstanceId),
            request.DeviceId ?? execution.Client.DeviceId ??
            (execution.Protocol == ProtocolKind.Subsonic ? execution.Client.ClientId : null));
    }

    internal static string CreateOccurrenceKey(IntelligenceScope scope, string itemId, string? deviceId,
        string? playSessionId, long? positionTicks, DateTimeOffset observedAt)
    {
        var inferredStart = observedAt;
        if (positionTicks is > 0)
        {
            try { inferredStart -= TimeSpan.FromTicks(positionTicks.Value); }
            catch (ArgumentOutOfRangeException) { }
        }
        var occurrence = !string.IsNullOrWhiteSpace(playSessionId)
            ? $"session:{playSessionId}"
            : $"inferred:{inferredStart.ToUnixTimeSeconds() / 30}";
        return Hash($"{scope.OwnerUserId:N}|{scope.Protocol}|{scope.BackendInstanceId}|{deviceId}|{itemId}|{occurrence}");
    }

    internal static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

public sealed class PlaybackSignalJobHandler(
    IScopedPlaybackScrobbleDelivery scrobbles, IPlaybackLyricsPrefetch lyrics,
    IDbContextFactory<AllstarrDbContext> factory, IPlaybackTrackResolver? tracks = null,
    DurableJobQueue? recoveryJobs = null, allstarr.Core.Music.TasteService? taste = null,
    allstarr.Core.Music.LibraryFileDamage? libraryFiles = null) : IDurableJobHandler, IDurableJobRecoveryHandler
{
    private DateTimeOffset? recoveredAt;
    public string JobType => PlaybackSignalPipeline.JobType;
    public async Task RecoverAsync(CancellationToken cancellationToken)
    {
        recoveredAt ??= DateTimeOffset.UtcNow;
        await using (var recoveryDb = await factory.CreateDbContextAsync(cancellationToken))
            await recoveryDb.ListeningEvents.Where(x => x.State == ListeningEventState.Playing)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.State, ListeningEventState.Abandoned)
                    .SetProperty(x => x.Revision, x => x.Revision + 1), cancellationToken);
        if (taste != null) await taste.InterruptPendingAsync(cancellationToken);
        if (recoveryJobs != null)
            await new PlaybackScrobbleRepair(factory, recoveryJobs, tracks).ReconcileStartupAsync(cancellationToken);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await db.PlaybackDeliveryCheckpoints.Where(x => x.Kind == PlaybackScrobbleDeliveryKind.Completed && x.AttemptStartedAt != null && !x.ReplaySafe &&
                x.State == ScopedPlaybackScrobbleOutcome.Retrying && x.TargetId != "lastfm")
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.State, ScopedPlaybackScrobbleOutcome.PermanentFailure)
                .SetProperty(x => x.ProviderCode, "ambiguous")
                .SetProperty(x => x.SafeMessage, "Delivery was interrupted after its send attempt began. Check the destination history before resolving it.")
                .SetProperty(x => x.UpdatedAt, DateTimeOffset.UtcNow)
                .SetProperty(x => x.Revision, x => x.Revision + 1), cancellationToken);
        var pending = await db.PlaybackDeliveryCheckpoints.AsNoTracking().Where(x => x.Kind == PlaybackScrobbleDeliveryKind.Completed && x.TargetId == "lastfm" &&
                x.ProviderCode == "ambiguous" && x.SignalPayloadJson != null && x.DestinationJson != null)
            .OrderBy(x => x.UpdatedAt).Take(100).ToListAsync(cancellationToken);
        foreach (var receipt in pending)
        {
            var payload = JsonSerializer.Deserialize<PlaybackSignalPayload>(receipt.SignalPayloadJson!);
            if (payload != null && payload.Scope.OwnerUserId == receipt.OwnerUserId &&
                !await SyntheticActivityPolicy.IsExcludedAsync(db, payload.Scope, payload.ItemId, cancellationToken))
            {
                if (recoveryJobs == null) continue;
                await recoveryJobs.EnqueueAsync(new DurableJobEnqueueRequest<PlaybackSignalPayload>(PlaybackSignalPipeline.JobType,
                    $"scrobble-verify:{receipt.Id:N}:{receipt.Revision}", payload with { DestinationTargets = ["lastfm"] },
                    receipt.OwnerUserId), cancellationToken);
            }
        }
    }
    public async Task RecoverCompletedAsync(DurableJobClaim claim, CancellationToken cancellationToken)
    {
        if (recoveryJobs == null || claim.Type != JobType) return;
        var payload = claim.Payload.Deserialize<PlaybackSignalPayload>();
        if (payload != null && claim.OwnerUserId == payload.Scope.OwnerUserId &&
            !await SyntheticActivityPolicy.IsExcludedAsync(factory, payload, cancellationToken))
            await new PlaybackScrobbleRepair(factory, recoveryJobs, tracks).RecoverPendingAsync(cancellationToken,
                payload.Scope.OwnerUserId, payload.OccurrenceKey ?? payload.SignalKey);
    }

    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext execution, CancellationToken cancellationToken)
    {
        var payload = execution.Claim.Payload.Deserialize<PlaybackSignalPayload>();
        if (payload == null || execution.Claim.OwnerUserId != payload.Scope.OwnerUserId)
            return DurableJobCompletion.Failure("playback_signal_scope_invalid", "The playback signal scope is invalid.");
        if (payload.Transition != PlaybackTransition.Submission && !payload.Dated && recoveredAt is { } restart && payload.ObservedAt < restart)
            payload = payload with { Failed = true };
        await using var ownerDb = await factory.CreateDbContextAsync(cancellationToken);
        if (!await ownerDb.Users.AsNoTracking().AnyAsync(user => user.Id == payload.Scope.OwnerUserId &&
                user.Enabled && user.BackendType == payload.Scope.Protocol &&
                user.BackendInstanceId == payload.Scope.BackendInstanceId, cancellationToken))
            return DurableJobCompletion.Failure("playback_signal_scope_invalid", "The playback user is unavailable.");
        if (await SyntheticActivityPolicy.IsExcludedAsync(ownerDb, payload.Scope, payload.ItemId, cancellationToken))
            return DurableJobCompletion.Success();
        try
        {
            var retainHistory = await RetainsHistoryAsync(payload.Scope, cancellationToken);
            var track = payload.SubmittedTrack ??
                (tracks == null || !retainHistory && taste == null ? null : await tracks.ResolveAsync(payload, cancellationToken));
            if (payload.Dated && track is { DurationMilliseconds: not > 0 } && payload.DurationMilliseconds is > 0)
                track = track with { DurationMilliseconds = payload.DurationMilliseconds };
            payload = WithinTheSong(payload, track);
            if (taste != null) await taste.ObservePlaybackAsync(payload, track, cancellationToken);
            if (retainHistory)
                payload = await RecordOccurrenceAsync(payload, track, cancellationToken);
            if (payload.Transition is PlaybackTransition.Start or PlaybackTransition.InferredStart) await lyrics.PrefetchAsync(payload, cancellationToken);
            // Before the scrobble, which may fail for good. A play reported after the fact never had a start of its own.
            if (libraryFiles != null && (payload.Dated || payload.Transition is PlaybackTransition.Start or PlaybackTransition.InferredStart or PlaybackTransition.Submission))
                await libraryFiles.QueuePlayedAsync(payload.Scope.OwnerUserId, payload.ItemId, cancellationToken);
            if (payload.RelayExternally)
                await scrobbles.DeliverAsync(payload with { SubmittedTrack = track }, cancellationToken);
            return DurableJobCompletion.Success();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return DurableJobCompletion.Cancelled(); }
        catch (ScopedPlaybackScrobbleDeliveryException ex) when (ex.Retryable)
        {
            var job = await ownerDb.Jobs.AsNoTracking().SingleAsync(x => x.Id == execution.Claim.JobId, cancellationToken);
            if (job.FailureCount + 1 >= job.MaxAttempts)
            {
                var key = ScopedPlaybackScrobbleDelivery.CheckpointKey(payload);
                await ownerDb.PlaybackDeliveryCheckpoints.Where(x => x.OwnerUserId == payload.Scope.OwnerUserId &&
                        x.SignalKey == key && x.Kind == PlaybackScrobbleDeliveryKind.Completed && x.State == ScopedPlaybackScrobbleOutcome.Retrying && x.AttemptStartedAt == null && x.SendCount > 0 && x.ProviderCode != "destination-changed")
                    .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.State, ScopedPlaybackScrobbleOutcome.PermanentFailure)
                        .SetProperty(x => x.ProviderCode, "retry-exhausted")
                        .SetProperty(x => x.SafeMessage, "Automatic retries are exhausted. Check the destination and explicitly retry this saved listen.")
                        .SetProperty(x => x.Revision, x => x.Revision + 1), cancellationToken);
            }
            if (job.FailureCount + 1 >= job.MaxAttempts)
            {
                var key = ScopedPlaybackScrobbleDelivery.CheckpointKey(payload);
                await ownerDb.PlaybackDeliveryCheckpoints.Where(x => x.OwnerUserId == payload.Scope.OwnerUserId &&
                        x.SignalKey == key && x.Kind == PlaybackScrobbleDeliveryKind.Completed && x.ProviderCode == "verification-pending")
                    .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.State, ScopedPlaybackScrobbleOutcome.PermanentFailure)
                        .SetProperty(x => x.ProviderCode, "ambiguous")
                        .SetProperty(x => x.SafeMessage, "History verification did not finish within the retry budget. Check the destination history.")
                        .SetProperty(x => x.Revision, x => x.Revision + 1), cancellationToken);
            }
            return DurableJobCompletion.Retry(ex.Code, ex.Message, ex.RetryAfter);
        }
        catch (ScopedPlaybackScrobbleDeliveryException ex)
        { return DurableJobCompletion.Failure(ex.Code, ex.Message); }
        catch (UnauthorizedAccessException) { return DurableJobCompletion.Failure("playback_scrobble_unauthorized", "The scoped scrobble account is unauthorized."); }
        catch { return DurableJobCompletion.Retry("playback_signal_temporary_failure", "Playback side effects will retry."); }
    }

    private async Task<bool> RetainsHistoryAsync(IntelligenceScope scope, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        // A listener who turned history off keeps it off.
        return !await IntelligencePolicyService.Query(db, scope).AsNoTracking()
            .AnyAsync(item => !item.Enabled, cancellationToken);
    }

    /// <summary>Saves the play in the history. What comes back never claims more of the song than there was time to hear.</summary>
    private async Task<PlaybackSignalPayload> RecordOccurrenceAsync(PlaybackSignalPayload payload,
        PlaybackTrackSnapshot? track, CancellationToken cancellationToken)
    {
        var occurrenceKey = payload.OccurrenceKey ?? payload.SignalKey;
        for (var attempt = 0; ; attempt++)
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var record = await db.ListeningEvents.SingleOrDefaultAsync(item =>
                item.OwnerUserId == payload.Scope.OwnerUserId &&
                item.OccurrenceKey == occurrenceKey, cancellationToken);
            var added = record == null;
            record ??= new ListeningEventRecord
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = payload.Scope.OwnerUserId,
                Protocol = payload.Scope.Protocol,
                BackendInstanceId = payload.Scope.BackendInstanceId,
                OccurrenceKey = occurrenceKey,
                SourceKind = payload.SourceKind,
                TrackReference = payload.ItemId
            };
            var listened = Listened(record, payload, added);
            Apply(record, payload, track, added);
            if (added) db.ListeningEvents.Add(record);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return listened;
            }
            catch (DbUpdateException) when (added && attempt == 0)
            {
                // A sibling event created the same occurrence; merge into that row once.
            }
        }
    }

    private static void Apply(ListeningEventRecord record, PlaybackSignalPayload payload,
        PlaybackTrackSnapshot? track, bool added)
    {
        // An app that reloads a song mid-play, at another quality say, may report its start again. For a play already
        // under way that is progress: taken as a start it would read as a play begun mid-song and given up.
        if (!added && payload.Transition == PlaybackTransition.Start && record.State == ListeningEventState.Playing && record.StartedAt != null)
            payload = payload with { Transition = PlaybackTransition.Progress };
        var latest = added || payload.ObservedAt >= record.UpdatedAt;
        var next = Classify(Listened(record, payload, added), track, !added && record.State == ListeningEventState.Playing &&
            record.StartedAt != null && payload.ObservedAt >= record.UpdatedAt &&
            (record.ResumePositionTicks == null || payload.PositionTicks == null ||
                payload.PositionTicks >= record.ResumePositionTicks &&
                payload.PositionTicks - record.ResumePositionTicks <= (payload.ObservedAt - record.UpdatedAt + TimeSpan.FromSeconds(2)).Ticks));
        if (payload.Transition == PlaybackTransition.Progress && payload.ItemId.StartsWith("ext-", StringComparison.OrdinalIgnoreCase))
            next = payload.Failed || payload.StreamSource?.RejectionReason != null ? ListeningEventState.Abandoned : ListeningEventState.Playing;
        if (next == ListeningEventState.Playing && !added && record.ResumePositionTicks is { } previous &&
            (payload.ReportedPositionTicks ?? payload.PositionTicks) is { } position &&
            (position < previous || position - previous > (payload.ObservedAt - record.UpdatedAt + TimeSpan.FromSeconds(2)).Ticks))
            next = ListeningEventState.Abandoned;
        record.State = added || Rank(next) > Rank(record.State) ? next : record.State;
        if (record.StartedAt == null && payload.Transition != PlaybackTransition.Submission)
            record.StartedAt = InferStart(payload);
        if (record.State == ListeningEventState.Completed)
            record.ListenedAt ??= payload.Transition == PlaybackTransition.Submission
                ? payload.ObservedAt
                : record.StartedAt ?? payload.ObservedAt;
        record.UpdatedAt = record.UpdatedAt > payload.ObservedAt ? record.UpdatedAt : payload.ObservedAt;
        if (payload.PositionTicks is >= 0 && (!record.PositionTicks.HasValue || payload.PositionTicks > record.PositionTicks))
            record.PositionTicks = payload.PositionTicks;
        if (latest && (payload.ReportedPositionTicks ?? payload.PositionTicks) is >= 0)
            record.ResumePositionTicks = record.State == ListeningEventState.Completed ? 0 : payload.ReportedPositionTicks ?? payload.PositionTicks;
        if (track?.DurationMilliseconds is > 0) record.DurationMilliseconds = track.DurationMilliseconds;
        else if (payload.Dated && payload.DurationMilliseconds is > 0) record.DurationMilliseconds ??= payload.DurationMilliseconds;
        record.ClientClass ??= Trim(payload.ClientClass, 200);
        record.DeviceClass ??= Trim(payload.DeviceClass, 200);
        record.Title ??= Trim(track?.Title, 500);
        record.Artist ??= Trim(track?.Artist, 500);
        record.Album ??= Trim(track?.Album, 500);
        record.AlbumArtist ??= Trim(track?.AlbumArtist, 500);
        record.RecordingMusicBrainzId ??= ValidMusicBrainzId(track?.RecordingMusicBrainzId);
        record.Isrc ??= MusicBrainzService.NormalizeIsrc(track?.Isrc);
        record.TrackNumber ??= track?.TrackNumber is > 0 ? track.TrackNumber : null;
        record.LibraryTrackId ??= track?.LibraryTrackId;
        record.CanonicalRecordingId ??= track?.CanonicalRecordingId;
        record.ProviderId ??= Trim(track?.ProviderId, 100);
        record.ProviderAccountId ??= track?.ProviderAccountId;
        record.ProviderTrackIdentityId ??= track?.ProviderTrackIdentityId;
        record.ProviderTrackReference ??= Trim(track?.ProviderTrackReference, 500);
        if (latest && payload.StreamSource is { } source &&
            source.Matches(payload.Scope.Protocol, payload.Scope.BackendInstanceId))
        {
            record.ProviderId = source.ProviderId;
            record.ProviderAccountId = source.AccountId;
            record.ProviderTrackIdentityId = track?.ProviderId == source.ProviderId ? track.ProviderTrackIdentityId : null;
            record.ProviderTrackReference = $"{source.ProviderId}:{source.ExternalId}";
        }
        record.Revision++;
    }

    // A play can't count more of the song than the time since it started, or a jump straight to the end would record a full
    // listen. An app may queue a start for ten seconds and send it for fifteen more on a weak line, so a play may have been
    // sounding that long before it was first heard of.
    private static readonly TimeSpan LateStart = TimeSpan.FromSeconds(30);

    internal static PlaybackSignalPayload Listened(ListeningEventRecord record, PlaybackSignalPayload payload, bool added)
    {
        if (added || record.StartedAt is not { } startedAt || payload.PositionTicks is not { } reported ||
            payload.Transition is not (PlaybackTransition.Stop or PlaybackTransition.InferredStop or PlaybackTransition.Progress)) return payload;
        var possible = Heard(reported, startedAt, payload.ObservedAt);
        return reported > possible ? payload with { PositionTicks = possible } : payload;
    }

    /// <summary>As much of the song as can have been heard by now, of the position the app gives.</summary>
    internal static long Heard(long positionTicks, DateTimeOffset startedAt, DateTimeOffset now) =>
        Math.Min(positionTicks, Math.Max(0, (now - startedAt).Ticks) + LateStart.Ticks);

    // Feishin reports the end of a song in milliseconds where seconds belong, a thousand times too far, which put the play's
    // start days back, in the history and at the scrobble services. No play is further than the end of its song. A position
    // only a little past the length stays: some services give a length that is short of the recording's.
    private static PlaybackSignalPayload WithinTheSong(PlaybackSignalPayload payload, PlaybackTrackSnapshot? track)
    {
        if (payload.Dated || track?.DurationMilliseconds is not (> 0 and < 604_800_000 and var length)) return payload;
        var end = TimeSpan.FromMilliseconds(length).Ticks;
        long? Within(long? position) => position > end * 2 ? end : position;
        return payload with { PositionTicks = Within(payload.PositionTicks), ReportedPositionTicks = Within(payload.ReportedPositionTicks) };
    }

    private static readonly TimeSpan StartsAtTheStart = TimeSpan.FromSeconds(3);

    internal static ListeningEventState Classify(PlaybackSignalPayload payload, PlaybackTrackSnapshot? track, bool started = false) =>
        payload.Transition switch
        {
            PlaybackTransition.Submission => ListeningEventState.Completed,
            // Short of a full play, a dated play is a skip, as a live stop of a song that had started is.
            PlaybackTransition.Stop when payload.Dated => ScopedPlaybackScrobbleDelivery.EligibleForCompletedScrobble(
                track?.DurationMilliseconds is > 0 ? track.DurationMilliseconds : payload.DurationMilliseconds, payload.PositionTicks)
                ? ListeningEventState.Completed : ListeningEventState.Skipped,
            PlaybackTransition.Progress or PlaybackTransition.Stop or PlaybackTransition.InferredStop
                when track != null && ScopedPlaybackScrobbleDelivery.EligibleForCompletedScrobble(track.DurationMilliseconds, payload.PositionTicks)
                => ListeningEventState.Completed,
            PlaybackTransition.Stop when started && track != null && !payload.Failed && payload.StreamSource?.RejectionReason == null
                => ListeningEventState.Skipped,
            PlaybackTransition.Stop or PlaybackTransition.InferredStop => ListeningEventState.Abandoned,
            // A play first heard of well into the song is not a listen from its start. A song handed over from the one
            // before it starts a moment in, which is still its start.
            PlaybackTransition.Start or PlaybackTransition.InferredStart when payload.PositionTicks > StartsAtTheStart.Ticks => ListeningEventState.Abandoned,
            _ when payload.Failed || payload.StreamSource?.RejectionReason != null => ListeningEventState.Abandoned,
            _ => ListeningEventState.Playing
        };

    private static DateTimeOffset InferStart(PlaybackSignalPayload payload)
    {
        if (payload.PositionTicks is not > 0) return payload.ObservedAt;
        try { return payload.ObservedAt - TimeSpan.FromTicks(payload.PositionTicks.Value); }
        catch (ArgumentOutOfRangeException) { return payload.ObservedAt; }
    }

    private static int Rank(ListeningEventState state) => state switch
    {
        ListeningEventState.Completed => 3,
        ListeningEventState.Skipped => 2,
        ListeningEventState.Abandoned => 1,
        _ => 0
    };

    private static string? Trim(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed[..Math.Min(trimmed.Length, maxLength)];
    }

    private static string? ValidMusicBrainzId(string? value) =>
        Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty ? id.ToString("D") : null;

}
