using allstarr.Core.Enrichment;
using allstarr.Core.Intelligence;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Music;

public sealed partial class TasteService
{
    public async Task SetUseImportedHistoryAsync(Guid user, bool enabled, CancellationToken token = default)
    {
        await ChangeAsync(user, document => document.UseImportedHistory = enabled, token);
        if (jobs == null) return;
        await using var db = await factory.CreateDbContextAsync(token);
        if (!await db.ExternalMetadataSnapshots.AnyAsync(item => item.OwnerUserId == user && item.ResourceKind == "personal-mixes", token)) return;
        var revision = await db.TasteProfiles.Where(item => item.OwnerUserId == user).Select(item => item.Revision).SingleAsync(token);
        await jobs.EnqueueAsync(new allstarr.Core.Jobs.DurableJobEnqueueRequest<Guid>(PersonalMixService.JobType,
            $"taste-history:{user:N}:{revision}", Guid.Empty, user, Priority: -100), token);
    }

    /// <summary>
    /// Keeps what earlier plays taught, for when their recordings get new facts. Most calls find nothing to keep, and
    /// saving then would have the whole history read again for a profile that is the same.
    /// </summary>
    internal async Task RememberPlaybackAsync(Guid user, CancellationToken token)
    {
        await using (var db = await factory.CreateDbContextAsync(token))
        {
            await RequireUser(db, user, token);
            var document = Read(await db.TasteProfiles.AsNoTracking().SingleOrDefaultAsync(item => item.OwnerUserId == user, token));
            if (!await RememberPlaybackAsync(db, user, document, token)) return;
        }
        await ChangeAsync(user, _ => { }, token);
    }

    /// <summary>Has the profile read again: plays were matched to recordings, so they now say more about the listener.</summary>
    internal Task PlaysMatchedAsync(Guid user, CancellationToken token) => ChangeAsync(user, _ => { }, token);

    // Whether there was anything to keep.
    private async Task<bool> RememberPlaybackAsync(AllstarrDbContext db, Guid user, TasteDocument document, CancellationToken token)
    {
        var receipts = document.Receipts.Keys.Where(key => !document.PlaybackLearning.ContainsKey(key)).ToArray();
        if (receipts.Length == 0) return false;
        var listener = await db.Users.AsNoTracking().SingleAsync(item => item.Id == user, token);
        var events = await db.ListeningEvents.AsNoTracking().Where(item => item.OwnerUserId == user &&
            item.Protocol == listener.BackendType && item.BackendInstanceId == listener.BackendInstanceId &&
            item.SourceKind == "protocol" && receipts.Contains(item.OccurrenceKey) &&
            (item.State == ListeningEventState.Completed || item.State == ListeningEventState.Skipped)).ToArrayAsync(token);
        var captured = document.Learned.ToDictionary(item => item.Key, item => item.Value.Name);
        foreach (var item in events)
            document.PlaybackLearning[item.OccurrenceKey] = new(item.ListenedAt ?? item.UpdatedAt, HistoryWeight(item), captured, Legacy: true);
        return events.Length > 0;
    }

    private static double HistoryWeight(ListeningEventRecord item)
    {
        var seconds = TimeSpan.FromTicks(item.PositionTicks ?? 0).TotalSeconds;
        return item.State == ListeningEventState.Completed ? 1 :
            seconds < 30 || seconds * 1000 < item.DurationMilliseconds * .25 ? -1 : -.3;
    }

    internal async Task<bool> UseImportedHistoryAsync(Guid user, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        return Read(await db.TasteProfiles.AsNoTracking().SingleOrDefaultAsync(item => item.OwnerUserId == user, token)).UseImportedHistory;
    }

    private async Task AddListeningHistoryAsync(AllstarrDbContext db, Guid user, TasteDocument document, CancellationToken token,
        IReadOnlyList<ListeningEventRecord>? history = null)
    {
        var listener = await db.Users.AsNoTracking().SingleAsync(item => item.Id == user, token);
        if (listener.IsSynthetic) return;
        var events = db.ListeningEvents.AsNoTracking().Where(item => item.OwnerUserId == user &&
            item.Protocol == listener.BackendType && item.BackendInstanceId == listener.BackendInstanceId &&
            (item.SourceKind == "protocol" || document.UseImportedHistory && (item.SourceKind == "import" || item.SourceKind == "listenbrainz-api")) && (item.State == ListeningEventState.Completed || item.State == ListeningEventState.Skipped));
        var offsets = new Dictionary<string, TimeSpan>();
        if (document.UseImportedHistory)
        {
            var newest = await db.ListeningEvents.AsNoTracking().Where(item => item.OwnerUserId == user &&
                item.Protocol == listener.BackendType && item.BackendInstanceId == listener.BackendInstanceId &&
                item.SourceKind == "import" && item.ImportProvenance != null && item.ImportProvenance.StartsWith("history-import:") &&
                item.ImportProvenance.Length >= 47 && (item.ListenedAt ?? item.UpdatedAt) <= clock.UtcNow)
                .GroupBy(item => item.ImportProvenance!.Substring(0, 47))
                .Select(group => new { Key = group.Key, At = group.Max(item => item.ListenedAt ?? item.UpdatedAt) }).ToArrayAsync(token);
            var imports = await db.ListeningHistoryImports.AsNoTracking().Where(item => item.OwnerUserId == user &&
                item.Protocol == listener.BackendType && item.BackendInstanceId == listener.BackendInstanceId &&
                item.State == ListeningHistoryImportState.Completed && item.CompletedAt != null).ToArrayAsync(token);
            foreach (var import in imports)
            {
                var key = $"history-import:{import.Id:N}";
                if (newest.FirstOrDefault(item => item.Key == key) is { } last && import.CompletedAt > last.At)
                    offsets[key] = import.CompletedAt.Value - last.At;
            }
        }
        var recordingIds = history == null
            ? await events.Where(item => item.CanonicalRecordingId != null).Select(item => item.CanonicalRecordingId!.Value).Distinct().ToArrayAsync(token)
            : history.Select(item => item.CanonicalRecordingId).OfType<Guid>().Distinct().ToArray();
        var profiles = recordingIds.Length == 0 ? new Dictionary<Guid, SharedSongTags>() : await tags.GetTags(recordingIds, token);
        var excluded = Exclusions(document);
        var batch = new List<ListeningEventRecord>(500);
        await foreach (var item in (history == null ? events.AsAsyncEnumerable() : Captured()).WithCancellation(token))
        {
            if (excluded.Excludes(item)) continue;
            batch.Add(item);
            if (batch.Count == 500) await ApplyBatch();
        }
        await ApplyBatch();

        async IAsyncEnumerable<ListeningEventRecord> Captured()
        {
            foreach (var item in history!)
                if (item.OwnerUserId == user && item.Protocol == listener.BackendType && item.BackendInstanceId == listener.BackendInstanceId &&
                    (item.SourceKind == "protocol" || document.UseImportedHistory && item.SourceKind is "import" or "listenbrainz-api") &&
                    item.State is ListeningEventState.Completed or ListeningEventState.Skipped)
                    yield return item;
            await Task.CompletedTask;
        }

        async Task ApplyBatch()
        {
            if (batch.Count == 0) return;
            var songs = batch.Select(item => new Song { CanonicalRecordingId = item.CanonicalRecordingId, Artist = item.Artist ?? "" }).ToArray();
            var features = Features(songs, profiles);
            for (var index = 0; index < batch.Count; index++)
            {
                var item = batch[index];
                var at = item.ListenedAt ?? item.UpdatedAt;
                if (item.SourceKind == "import" && item.ImportProvenance is { Length: >= 47 } provenance)
                    at += offsets.GetValueOrDefault(provenance[..47]);
                if (at > clock.UtcNow || item.SourceKind == "protocol" && at <= document.LearnAfter) continue;
                var value = HistoryWeight(item);
                var live = item.SourceKind == "protocol";
                var learned = live ? document.PlaybackLearning.GetValueOrDefault(item.OccurrenceKey) : null;
                if (learned != null && !learned.Legacy)
                {
                    value = learned.Value;
                    foreach (var feature in learned.Features)
                    {
                        if (feature.Key.StartsWith("song:", StringComparison.Ordinal) || !document.Learned.TryGetValue(feature.Key, out var prior)) continue;
                        document.Learned[feature.Key] = prior with
                        {
                            Lately = Decay(prior.Lately, clock.UtcNow - prior.At, LatelyHalfLife) - Decay(value, clock.UtcNow - learned.At, LatelyHalfLife),
                            Usually = Decay(prior.Usually, clock.UtcNow - prior.At, UsuallyHalfLife) - Decay(value, clock.UtcNow - learned.At, UsuallyHalfLife),
                            At = clock.UtcNow
                        };
                    }
                }
                var legacy = learned?.Legacy == true;
                if (live && learned == null && !legacy && at >= clock.UtcNow - LatelyHalfLife) document.Recent.Add(at);
                foreach (var feature in features[songs[index]])
                {
                    if (feature.Key.StartsWith("song:", StringComparison.Ordinal) || legacy && learned!.Features.ContainsKey(feature.Key)) continue;
                    var prior = document.Learned.GetValueOrDefault(feature.Key) ?? new(feature.Value, 0, 0, clock.UtcNow);
                    document.Learned[feature.Key] = new(feature.Value,
                        Decay(prior.Lately, clock.UtcNow - prior.At, LatelyHalfLife) + (live ? Decay(value, clock.UtcNow - at, LatelyHalfLife) : 0),
                        Decay(prior.Usually, clock.UtcNow - prior.At, UsuallyHalfLife) + Decay(value, clock.UtcNow - at, live ? UsuallyHalfLife : ImportedHistoryHalfLife), clock.UtcNow);
                }
            }
            batch.Clear();
        }
    }
}
