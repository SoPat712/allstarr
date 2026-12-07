using allstarr.Core.ClientApi;
using allstarr.Core.ClientEvents;
using allstarr.Core.Enrichment;
using allstarr.Core.Health;
using allstarr.Core.Jobs;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Providers;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Wanted;

/// <param name="Cause">
/// <c>noMatch</c>, <c>needsReview</c>, <c>rejected</c> or <c>unavailable</c> for a playlist's song;
/// <c>additionFailed</c> or <c>additionNeedsLook</c> for a library addition.
/// </param>
public sealed record WantedSong(Guid Id, string Kind, string Cause, string Reason, string Title, string Artist, string? Album,
    string? PlaylistName, Guid? PlaylistLinkId, Guid? PromotionRunId, string? ItemId, int Attempts, DateTimeOffset FirstSeenAt,
    DateTimeOffset? LastTriedAt, DateTimeOffset NextTryAt, string? WaitingOn);

/// <summary>
/// Every song Allstarr could not play or add for a listener, tried again on a fixed ladder: at once, after 4 hours,
/// 24 hours, 7 days, then weekly. The list is worked out from the owners that know: published playlist projections
/// and library additions. A try asks those owners again (the playlist rematch, the addition's resume); a try that
/// falls due while a service is failing waits for it instead of counting, so an outage never reads as "not found".
/// </summary>
public sealed class WantedSongs
{
    public const string JobType = "wanted.retry";
    public const string Playlist = "playlist";
    public const string Addition = "addition";
    internal static readonly TimeSpan[] Ladder = [TimeSpan.FromHours(4), TimeSpan.FromHours(24), TimeSpan.FromDays(7)];
    internal static readonly TimeSpan OutageWait = TimeSpan.FromHours(1);
    // New misses are looked for at least this often; a listener reading the list looks at once.
    internal static readonly TimeSpan LookEvery = TimeSpan.FromHours(1);
    private readonly KeyedAsyncLock locks = new();
    private readonly IDbContextFactory<AllstarrDbContext> factory;
    private readonly IWantedPlaylistSource playlists;
    private readonly DurableJobQueue jobs;
    private readonly IBackendLibraryAccessResolver libraryAccess;
    private readonly IPlatformClock clock;
    private readonly ProviderRuntimeHealth? health;
    private readonly IClientEventPublisher? events;
    private readonly IListenerNotifications notifications;
    private readonly ILogger<WantedSongs>? logger;
    private readonly Func<ProtocolExecutionContext, Guid, CancellationToken, Task> resume;

    public WantedSongs(IDbContextFactory<AllstarrDbContext> factory, IWantedPlaylistSource playlists, DurableJobQueue jobs,
        IBackendLibraryAccessResolver libraryAccess, IPlatformClock clock, LibraryPromotionService promotions,
        IListenerNotifications notifications, ProviderRuntimeHealth? health = null, IClientEventPublisher? events = null,
        ILogger<WantedSongs>? logger = null)
        : this(factory, playlists, jobs, libraryAccess, clock, (context, id, token) => promotions.ResumeAsync(context, id, token),
            notifications, health, events, logger)
    {
    }

    internal WantedSongs(IDbContextFactory<AllstarrDbContext> factory, IWantedPlaylistSource playlists, DurableJobQueue jobs,
        IBackendLibraryAccessResolver libraryAccess, IPlatformClock clock, Func<ProtocolExecutionContext, Guid, CancellationToken, Task> resume,
        IListenerNotifications notifications, ProviderRuntimeHealth? health = null, IClientEventPublisher? events = null,
        ILogger<WantedSongs>? logger = null)
    {
        this.factory = factory;
        this.playlists = playlists;
        this.jobs = jobs;
        this.libraryAccess = libraryAccess;
        this.clock = clock;
        this.resume = resume;
        this.notifications = notifications;
        this.health = health;
        this.events = events;
        this.logger = logger;
    }

    /// <summary>The time the next try waits after this many tries.</summary>
    internal static TimeSpan After(int attempts) => Ladder[Math.Clamp(attempts, 1, Ladder.Length) - 1];

    public async Task<IReadOnlyList<WantedSong>> ListAsync(Guid owner, CancellationToken token = default)
    {
        if (await ReconcileAsync(owner, token) > 0) await EnsureJobAsync(owner, nudge: true, token);
        await using var db = await factory.CreateDbContextAsync(token);
        var rows = await db.WantedSongs.AsNoTracking().Where(item => item.OwnerUserId == owner).ToArrayAsync(token);
        return rows.OrderByDescending(item => item.FirstSeenAt).ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
            .Select(From).ToArray();
    }

    /// <summary>Brings a wanted song's next try forward to now.</summary>
    public async Task<WantedSong> RetryNowAsync(Guid owner, Guid id, CancellationToken token = default)
    {
        await using (await locks.AcquireAsync(owner.ToString("N"), token))
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var row = await db.WantedSongs.SingleOrDefaultAsync(item => item.Id == id && item.OwnerUserId == owner, token)
                ?? throw new KeyNotFoundException();
            row.NextTryAt = clock.UtcNow;
            row.WaitingOn = null;
            row.Revision++;
            await db.SaveChangesAsync(token);
            await EnsureJobAsync(owner, nudge: true, token);
            return From(row);
        }
    }

    /// <summary>Brings the stored list in line with the playlists and additions; returns how many songs are new on it.</summary>
    public async Task<int> ReconcileAsync(Guid owner, CancellationToken token = default)
    {
        await using (await locks.AcquireAsync(owner.ToString("N"), token)) return await ReconcileCoreAsync(owner, token);
    }

    private async Task<int> ReconcileCoreAsync(Guid owner, CancellationToken token)
    {
        var now = clock.UtcNow;
        var published = await playlists.ReadAsync(owner, token);
        await using var db = await factory.CreateDbContextAsync(token);
        var rows = await db.WantedSongs.Where(item => item.OwnerUserId == owner).ToListAsync(token);
        var byKey = rows.ToDictionary(item => (item.Kind, item.SubjectKey));
        var current = new HashSet<(string, string)>();
        var changes = new List<(WantedSongRecord Row, string State)>();
        var created = 0;

        void Upsert(string kind, string key, Action<WantedSongRecord> fill)
        {
            current.Add((kind, key));
            if (!byKey.TryGetValue((kind, key), out var row))
            {
                row = new() { Id = Guid.CreateVersion7(), OwnerUserId = owner, Kind = kind, SubjectKey = key, FirstSeenAt = now, NextTryAt = now };
                fill(row);
                db.WantedSongs.Add(row);
                byKey[(kind, key)] = row;
                changes.Add((row, "wanted"));
                created++;
                return;
            }
            var reason = row.Reason;
            fill(row);
            db.ChangeTracker.DetectChanges();
            if (db.Entry(row).State != EntityState.Modified) return;
            row.Revision++;
            if (row.Reason != reason) changes.Add((row, "wanted"));
        }

        var playable = new HashSet<string>(StringComparer.Ordinal);
        foreach (var playlist in published)
        {
            foreach (var id in playlist.Playable) playable.Add(PlaylistKey(playlist.PlaylistLinkId, id));
            foreach (var miss in playlist.Missing)
                Upsert(Playlist, PlaylistKey(playlist.PlaylistLinkId, miss.ExternalSnapshotId), row =>
                {
                    row.PlaylistLinkId = playlist.PlaylistLinkId;
                    row.ExternalSnapshotId = miss.ExternalSnapshotId;
                    row.Title = Clip(miss.Title) ?? "Unknown song";
                    row.Artist = Clip(string.Join(", ", miss.Artists)) ?? "";
                    row.Album = Clip(miss.Album);
                    row.PlaylistName = Clip(playlist.Name);
                    row.Reason = miss.MatchState switch
                    {
                        TrackMatchState.Suggested or TrackMatchState.Ambiguous => "needsReview",
                        TrackMatchState.Rejected => "rejected",
                        TrackMatchState.Accepted or TrackMatchState.Pinned => "unavailable",
                        _ => "noMatch"
                    };
                });
        }

        var watched = rows.Where(item => item.Kind == Addition && item.PromotionRunId != null).Select(item => item.PromotionRunId!.Value).ToArray();
        var runs = await db.Set<PromotionRunRecord>().AsNoTracking().Where(item => item.OwnerUserId == owner &&
            (item.Outcome == "Failed" || item.Outcome == "Needs review" || item.Outcome == "Queued" || item.Outcome == "Running" ||
             watched.Contains(item.Id))).ToArrayAsync(token);
        var jobIds = runs.Select(item => item.JobId).ToArray();
        var states = await db.Jobs.AsNoTracking().Where(item => jobIds.Contains(item.Id))
            .Select(item => new { item.Id, item.State }).ToDictionaryAsync(item => item.Id, item => item.State, token);
        var adding = new HashSet<string>(StringComparer.Ordinal);
        var added = new HashSet<string>(StringComparer.Ordinal);
        foreach (var run in runs)
        {
            var key = run.Id.ToString("N");
            // A run whose job stopped without saying so has stopped too, as the additions list shows it.
            if (run.Outcome is "Queued" or "Running" && states.GetValueOrDefault(run.JobId) is DurableJobState.Failed or DurableJobState.Cancelled)
                run.Outcome = states[run.JobId] == DurableJobState.Cancelled ? "Cancelled" : "Failed";
            if (run.Outcome is "Failed" or "Needs review")
            {
                var value = ClientLibraryAdditions.From(run);
                var outcome = run.Outcome;
                Upsert(Addition, key, row =>
                {
                    row.PromotionRunId = run.Id;
                    row.ItemId = Clip(value.ItemId);
                    row.Title = Clip(value.Title) ?? "Library addition";
                    row.Artist = Clip(value.Artist) ?? "";
                    row.Reason = outcome == "Failed" ? "additionFailed" : "additionNeedsLook";
                });
            }
            else if (run.Outcome is "Queued" or "Running") adding.Add(key);
            else if (run.Outcome == "Placed") added.Add(key);
        }

        var resolved = new List<WantedSongRecord>();
        foreach (var row in rows.Where(item => !current.Contains((item.Kind, item.SubjectKey))))
        {
            // A retried addition stays on the list while it runs: it is not added until it is placed.
            if (row.Kind == Addition && adding.Contains(row.SubjectKey)) continue;
            var done = row.Kind == Playlist ? playable.Contains(row.SubjectKey) : added.Contains(row.SubjectKey);
            db.WantedSongs.Remove(row);
            changes.Add((row, done ? "resolved" : "removed"));
            if (done) resolved.Add(row);
        }
        try { await db.SaveChangesAsync(token); }
        catch (DbUpdateException) { return 0; }
        foreach (var (row, state) in changes) events?.Publish(owner, ClientEvent.Wanted(row.Id, row.Kind, state));
        foreach (var row in resolved)
        {
            try
            {
                await notifications.WantedSongResolvedAsync(owner, new(row.Id, row.Kind, row.Kind == Playlist ? "playable" : "added",
                    row.Title, row.Artist, row.PlaylistName, row.PlaylistLinkId, row.PromotionRunId), token);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger?.LogWarning("A wanted-song notice could not be sent ({ErrorType})", error.GetType().Name);
            }
        }
        return created;
    }

    /// <summary>Tries every song whose turn has come; returns when the next one falls due, if any.</summary>
    public async Task<DateTimeOffset?> RetryDueAsync(Guid owner, CancellationToken token = default)
    {
        await using (await locks.AcquireAsync(owner.ToString("N"), token))
        {
            var now = clock.UtcNow;
            await using var db = await factory.CreateDbContextAsync(token);
            var due = await db.WantedSongs.Where(item => item.OwnerUserId == owner && item.NextTryAt <= now).ToListAsync(token);
            if (due.Count > 0)
            {
                var playlistOutage = ProviderInOutage(ProviderCapabilities.Metadata, ProviderCapabilities.Streaming);
                var additionOutage = ProviderInOutage(ProviderCapabilities.Metadata, ProviderCapabilities.Download);
                var rematch = new HashSet<Guid>();
                BackendLibraryAccessContext? access = null;
                foreach (var row in due)
                {
                    var outage = row.Kind == Playlist ? playlistOutage : additionOutage;
                    if (outage != null)
                    {
                        Wait(row, now, outage);
                        continue;
                    }
                    if (row.Kind == Playlist)
                    {
                        if (row.PlaylistLinkId is { } link) rematch.Add(link);
                    }
                    else if (row.PromotionRunId is { } runId)
                    {
                        access ??= await libraryAccess.ResolveUserAsync(owner, token);
                        if (access.Context == null)
                        {
                            Wait(row, now, "library");
                            continue;
                        }
                        // A song the addition can no longer go on with keeps its place on the ladder; the list says why.
                        try { await resume(access.Context, runId, token); }
                        catch (Exception error) when (error is PromotionException or UnauthorizedAccessException or KeyNotFoundException or InvalidOperationException) { }
                    }
                    row.Attempts++;
                    row.LastTriedAt = now;
                    row.NextTryAt = now + After(row.Attempts);
                    row.WaitingOn = null;
                    row.Revision++;
                }
                if (rematch.Count > 0)
                {
                    await using var transaction = await db.Database.BeginTransactionAsync(token);
                    foreach (var link in rematch)
                        await jobs.EnqueuePlaylistRematchInExistingTransactionAsync(db, new DurableJobEnqueueRequest<PlaylistRematchJobPayload>(
                            TrackRematchJobHandler.Type, $"wanted-rematch:{link:N}:", new("", "", PlaylistLinkId: link, RefreshPending: true),
                            owner), token);
                    await db.SaveChangesAsync(token);
                    await transaction.CommitAsync(token);
                }
                else await db.SaveChangesAsync(token);
                foreach (var row in due) events?.Publish(owner, ClientEvent.Wanted(row.Id, row.Kind, "wanted"));
            }
            return await db.WantedSongs.AsNoTracking().Where(item => item.OwnerUserId == owner).OrderBy(item => item.NextTryAt)
                .Select(item => (DateTimeOffset?)item.NextTryAt).FirstOrDefaultAsync(token);
        }
    }

    private static void Wait(WantedSongRecord row, DateTimeOffset now, string reason)
    {
        row.NextTryAt = now + OutageWait;
        row.WaitingOn = Clip(reason, 100);
        row.Revision++;
    }

    /// <summary>A service whose recent requests fail, or that asked to be left alone for a while.</summary>
    internal string? ProviderInOutage(params string[] capabilities)
    {
        if (health == null) return null;
        foreach (var key in health.Snapshot().Keys.Where(item => capabilities.Contains(item.Capability, StringComparer.Ordinal))
                     .OrderBy(item => item.Provider, StringComparer.Ordinal))
            if (health.Get(key) is { } current && (health.IsCircuitOpen(current) || current.Health == ProviderHealthState.Degraded))
                return key.Provider;
        return null;
    }

    /// <summary>Makes sure the listener's retry job is queued; a nudge brings a waiting one forward to now.</summary>
    public async Task EnsureJobAsync(Guid owner, bool nudge, CancellationToken token = default)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var active = await db.Jobs.Where(item => item.Type == JobType && item.OwnerUserId == owner && item.CancellationRequestedAt == null &&
            (item.State == DurableJobState.Pending || item.State == DurableJobState.Running || item.State == DurableJobState.RetryScheduled))
            .OrderBy(item => item.CreatedAt).FirstOrDefaultAsync(token);
        var now = clock.UtcNow;
        if (active != null)
        {
            if (!nudge || active.State == DurableJobState.Running || active.AvailableAt <= now) return;
            active.AvailableAt = now;
            active.UpdatedAt = now;
            active.Revision++;
            try { await db.SaveChangesAsync(token); }
            catch (DbUpdateConcurrencyException) { }
            return;
        }
        if (!await db.Users.AsNoTracking().AnyAsync(item => item.Id == owner && item.Enabled && !item.IsSynthetic, token)) return;
        await jobs.EnqueueAsync(new DurableJobEnqueueRequest<object>(JobType, $"wanted:{owner:N}:{now.UtcTicks}", new { }, owner,
            Priority: -10), token);
    }

    internal static string PlaylistKey(Guid link, Guid snapshot) => $"{link:N}:{snapshot:N}";

    private static string? Clip(string? value, int length = 500) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Length <= length ? value : value[..length];

    internal static WantedSong From(WantedSongRecord row) => new(row.Id, row.Kind, row.Reason, Sentence(row.Reason), row.Title, row.Artist,
        row.Album, row.PlaylistName, row.PlaylistLinkId, row.PromotionRunId, row.ItemId, row.Attempts, row.FirstSeenAt, row.LastTriedAt,
        row.NextTryAt, row.WaitingOn);

    internal static string Sentence(string cause) => cause switch
    {
        "needsReview" => "A possible match is waiting for a look.",
        "rejected" => "The suggested match was turned down, and no other service has the song.",
        "unavailable" => "Matched, but no service can play it right now.",
        "additionFailed" => "Adding it to the library stopped on an error.",
        "additionNeedsLook" => "Adding it to the library is waiting for an administrator.",
        _ => "No service has this song yet."
    };
}

/// <summary>
/// One listener's retries. It also starts their additions that waited for their allowance, so both come back by
/// themselves on the same wake-up.
/// </summary>
public sealed class WantedSongsJobHandler(WantedSongs wanted, IDbContextFactory<AllstarrDbContext> factory, IPlatformClock clock,
    LibraryPromotionService? promotions = null) : IDurableJobHandler
{
    public string JobType => WantedSongs.JobType;

    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext context, CancellationToken cancellationToken)
    {
        if (context.Claim.OwnerUserId is not { } owner)
            return DurableJobCompletion.Failure("wanted_owner_missing", "The wanted-song retry has no listener.");
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
            if (!await db.Users.AsNoTracking().AnyAsync(item => item.Id == owner && item.Enabled, cancellationToken))
                return DurableJobCompletion.Success();
        var allowance = promotions == null ? null : await promotions.ReleaseWaitingAsync(owner, cancellationToken);
        await wanted.ReconcileAsync(owner, cancellationToken);
        var next = await wanted.RetryDueAsync(owner, cancellationToken);
        if (allowance is { } frees && (next == null || frees < next)) next = frees;
        var wait = next is { } at ? at - clock.UtcNow : WantedSongs.LookEvery;
        return DurableJobCompletion.Continue(wait < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) :
            wait > WantedSongs.LookEvery ? WantedSongs.LookEvery : wait);
    }
}

/// <summary>Keeps one retry job queued for every listener, including after a job ran out of attempts.</summary>
public sealed class WantedSongsStarter(WantedSongs wanted, IDbContextFactory<AllstarrDbContext> factory, DurableStorageState storage,
    ILogger<WantedSongsStarter> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                if (storage.GetSnapshot().Readiness == DurableStorageReadiness.Ready)
                {
                    try
                    {
                        await using var db = await factory.CreateDbContextAsync(stoppingToken);
                        var owners = await db.Users.AsNoTracking().Where(item => item.Enabled && !item.IsSynthetic)
                            .Select(item => item.Id).ToArrayAsync(stoppingToken);
                        foreach (var owner in owners) await wanted.EnsureJobAsync(owner, nudge: false, stoppingToken);
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        logger.LogWarning("Wanted-song retries could not be queued this pass ({ErrorType})", error.GetType().Name);
                    }
                }
                await Task.Delay(WantedSongs.LookEvery, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
