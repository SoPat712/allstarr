using System.Collections.Concurrent;
using System.Text.Json;
using allstarr.Core.Jobs;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Playlists.Smart;

public sealed partial class SmartPlaylistService
{
    private static readonly TimeSpan StaleCheckSpacing = TimeSpan.FromMinutes(2);
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> staleChecks = new();

    private static async Task<UserRecord?> BrowseUserAsync(AllstarrDbContext db, ProtocolExecutionContext context, CancellationToken token)
    {
        if (context.Actor?.EffectiveUserId is not { } owner) return null;
        return await db.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == owner && item.Enabled && !item.IsSynthetic &&
            item.BackendType == context.Protocol.ToString().ToLowerInvariant() && item.BackendInstanceId == context.BackendInstanceId &&
            item.BackendPrincipalId == context.VerifiedBackendPrincipalId, token);
    }

    /// <summary>
    /// The listener's smart playlists shown in their apps, as read-only playlists. Library songs the listener can no
    /// longer read and service songs their listening policy now leaves out are skipped. Reading them also notices when
    /// plays, hearts or the library changed since the last refresh and queues one.
    /// </summary>
    public async Task<IReadOnlyList<VirtualPlaylistReadModel>> PublishedAsync(ProtocolExecutionContext context, CancellationToken token,
        Guid? id = null, bool summariesOnly = false)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await BrowseUserAsync(db, context, token);
        if (user == null) return [];
        var all = (await LoadAllAsync(db, user, token)).Select(item => item.Playlist).ToArray();
        var shown = all.Where(item => item.InApps && item.Generation > 0 && (id == null || item.Id == id)).ToArray();
        if (id == null) await QueueStaleAsync(user, all, token);
        if (shown.Length == 0) return [];
        string[] allowed = [];
        var localIds = summariesOnly ? [] : shown.SelectMany(item => item.Songs).Where(item => item.Song.IsLocal).Select(item => item.Song.Id).Distinct().ToArray();
        if (localIds.Length > 0)
            allowed = await LibraryTrackAccess.Query(db, context, await libraryAccess.ResolveAsync(context, token))
                .Where(item => localIds.Contains(item.BackendItemId)).Select(item => item.BackendItemId).ToArrayAsync(token);
        var policy = context.Policy ?? await policies.ResolveForUserAsync(user.Id, token);
        return shown.Select(playlist =>
        {
            var visible = summariesOnly ? playlist.Songs : playlist.Songs.Where(item => item.Song.IsLocal
                ? allowed.Contains(item.Song.Id) : policy.IsEnabled(item.Song.ExternalProvider ?? "") && policy.Includes(item.Song)).ToArray();
            var mix = AsMix(playlist, visible);
            return new VirtualPlaylistReadModel(playlist.PlaylistId, playlist.Id, playlist.Id, playlist.Name, playlist.Description, null,
                "allstarr", playlist.Kind, playlist.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture), PlaylistLinkMode.Virtual,
                summariesOnly ? [] : visible.Select((item, index) => new VirtualPlaylistTrack(index, item.Song.Id, item.Song.Title, item.Song.Artist,
                    item.Song.Album, null, item.Song.Duration * 1000L, null, TrackMatchState.Accepted, item.Song.ExternalProvider, item.Song.ExternalId,
                    item.Song.IsLocal ? TrackRouteKind.Local : TrackRouteKind.External, item.Song.ExternalProvider, item.Song.ExternalId)
                { PlaybackExplicitContentLyrics = item.Song.ExplicitContentLyrics, Reason = item.Reason }).ToArray())
            {
                CreatedAt = playlist.CreatedAt,
                UpdatedAt = playlist.RefreshedAt,
                BackendPublic = false,
                MixCover = MixCoverInput.From(mix),
                PlaylistKind = playlist.Kind == RecipeKind ? VirtualPlaylistReadModel.MixKind : VirtualPlaylistReadModel.SmartKind,
                Mix = playlist.Kind == RecipeKind ? new MixDetails(RecipeKind, "custom", null, playlist.RefreshedAt) : null,
                SummaryTrackCount = summariesOnly ? visible.Count : null,
                SummaryDurationMilliseconds = summariesOnly ? visible.Sum(item => item.Song.Duration * 1000L ?? 0) : null
            };
        }).ToArray();
    }

    internal static PersonalMix AsMix(SmartPlaylist playlist, IReadOnlyList<SmartPlaylistItem> songs) =>
        new(playlist.Id, "custom", playlist.Name, playlist.Description, playlist.Generation, playlist.RefreshedAt,
            new(songs.Count > 0, songs.Count > 0 ? "Ready" : "No songs meet these rules yet."), playlist.InApps,
            songs.Select(item => new PersonalMixItem(playlist.Id, playlist.Generation, item.Song, item.Source, item.Reason ?? "", 0)).ToArray())
        { SeedName = playlist.Name };

    /// <summary>
    /// The cover of a smart playlist shown in apps, for picture requests that carry no sign-in, as mix covers allow.
    /// It shows album pictures only.
    /// </summary>
    public async Task<MixCoverInput?> PublishedCoverAsync(Guid id, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var key = DocumentKey(id);
        var json = await db.ExternalMetadataSnapshots.AsNoTracking().Where(item => item.ProviderId == "allstarr" && item.ProviderAccountId == null &&
                item.ResourceKind == ResourceKind && item.ExternalIdHash == key && db.Users.Any(user => user.Id == item.OwnerUserId && user.Enabled))
            .OrderByDescending(item => item.SnapshotVersion).Select(item => item.PayloadJson).FirstOrDefaultAsync(token);
        var playlist = json == null ? null : JsonSerializer.Deserialize<SmartPlaylist>(json, DocumentJson);
        return playlist is { InApps: true, Generation: > 0 } ? MixCoverInput.From(AsMix(playlist, playlist.Songs)) : null;
    }

    /// <summary>Whether a playlist id is one of this listener's smart playlists, which apps may read but not change.</summary>
    public async Task<bool> IsOwnPlaylistAsync(ProtocolExecutionContext context, Guid id, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await BrowseUserAsync(db, context, token);
        if (user == null) return false;
        var key = DocumentKey(id);
        return await Rows(db, user).AnyAsync(item => item.ExternalIdHash == key, token);
    }

    // At most every two minutes per listener, compares each playlist's inputs with its last refresh and queues the ones
    // that changed. A new play, heart or library scan reaches the playlist this way without hooks into those paths.
    private async Task QueueStaleAsync(UserRecord user, IReadOnlyList<SmartPlaylist> all, CancellationToken token)
    {
        if (jobs == null || all.Count == 0) return;
        var now = clock.UtcNow;
        if (staleChecks.TryGetValue(user.Id, out var last) && now - last < StaleCheckSpacing) return;
        staleChecks[user.Id] = now;
        // Designed mixes change on their schedule, as the built-in mixes do; plays and hearts do not remake them.
        var due = all.Where(item => item.Kind == RulesKind && (item.RefreshedAt == null || now - item.RefreshedAt >= RefreshSpacing)).ToArray();
        if (due.Length == 0) return;
        await using var db = await factory.CreateDbContextAsync(token);
        var shared = await SharedInputsAsync(db, user, token);
        foreach (var playlist in due)
        {
            if (InputStamp(playlist, all, shared) == playlist.InputStamp) continue;
            await jobs.EnqueueAsync(new DurableJobEnqueueRequest<Guid>(JobType,
                $"smart-stale:{playlist.Id:N}:{now.ToUnixTimeSeconds() / (long)RefreshSpacing.TotalSeconds}", playlist.Id, user.Id, Priority: -50), token);
        }
    }

    /// <summary>Queues a refresh of one playlist now, spaced by a few minutes per playlist.</summary>
    public async Task<Guid> QueueRefreshAsync(Guid owner, Guid id, CancellationToken token = default)
    {
        var playlist = await GetAsync(owner, id, token);
        if (playlist.RefreshedAt > clock.UtcNow - RefreshSpacing) throw new SmartPlaylistConflictException("Wait 5 minutes before refreshing this playlist again.");
        if (jobs == null) throw new SmartPlaylistConflictException("Refreshing is unavailable.");
        var job = await jobs.EnqueueAsync(new DurableJobEnqueueRequest<SmartRefreshRequest>(JobType,
            $"smart-refresh:{id:N}:{clock.UtcNow.ToUnixTimeSeconds() / (long)RefreshSpacing.TotalSeconds}", new(id, true), owner), token);
        return job.JobId;
    }

    // One daily schedule per listener who has smart playlists refreshes the ones whose inputs changed, which catches
    // rules about time ("added this month") on days nothing else changes.
    private async Task EnsureSchedulesAsync(AllstarrDbContext db, UserRecord user, CancellationToken token)
    {
        var all = await LoadAllAsync(db, user, token);
        await EnsureRecipeSchedulesAsync(db, user, all.Select(item => item.Playlist).ToArray(), token);
        all = all.Where(item => item.Playlist.Kind == RulesKind).ToArray();
        var id = ScheduleId(user, "daily");
        var row = await db.JobSchedules.SingleOrDefaultAsync(item => item.Id == id, token);
        var zone = all.Select(item => item.Playlist.TimeZoneId).FirstOrDefault() ?? "UTC";
        const string cron = "30 5 * * *";
        if (row == null && all.Count == 0) return;
        if (row == null) db.JobSchedules.Add(row = new() { Id = id, OwnerUserId = user.Id, CreatedAt = clock.UtcNow });
        else if (row.Enabled == all.Count > 0 && row.TimeZoneId == zone && row.CronExpression == cron) return;
        row.JobType = JobType;
        row.Enabled = all.Count > 0;
        row.CronExpression = cron;
        row.TimeZoneId = zone;
        row.PayloadTemplateJson = JsonSerializer.Serialize(Guid.Empty);
        row.OverlapPolicy = ScheduleOverlapPolicy.Skip;
        row.MisfirePolicy = ScheduleMisfirePolicy.RunOnce;
        row.NextRunAt = DurableScheduleEngine.GetNextOccurrence(cron, zone, clock.UtcNow);
        row.UpdatedAt = clock.UtcNow;
        row.Revision++;
        await db.SaveChangesAsync(token);
    }

    // Each designed mix has its own schedule; a deleted one's schedule is switched off.
    private async Task EnsureRecipeSchedulesAsync(AllstarrDbContext db, UserRecord user, IReadOnlyList<SmartPlaylist> all, CancellationToken token)
    {
        var wanted = all.Where(item => item.Kind == RecipeKind && item.Recipe != null).ToDictionary(item => ScheduleId(user, "recipe:" + item.Id.ToString("N")));
        var daily = ScheduleId(user, "daily");
        var rows = await db.JobSchedules.Where(item => item.OwnerUserId == user.Id && item.JobType == JobType && item.Id != daily).ToListAsync(token);
        foreach (var row in rows.Where(row => !wanted.ContainsKey(row.Id) && row.Enabled))
        {
            row.Enabled = false;
            row.UpdatedAt = clock.UtcNow;
            row.Revision++;
        }
        foreach (var (id, playlist) in wanted)
        {
            var cron = DesignedMixes.Cron(playlist.Recipe!);
            var row = rows.SingleOrDefault(item => item.Id == id);
            if (row is { Enabled: true } && row.CronExpression == cron && row.TimeZoneId == playlist.TimeZoneId) continue;
            if (row == null) db.JobSchedules.Add(row = new() { Id = id, OwnerUserId = user.Id, CreatedAt = clock.UtcNow });
            row.JobType = JobType;
            row.Enabled = true;
            row.CronExpression = cron;
            row.TimeZoneId = playlist.TimeZoneId;
            row.PayloadTemplateJson = JsonSerializer.Serialize(playlist.Id);
            row.OverlapPolicy = ScheduleOverlapPolicy.Skip;
            row.MisfirePolicy = ScheduleMisfirePolicy.RunOnce;
            row.NextRunAt = DurableScheduleEngine.GetNextOccurrence(cron, playlist.TimeZoneId, clock.UtcNow);
            row.UpdatedAt = clock.UtcNow;
            row.Revision++;
        }
        await db.SaveChangesAsync(token);
    }

    private static Guid ScheduleId(UserRecord user, string name) =>
        new(Convert.FromHexString(CanonicalCatalogKeys.Hash(Scope(user) + ":smart-schedule:" + name))[..16]);

    internal async Task RefreshJobAsync(Guid owner, SmartRefreshRequest request, CancellationToken token)
    {
        if (request.PlaylistId != Guid.Empty)
        {
            await RefreshAsync(owner, request.PlaylistId, request.Force, token: token);
            return;
        }
        foreach (var playlist in (await ListAsync(owner, token)).Where(item => item.Kind == RulesKind))
            await RefreshAsync(owner, playlist.Id, token: token);
    }
}

public sealed record SmartRefreshRequest(Guid PlaylistId, bool Force = false);

public sealed class SmartPlaylistJobHandler(SmartPlaylistService playlists) : IDurableJobHandler
{
    public string JobType => SmartPlaylistService.JobType;

    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext context, CancellationToken cancellationToken)
    {
        if (context.Claim.OwnerUserId is not { } owner) return DurableJobCompletion.Failure("smart-owner-missing", "A linked listener is required.");
        var request = context.Claim.Payload.ValueKind == JsonValueKind.Object
            ? context.Claim.Payload.Deserialize<SmartRefreshRequest>()! : new SmartRefreshRequest(context.Claim.Payload.GetGuid());
        try
        {
            await playlists.RefreshJobAsync(owner, request, cancellationToken);
            return DurableJobCompletion.Success();
        }
        catch (UnauthorizedAccessException) { return DurableJobCompletion.Failure("smart-owner-unavailable", "The listener is no longer available."); }
    }
}
