using System.Text.Json;
using System.Text.Json.Serialization;
using allstarr.Core.Capabilities;
using allstarr.Core.Operations;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Downloads;

/// <summary>One download start on a service account, or a reserved turn for a download still waiting.</summary>
public sealed class DownloadPacingSlotRecord
{
    public Guid Id { get; set; }
    public string PacingKey { get; set; } = string.Empty;
    public string ProviderId { get; set; } = string.Empty;
    public Guid? ProviderAccountId { get; set; }
    public Guid DurableJobId { get; set; }
    public DateTimeOffset SlotAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
}

public static class DownloadPacingPersistence
{
    public static void ConfigureDownloadPacing(this ModelBuilder modelBuilder) =>
        modelBuilder.Entity<DownloadPacingSlotRecord>(entity =>
        {
            entity.ToTable("download_pacing_slots");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).ValueGeneratedNever();
            entity.Property(item => item.PacingKey).HasMaxLength(200).IsRequired();
            entity.Property(item => item.ProviderId).HasMaxLength(100).IsRequired();
            entity.HasIndex(item => new { item.PacingKey, item.SlotAt });
            entity.HasIndex(item => item.DurableJobId);
        });
}

/// <summary>How often one service account may start a download that is not for playback; zero switches a limit off.</summary>
public sealed record DownloadPacingRule(
    [property: JsonPropertyName("gapSeconds")] int GapSeconds,
    [property: JsonPropertyName("dailyLimit")] int DailyLimit)
{
    [JsonIgnore] public bool IsOff => GapSeconds <= 0 && DailyLimit <= 0;
}

public static class DownloadPacingSettings
{
    public const string SettingKey = "Downloads:Pacing";
    public const int MaximumGapSeconds = 24 * 60 * 60;
    public const int MaximumDailyLimit = 10_000;
    public static readonly DownloadPacingRule Off = new(0, 0);

    // Services watch volume and rhythm, not single songs. A start every 30 seconds is about eight times real-time
    // listening and keeps a big playlist keep moving, and 400 a day stays under the volumes that get Qobuz and Deezer
    // accounts flagged. Apple ties downloads to the listener's own Apple ID, so it is paced harder. Extensions and
    // services without accounts start unpaced; their owners know their limits better than a default can.
    public static readonly IReadOnlyDictionary<string, DownloadPacingRule> Defaults =
        new Dictionary<string, DownloadPacingRule>(StringComparer.Ordinal)
        {
            ["qobuz"] = new(30, 400),
            ["deezer"] = new(30, 400),
            [ProviderIds.AppleMusicKit] = new(60, 200)
        };

    public static DownloadPacingRule Default(string providerId) => Defaults.GetValueOrDefault(providerId, Off);

    public static DownloadPacingRule Effective(IReadOnlyDictionary<string, DownloadPacingRule> saved, string providerId) =>
        saved.TryGetValue(providerId, out var rule) ? rule : Default(providerId);

    /// <summary>Reads the saved per-service rules; anything unreadable counts as not saved, so defaults apply.</summary>
    public static IReadOnlyDictionary<string, DownloadPacingRule> Parse(string? json)
    {
        var rules = new Dictionary<string, DownloadPacingRule>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json)) return rules;
        try
        {
            var saved = JsonSerializer.Deserialize<Dictionary<string, DownloadPacingRule>>(json) ?? [];
            foreach (var (provider, rule) in saved)
                if (Valid(provider, rule)) rules[provider] = rule;
        }
        catch (JsonException) { }
        return rules;
    }

    public static bool Valid(string? provider, DownloadPacingRule? rule) =>
        !string.IsNullOrWhiteSpace(provider) && provider.Length <= 100 && provider == provider.Trim().ToLowerInvariant() &&
        rule is { GapSeconds: >= 0 and <= MaximumGapSeconds, DailyLimit: >= 0 and <= MaximumDailyLimit };

    public static string Serialize(IReadOnlyDictionary<string, DownloadPacingRule> rules) =>
        JsonSerializer.Serialize(rules.OrderBy(item => item.Key, StringComparer.Ordinal)
            .ToDictionary(item => item.Key, item => item.Value));
}

/// <summary>The answer to a download asking to start: go now, or wait until a reserved turn.</summary>
public sealed record DownloadPacingTicket(string PacingKey, Guid? SlotId, DateTimeOffset? WaitUntil)
{
    public bool Admitted => WaitUntil == null;
}

public sealed record DownloadPacingStatus(string ProviderId, Guid? ProviderAccountId, DownloadPacingRule Rule,
    DateTimeOffset? LastStartAt, DateTimeOffset? NextStartAt, int Waiting, int StartsToday);

public interface IDownloadPacing
{
    /// <summary>Asks to start one download now. Admission records the start; a refusal reserves the job's turn.</summary>
    Task<DownloadPacingTicket> ClaimAsync(string providerId, Guid? accountId, Guid jobId, CancellationToken token);

    /// <summary>Gives an admitted start back when nothing was fetched from the service after all.</summary>
    Task ReleaseAsync(DownloadPacingTicket ticket, CancellationToken token);

    /// <summary>
    /// Moves waiting downloads into turns that came free, after a limit was relaxed or a waiting download was
    /// cancelled, and wakes their jobs for the new times. A turn never moves back.
    /// </summary>
    Task MoveUpAsync(CancellationToken token) => Task.CompletedTask;
}

/// <summary>
/// Keeps, library additions and background downloads take turns per service account: a minimum gap between starts
/// and a ceiling per rolling day. Turns live in the database, so a waiting download keeps its place across restarts.
/// Playback never asks here.
/// </summary>
public sealed class DownloadPacing(IDbContextFactory<AllstarrDbContext> factory, IPlatformClock clock,
    IDurableRuntimeSettings? settings = null) : IDownloadPacing
{
    // A turn that was not taken within this time is given up, so a cancelled download does not hold up others.
    internal static readonly TimeSpan TurnGrace = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);
    private readonly SemaphoreSlim gate = new(1, 1);

    public static string Key(string providerId, Guid? accountId) =>
        accountId is { } account ? $"{providerId}:{account:N}" : providerId;

    public async Task<IReadOnlyDictionary<string, DownloadPacingRule>> RulesAsync(CancellationToken token) =>
        settings == null ? new Dictionary<string, DownloadPacingRule>() :
            DownloadPacingSettings.Parse((await settings.GetAsync(DownloadPacingSettings.SettingKey, token)).NormalizedValue);

    public async Task<DownloadPacingTicket> ClaimAsync(string providerId, Guid? accountId, Guid jobId, CancellationToken token)
    {
        var key = Key(providerId, accountId);
        var rule = DownloadPacingSettings.Effective(await RulesAsync(token), providerId);
        await gate.WaitAsync(token);
        try
        {
            var now = clock.UtcNow;
            await using var db = await factory.CreateDbContextAsync(token);
            var rows = await LoadAsync(db, key, now, token);
            var mine = rows.Where(item => item.DurableJobId == jobId && item.StartedAt == null).MinBy(item => item.SlotAt);
            var started = rows.Where(item => item.StartedAt != null).Select(item => item.StartedAt!.Value).Order().ToList();
            var turns = rows.Where(item => item.StartedAt == null && item != mine && item.SlotAt >= now - TurnGrace)
                .Select(item => item.SlotAt).Order().ToList();
            var gap = TimeSpan.FromSeconds(Math.Max(0, rule.GapSeconds));
            var gapReady = rule.GapSeconds <= 0 || started.Count == 0 || now >= started[^1] + gap;
            var dayReady = rule.DailyLimit <= 0 || started.Count(item => item > now - Day) < rule.DailyLimit;
            // A download that reserved an earlier turn goes first, unless it let its turn pass.
            var ahead = turns.Any(item => item <= now && item < (mine?.SlotAt ?? DateTimeOffset.MaxValue));
            if (rule.IsOff || gapReady && dayReady && !ahead)
            {
                if (rule.IsOff && mine != null) db.Remove(mine);
                if (rule.IsOff) { await db.SaveChangesAsync(token); return new(key, null, null); }
                mine ??= Add(db, key, providerId, accountId, jobId, now);
                mine.StartedAt = now;
                await db.SaveChangesAsync(token);
                return new(key, mine.Id, null);
            }

            var next = NextTurn(rule, started, turns.Where(item => item < (mine?.SlotAt ?? DateTimeOffset.MaxValue)).ToList(), now);
            if (mine != null && mine.SlotAt > next) next = mine.SlotAt;
            if (next <= now) next = now.AddSeconds(1);
            mine ??= Add(db, key, providerId, accountId, jobId, next);
            mine.SlotAt = next;
            await db.SaveChangesAsync(token);
            return new(key, mine.Id, next);
        }
        finally { gate.Release(); }
    }

    // The earliest time a download may start behind these starts and the turns queued before it, both in time order.
    private static DateTimeOffset NextTurn(DownloadPacingRule rule, List<DateTimeOffset> started, List<DateTimeOffset> queued,
        DateTimeOffset now)
    {
        var next = now;
        var gap = TimeSpan.FromSeconds(Math.Max(0, rule.GapSeconds));
        if (rule.GapSeconds > 0 && started.Count > 0 && started[^1] + gap > next) next = started[^1] + gap;
        if (rule.GapSeconds > 0 && queued.Count > 0 && queued[^1] + gap > next) next = queued[^1] + gap;
        if (rule.DailyLimit > 0)
        {
            // Waiting turns count against the day as if they had started, so the queue spreads over days.
            var counted = started.Where(item => item > now - Day).Concat(queued).Order().ToList();
            if (counted.Count >= rule.DailyLimit && counted[counted.Count - rule.DailyLimit] + Day > next)
                next = counted[counted.Count - rule.DailyLimit] + Day;
        }
        return next;
    }

    public async Task ReleaseAsync(DownloadPacingTicket ticket, CancellationToken token)
    {
        if (!ticket.Admitted || ticket.SlotId is not { } id) return;
        await gate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            await db.Set<DownloadPacingSlotRecord>().Where(item => item.Id == id).ExecuteDeleteAsync(token);
        }
        finally { gate.Release(); }
    }

    public async Task MoveUpAsync(CancellationToken token)
    {
        var rules = await RulesAsync(token);
        await gate.WaitAsync(token);
        try
        {
            var now = clock.UtcNow;
            await using var db = await factory.CreateDbContextAsync(token);
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            await DropFinishedTurnsAsync(db, null, token);
            var rows = await db.Set<DownloadPacingSlotRecord>().ToListAsync(token);
            foreach (var account in rows.GroupBy(item => item.PacingKey))
                MoveUp(DownloadPacingSettings.Effective(rules, account.First().ProviderId), account, now);
            await db.SaveChangesAsync(token);
            await WakeAsync(db, rows.Where(item => item.StartedAt == null && item.SlotAt >= now - TurnGrace).ToList(), now, token);
            await transaction.CommitAsync(token);
        }
        finally { gate.Release(); }
    }

    // Waiting downloads keep their order; each takes the earliest turn behind the ones before it.
    private static void MoveUp(DownloadPacingRule rule, IEnumerable<DownloadPacingSlotRecord> rows, DateTimeOffset now)
    {
        var account = rows.ToList();
        var started = account.Where(item => item.StartedAt != null).Select(item => item.StartedAt!.Value).Order().ToList();
        var queued = new List<DateTimeOffset>();
        foreach (var row in account.Where(item => item.StartedAt == null && item.SlotAt >= now - TurnGrace)
                     .OrderBy(item => item.SlotAt).ThenBy(item => item.Id))
        {
            var turn = NextTurn(rule, started, queued, now);
            if (turn < row.SlotAt) row.SlotAt = turn;
            queued.Add(row.SlotAt);
        }
    }

    // A waiting job sleeps until the turn it was given, so one whose turn moved up is woken for the new time. The
    // listener's additions sleep until their earliest download's turn and are woken with it.
    private static async Task WakeAsync(AllstarrDbContext db, List<DownloadPacingSlotRecord> waiting, DateTimeOffset now, CancellationToken token)
    {
        if (waiting.Count == 0) return;
        var asleep = await db.Jobs.AsNoTracking().Where(item => item.State == DurableJobState.RetryScheduled &&
                item.CancellationRequestedAt == null && item.AvailableAt > now &&
                item.LastErrorCode != null && item.LastErrorCode.EndsWith(WaitingTurnSuffix))
            .Select(item => new { item.Id, item.OwnerUserId, item.AvailableAt }).ToListAsync(token);
        var turns = waiting.GroupBy(item => item.DurableJobId).ToDictionary(group => group.Key, group => group.Min(item => item.SlotAt));
        var earliest = asleep.Where(item => turns.ContainsKey(item.Id)).ToLookup(item => item.OwnerUserId, item => turns[item.Id]);
        foreach (var job in asleep)
        {
            DateTimeOffset at;
            if (turns.TryGetValue(job.Id, out var turn)) at = turn;
            else if (earliest.Contains(job.OwnerUserId)) at = earliest[job.OwnerUserId].Min();
            else continue;
            if (at >= job.AvailableAt) continue;
            // Only a job that still waits is touched; one that was claimed meanwhile asks for its turn itself.
            await db.Jobs.Where(item => item.Id == job.Id && item.State == DurableJobState.RetryScheduled &&
                    item.CancellationRequestedAt == null && item.AvailableAt == job.AvailableAt)
                .ExecuteUpdateAsync(set => set.SetProperty(item => item.AvailableAt, at)
                    .SetProperty(item => item.UpdatedAt, now).SetProperty(item => item.Revision, item => item.Revision + 1), token);
        }
    }

    // Keeps, hearts, playlist copies and additions each name their wait themselves; every name ends the same way.
    internal const string WaitingTurnSuffix = "_waiting_turn";

    public async Task<IReadOnlyList<DownloadPacingStatus>> StatusAsync(CancellationToken token)
    {
        var rules = await RulesAsync(token);
        var now = clock.UtcNow;
        await using var db = await factory.CreateDbContextAsync(token);
        await DropFinishedTurnsAsync(db, null, token);
        var rows = await db.Set<DownloadPacingSlotRecord>().AsNoTracking().ToListAsync(token);
        return rows.GroupBy(item => item.PacingKey).Select(group =>
        {
            var first = group.First();
            var rule = DownloadPacingSettings.Effective(rules, first.ProviderId);
            var started = group.Where(item => item.StartedAt != null).Select(item => item.StartedAt!.Value).ToList();
            var waiting = group.Where(item => item.StartedAt == null && item.SlotAt >= now - TurnGrace).ToList();
            var last = started.Count == 0 ? (DateTimeOffset?)null : started.Max();
            DateTimeOffset? next = waiting.Count > 0 ? waiting.Min(item => item.SlotAt)
                : last is { } previous && rule.GapSeconds > 0 && previous.AddSeconds(rule.GapSeconds) > now
                    ? previous.AddSeconds(rule.GapSeconds) : null;
            return new DownloadPacingStatus(first.ProviderId, first.ProviderAccountId, rule, last, next, waiting.Count,
                started.Count(item => item > now - Day));
        }).OrderBy(item => item.ProviderId, StringComparer.Ordinal).ThenBy(item => item.ProviderAccountId).ToList();
    }

    private static async Task<List<DownloadPacingSlotRecord>> LoadAsync(AllstarrDbContext db, string key, DateTimeOffset now,
        CancellationToken token)
    {
        // Starts older than a day no longer count, and a turn nobody took within an hour belongs to a download that
        // was cancelled or finished another way.
        var startedBefore = now - Day - Day;
        var abandonedBefore = now - TimeSpan.FromHours(1);
        await db.Set<DownloadPacingSlotRecord>().Where(item => item.PacingKey == key &&
            (item.StartedAt != null && item.StartedAt < startedBefore || item.StartedAt == null && item.SlotAt < abandonedBefore))
            .ExecuteDeleteAsync(token);
        await DropFinishedTurnsAsync(db, key, token);
        return await db.Set<DownloadPacingSlotRecord>().Where(item => item.PacingKey == key).ToListAsync(token);
    }

    // A download that was cancelled, failed or finished another way while it waited gives its turn back at once;
    // otherwise its reserved turns would hold up newer downloads until their time came.
    private static Task DropFinishedTurnsAsync(AllstarrDbContext db, string? key, CancellationToken token) =>
        db.Set<DownloadPacingSlotRecord>()
            .Where(item => item.StartedAt == null && (key == null || item.PacingKey == key) &&
                db.Jobs.Any(job => job.Id == item.DurableJobId &&
                    (job.CancellationRequestedAt != null || job.State == DurableJobState.Cancelled ||
                     job.State == DurableJobState.Failed || job.State == DurableJobState.Succeeded)))
            .ExecuteDeleteAsync(token);

    private static DownloadPacingSlotRecord Add(AllstarrDbContext db, string key, string providerId, Guid? accountId, Guid jobId,
        DateTimeOffset slot)
    {
        var record = new DownloadPacingSlotRecord
        {
            Id = Guid.CreateVersion7(),
            PacingKey = key,
            ProviderId = providerId,
            ProviderAccountId = accountId,
            DurableJobId = jobId,
            SlotAt = slot
        };
        db.Add(record);
        return record;
    }
}
