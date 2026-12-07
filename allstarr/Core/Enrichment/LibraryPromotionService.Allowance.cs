using System.Text.Json;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Enrichment;

/// <summary>How much of a listener's allowance their additions in the current window use.</summary>
/// <param name="FreesAt">When the oldest additions leave the window far enough for another one; set only while it is used up.</param>
/// <param name="Waiting">Additions waiting for the allowance to free up.</param>
public sealed record PromotionAllowanceStatus(bool Limited, int Used, int? Limit, long UsedBytes, long? StorageBytes, int PeriodDays,
    DateTimeOffset? FreesAt, int Waiting)
{
    public bool UsedUp => Limited && (Limit is { } limit && Used >= limit || StorageBytes is { } budget && UsedBytes >= budget);
}

public sealed partial class LibraryPromotionService
{
    public async Task<PromotionAllowanceStatus> AllowanceAsync(ProtocolExecutionContext context, CancellationToken token = default)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await PromotionProfiles.RequireUserAsync(db, context, token);
        var household = (await (profiles ?? new PromotionProfiles(factory)).GetMineAsync(context, token, effectiveRoot: false)).HouseholdDefault;
        return await AllowanceAsync(db, user, household.Allowance, token);
    }

    // An addition counts unless it was declined, cancelled or failed: a listener is charged for what they got or still
    // wait for. An album is one addition, and its bytes are those of the songs it placed.
    private async Task<PromotionAllowanceStatus> AllowanceAsync(AllstarrDbContext db, UserRecord user, PromotionAllowance? allowance,
        CancellationToken token)
    {
        var waiting = await db.PromotionRequests.CountAsync(item => item.RequesterUserId == user.Id && item.State == "waiting", token);
        if (allowance is not { Enabled: true } || user.IsAdmin) return new(false, 0, null, 0, null, allowance?.PeriodDays ?? 7, null, waiting);
        var now = (time ?? TimeProvider.System).GetUtcNow();
        var period = TimeSpan.FromDays(allowance.PeriodDays);
        var since = now - period;
        var requests = await db.PromotionRequests.AsNoTracking().Where(item => item.RequesterUserId == user.Id && item.CreatedAt >= since &&
            (item.State == "pending" || item.State == "approved" || item.State == "added")).Select(item => new { item.CreatedAt, item.RunId })
            .ToArrayAsync(token);
        var runs = await db.Set<PromotionRunRecord>().AsNoTracking().Where(item => item.OwnerUserId == user.Id && item.CreatedAt >= since &&
            item.Outcome != "Failed" && item.Outcome != "Cancelled").ToArrayAsync(token);
        var requested = requests.Where(item => item.RunId != null).Select(item => item.RunId!.Value).ToHashSet();
        var counted = requests.Select(item => (item.CreatedAt, Bytes: runs.FirstOrDefault(run => run.Id == item.RunId) is { } run ? PlacedBytes(run) : 0))
            .Concat(runs.Where(run => !requested.Contains(run.Id)).Select(run => (run.CreatedAt, Bytes: PlacedBytes(run))))
            .OrderBy(item => item.CreatedAt).ToArray();
        var used = counted.Length;
        var bytes = counted.Sum(item => item.Bytes);
        DateTimeOffset? frees = null;
        if (allowance.Requests is { } limit && used >= limit) frees = counted[used - limit].CreatedAt + period;
        if (allowance.StorageBytes is { } budget && bytes >= budget)
        {
            var left = bytes;
            foreach (var item in counted)
            {
                left -= item.Bytes;
                if (left >= budget) continue;
                if (frees == null || item.CreatedAt + period > frees) frees = item.CreatedAt + period;
                break;
            }
        }
        return new(true, used, allowance.Requests, bytes, allowance.StorageBytes, allowance.PeriodDays, frees, waiting);
    }

    private static long PlacedBytes(PromotionRunRecord run)
    {
        PromotionAlbumPlan? album = null;
        try { album = string.IsNullOrEmpty(run.PlanJson) ? null : ReadAlbum(run); }
        catch (JsonException) { }
        if (album != null) return album.Tracks.Where(track => track.Outcome == "Placed").Sum(track => track.Length);
        return run.Outcome == "Placed" ? run.SourceLength : 0;
    }

    /// <summary>
    /// Starts the listener's additions that waited for their allowance, oldest first, while it has room: as an addition
    /// when the listener may add directly, otherwise as a request for approval. Returns when the next one could start,
    /// if any still waits.
    /// </summary>
    public async Task<DateTimeOffset?> ReleaseWaitingAsync(Guid owner, CancellationToken token = default)
    {
        await requestGate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var waiting = await db.PromotionRequests.Where(item => item.RequesterUserId == owner && item.State == "waiting")
                .OrderBy(item => item.CreatedAt).ToListAsync(token);
            if (waiting.Count == 0) return null;
            var access = await libraryAccess.ResolveUserAsync(owner, token);
            if (access.Context is not { } context) return null;
            var user = await PromotionProfiles.RequireUserAsync(db, context, token);
            var household = (await (profiles ?? new PromotionProfiles(factory)).GetMineAsync(context, token, effectiveRoot: false)).HouseholdDefault;
            var direct = await CanAddDirectlyAsync(context, token);
            foreach (var request in waiting)
            {
                var allowance = await AllowanceAsync(db, user, household.Allowance, token);
                if (allowance.UsedUp) return allowance.FreesAt;
                var start = JsonSerializer.Deserialize<PromoteSongRequest>(request.RequestJson)!;
                var songs = JsonSerializer.Deserialize<List<Song>>(request.SongsJson)!;
                try
                {
                    if (!direct || !access.Access.Allows(start.BackendLibraryId))
                    {
                        request.State = "pending";
                        request.Revision++;
                        RequestActivity(db, request, "pending", $"Your allowance freed up, so your request for {request.Title} went to an administrator.");
                        await db.SaveChangesAsync(token);
                        await PublishRequestAsync(request, token);
                        continue;
                    }
                    var covering = await CoveringRunAsync(db, context, start, request.Unit, songs, token);
                    if (covering != null)
                    {
                        request.RunId = covering.Id;
                        StartWaitingRequest(db, request);
                        await db.SaveChangesAsync(token);
                        await PublishRequestAsync(request, token);
                        continue;
                    }
                    await StartRunAsync(context, start with { RequestKey = $"request:{request.Id:N}" }, token, songs, request.Id);
                }
                catch (Exception error) when (error is PromotionException or UnauthorizedAccessException or KeyNotFoundException or ArgumentException)
                {
                    // One that can no longer start ends as failed, so the rest still go ahead.
                    db.ChangeTracker.Clear();
                    var current = await db.PromotionRequests.SingleAsync(item => item.Id == request.Id, token);
                    if (current.State != "waiting") continue;
                    CompleteRequest(db, current, "failed");
                    await db.SaveChangesAsync(token);
                    await PublishRequestAsync(current, token);
                }
            }
            return null;
        }
        finally { requestGate.Release(); }
    }

    private static void StartWaitingRequest(AllstarrDbContext db, PromotionRequestRecord request)
    {
        request.State = "approved";
        request.Revision++;
        RequestActivity(db, request, "started", $"Your allowance freed up, so {request.Title} is being added to your library.");
    }
}
