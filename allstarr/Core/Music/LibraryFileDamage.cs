using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.Jobs;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Music;

/// <summary>
/// Checks one library song's file. <c>Again</c> reads it even when this version of it was read before; <c>Refused</c> means
/// the media server answered a play of it with an error.
/// </summary>
public sealed record LibraryFileCheckPayload(Guid LibraryTrackId, bool Again = false, bool Refused = false);

/// <summary>The damage found in a library song's file.</summary>
public sealed record LibraryFileDamageMark(DateTimeOffset CheckedAt, IReadOnlyList<AudioDamageRange> Ranges);

/// <summary>
/// A damaged file for administrators, with its path as the media server names it. The media server can't open an
/// <c>Unopened</c> one at all, and <c>Hidden</c> ones were set aside.
/// </summary>
public sealed record DamagedLibraryFile(Guid Id, Guid LibraryTrackId, string Title, string Artist, string? Album, string FilePath,
    IReadOnlyList<AudioDamageRange> Ranges, DateTimeOffset CheckedAt, bool Unopened, bool Hidden);

/// <summary>
/// Remembers which library files have unreadable parts. Some players stop at the first one and move on to the next song
/// while others skip it, so a listener can't tell the file is at fault. A file is read once, in the background, after
/// somebody plays it, and again only when it has changed. Files are only ever read.
/// </summary>
public sealed class LibraryFileDamage(IDbContextFactory<AllstarrDbContext> factory, IBackendLibraryAccessResolver libraryAccess,
    LibraryFileSource files, AudioDamageCheck audio, DurableJobQueue jobs, MediaConversionGate conversions, IPlatformClock clock,
    ILogger<LibraryFileDamage>? logger = null)
{
    // A play is recorded and scrobbled right after this, so finding the file may not hold it up.
    private static readonly TimeSpan QueueLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BusyWait = TimeSpan.FromMinutes(1);
    private static readonly IReadOnlyDictionary<string, LibraryFileDamageMark> NoMarks = new Dictionary<string, LibraryFileDamageMark>();
    private static readonly string[] Listed = [LibraryFileCheckRecord.Damaged, LibraryFileCheckRecord.Unopened];

    /// <summary>
    /// A listener played <paramref name="itemId"/>: its file is checked soon unless this version of it already was. Only
    /// songs of a library the listener may open count, and nothing that goes wrong here reaches the play.
    /// </summary>
    public Task QueuePlayedAsync(Guid listener, string itemId, CancellationToken token) =>
        QueueAsync(listener, itemId, (db, track, access, limit) => QueueNewVersionAsync(db, track, access, listener, limit), token);

    /// <summary>
    /// Jellyfin answered a listener's play with an error. It's asked for the file once more in the background, and the song
    /// is listed for administrators if Jellyfin still can't open it.
    /// </summary>
    public Task QueueRefusedAsync(Guid listener, string itemId, CancellationToken token) => QueueAsync(listener, itemId, (_, track, _, limit) =>
        jobs.EnqueueAsync(Request(track.Id, listener, $"refused:{track.Id:N}:{clock.UtcNow.UtcDateTime:yyyyMMdd}", refused: true), limit), token);

    private async Task QueueAsync(Guid listener, string itemId,
        Func<AllstarrDbContext, LibraryTrackRecord, BackendLibraryAccessContext, CancellationToken, Task> queue, CancellationToken token)
    {
        if (SyntheticActivityPolicy.IsProviderItem(itemId)) return;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(QueueLimit);
        try
        {
            await using var db = await factory.CreateDbContextAsync(limit.Token);
            if (!await db.Users.AsNoTracking().AnyAsync(user => user.Id == listener && !user.IsSynthetic, limit.Token)) return;
            var access = await libraryAccess.ResolveUserAsync(listener, limit.Token);
            var ids = Spellings(itemId.StartsWith("backend:", StringComparison.Ordinal) ? itemId[8..] : itemId);
            var track = await LibraryTrackAccess.Query(db, access).Where(item => ids.Contains(item.BackendItemId))
                .OrderByDescending(item => item.OwnerUserId == listener).ThenBy(item => item.Id).FirstOrDefaultAsync(limit.Token);
            if (track != null) await queue(db, track, access, limit.Token);
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            logger?.LogDebug("A played library song's file was not queued for a damage check ({ErrorType})", error.GetType().Name);
        }
    }

    private async Task QueueNewVersionAsync(AllstarrDbContext db, LibraryTrackRecord track, BackendLibraryAccessContext access, Guid listener,
        CancellationToken token)
    {
        if (await files.VersionAsync(track, access.Context!, token) is not { } version) return;
        var known = await Checks(db, track).AsNoTracking().SingleOrDefaultAsync(token);
        if (known?.FileVersion == version) return;
        // What was found in the file this one replaced says nothing about it.
        if (known?.State == LibraryFileCheckRecord.Damaged)
            await db.LibraryFileChecks.Where(item => item.Id == known.Id && item.FileVersion == known.FileVersion)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.State, LibraryFileCheckRecord.Unknown)
                    .SetProperty(item => item.FileVersion, "").SetProperty(item => item.RangesJson, "[]")
                    .SetProperty(item => item.HiddenAt, (DateTimeOffset?)null), token);
        // Finished jobs are kept, so the day lets a file that couldn't be read be tried again on a later play, and
        // the revision lets an earlier file that was put back be read again.
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(version)))[..32];
        await jobs.EnqueueAsync(Request(track.Id, listener, $"{track.Id:N}:{digest}:{known?.Revision ?? 0}:{clock.UtcNow.UtcDateTime:yyyyMMdd}"), token);
    }

    /// <summary>The damage known for these library songs, by the ids asked for. Callers have checked access to them.</summary>
    public async Task<IReadOnlyDictionary<string, LibraryFileDamageMark>> ReadAsync(ProtocolExecutionContext context,
        IReadOnlyCollection<string> itemIds, CancellationToken token)
    {
        if (itemIds.Count == 0) return NoMarks;
        var protocol = context.Protocol.ToString().ToLowerInvariant();
        var asked = itemIds.Distinct(StringComparer.Ordinal).ToDictionary(id => id, Spellings, StringComparer.Ordinal);
        var ids = asked.Values.SelectMany(spellings => spellings).Distinct(StringComparer.Ordinal).ToArray();
        await using var db = await factory.CreateDbContextAsync(token);
        var damaged = await db.LibraryFileChecks.AsNoTracking().Where(item => item.Protocol == protocol &&
                item.BackendInstanceId == context.BackendInstanceId && ids.Contains(item.BackendItemId) && item.State == LibraryFileCheckRecord.Damaged)
            .ToDictionaryAsync(item => item.BackendItemId, StringComparer.Ordinal, token);
        if (damaged.Count == 0) return NoMarks;
        return asked.Select(pair => (pair.Key, Found: pair.Value.Select(id => damaged.GetValueOrDefault(id)).FirstOrDefault(item => item != null)))
            .Where(pair => pair.Found != null)
            .ToDictionary(pair => pair.Key, pair => new LibraryFileDamageMark(pair.Found!.CheckedAt, Ranges(pair.Found)), StringComparer.Ordinal);
    }

    /// <summary>The damaged files of one media server, hidden ones included.</summary>
    public async Task<IReadOnlyList<DamagedLibraryFile>> ListAsync(string protocol, string backendInstanceId, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var checks = await db.LibraryFileChecks.AsNoTracking().Where(item => item.Protocol == protocol &&
            item.BackendInstanceId == backendInstanceId && Listed.Contains(item.State)).ToArrayAsync(token);
        if (checks.Length == 0) return [];
        var ids = checks.Select(item => item.BackendItemId).ToArray();
        // On Subsonic every listener has their own row for the song; any of them names it.
        var tracks = (await db.LibraryTracks.AsNoTracking().Where(item => item.Protocol == protocol && item.BackendInstanceId == backendInstanceId &&
                ids.Contains(item.BackendItemId) && item.IndexedAt != LibraryTrackRecord.Gone).ToArrayAsync(token))
            .GroupBy(item => item.BackendItemId, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.MinBy(item => item.Id)!, StringComparer.Ordinal);
        return checks.Where(item => tracks.ContainsKey(item.BackendItemId)).Select(item => (Check: item, Track: tracks[item.BackendItemId]))
            .Select(item => new DamagedLibraryFile(item.Check.Id, item.Track.Id, item.Track.Title, item.Track.Artist, item.Track.Album, item.Track.FilePath,
                Ranges(item.Check), item.Check.CheckedAt, item.Check.State == LibraryFileCheckRecord.Unopened, item.Check.HiddenAt != null))
            .OrderBy(item => item.Artist, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>
    /// Queues another check of a damaged file for an administrator. Null when the file isn't marked any more; an empty
    /// id when the administrator's own media-server account can't open the song.
    /// </summary>
    public async Task<Guid?> CheckAgainAsync(string protocol, string backendInstanceId, Guid id, Guid administrator, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        if (await Marked(db, protocol, backendInstanceId, id).AsNoTracking().SingleOrDefaultAsync(token) is not { } check) return null;
        var track = await LibraryTrackAccess.Query(db, await libraryAccess.ResolveUserAsync(administrator, token))
            .Where(item => item.BackendItemId == check.BackendItemId)
            .OrderByDescending(item => item.OwnerUserId == administrator).ThenBy(item => item.Id).FirstOrDefaultAsync(token);
        if (track == null) return Guid.Empty;
        return (await jobs.EnqueueAsync(Request(track.Id, administrator, $"again:{Guid.NewGuid():N}", again: true), token)).JobId;
    }

    /// <summary>
    /// Sets a damaged file aside in the administrators' list until the file changes, or brings it back. False when it
    /// isn't marked any more.
    /// </summary>
    public async Task<bool> SetHiddenAsync(string protocol, string backendInstanceId, Guid id, bool hidden, CancellationToken token)
    {
        DateTimeOffset? since = hidden ? clock.UtcNow : null;
        await using var db = await factory.CreateDbContextAsync(token);
        return await Marked(db, protocol, backendInstanceId, id)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.HiddenAt, since), token) > 0;
    }

    internal async Task<DurableJobCompletion> CheckAsync(DurableJobClaim claim, LibraryFileCheckPayload payload, CancellationToken token)
    {
        if (claim.OwnerUserId is not { } listener) return DurableJobCompletion.Failure("library_file_check_invalid", "The file check request is invalid.");
        await using var db = await factory.CreateDbContextAsync(token);
        var access = await libraryAccess.ResolveUserAsync(listener, token);
        var track = await LibraryTrackAccess.Query(db, access).SingleOrDefaultAsync(item => item.Id == payload.LibraryTrackId, token);
        if (track == null) return NotRead(payload);
        var unopened = await Checks(db, track).AsNoTracking().AnyAsync(item => item.State == LibraryFileCheckRecord.Unopened, token);
        if (payload.Refused || unopened)
        {
            // Allstarr can often read the file when the media server can't, so only the server's own answer counts here.
            var opens = await files.ServerOpensAsync(track, token);
            if (opens == false && !unopened && await jobs.IsExecutionCurrentAsync(claim, token))
                await RecordAsync(db, track, "", LibraryFileCheckRecord.Unopened, [], claim, token);
            if (opens != true) return opens == false && !payload.Again ? DurableJobCompletion.Success() : NotRead(payload);
        }
        if (await files.VersionAsync(track, access.Context!, token) is not { } version) return NotRead(payload);
        if (!payload.Again && await Checks(db, track).AsNoTracking().AnyAsync(item => item.FileVersion == version, token))
            return DurableJobCompletion.Success();
        // A full set of conversions turns the next listener away at once, so the check never takes a place of its own.
        // It only waits until there is one to spare, then runs one file at a time at the lowest priority.
        if (!conversions.HasRoom)
            return DurableJobCompletion.WaitUntil("library_file_check_waiting", "Waiting until playback needs less.", clock.UtcNow + BusyWait);
        var (file, tooLarge) = await files.OpenAsync(track, access.Context!, token);
        AudioDamageResult result;
        using (file)
        {
            if (file == null && !tooLarge) return NotRead(payload);
            // What is already known about the file stands: it wasn't read this time.
            if (file == null && payload.Again)
                return DurableJobCompletion.Failure("library_file_too_large", "This song's file is too large to fetch from the media server for a check.");
            // Kept as unknown, so the same file isn't asked for again at every play.
            try { result = file == null ? AudioDamageResult.Unknown : await audio.CheckAsync(file.Path, token); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return DurableJobCompletion.Retry("library_file_unreadable", "The file could not be read right now.", TimeSpan.FromMinutes(10));
            }
        }
        // A file still being copied into the library reads as cut short.
        if (await files.VersionAsync(track, access.Context!, token) != version)
            return DurableJobCompletion.Retry("library_file_changed", "The file changed while it was checked.", TimeSpan.FromMinutes(10));
        if (!await jobs.IsExecutionCurrentAsync(claim, token)) return DurableJobCompletion.Cancelled();
        var state = result.State switch
        {
            AudioDamageState.Ok => LibraryFileCheckRecord.Ok,
            AudioDamageState.Damaged => LibraryFileCheckRecord.Damaged,
            _ => LibraryFileCheckRecord.Unknown
        };
        await RecordAsync(db, track, version, state, result.Ranges, claim, token);
        return DurableJobCompletion.Success();
    }

    // Nothing is known about a file that can't be reached, so nothing is stored; the next day's play asks again.
    private static DurableJobCompletion NotRead(LibraryFileCheckPayload payload) => !payload.Again ? DurableJobCompletion.Cancelled()
        : DurableJobCompletion.Failure("library_file_unreachable", "Allstarr could not read this song's file from its folder or from the media server.");

    private async Task RecordAsync(AllstarrDbContext db, LibraryTrackRecord track, string version, string state, IReadOnlyList<AudioDamageRange> ranges,
        DurableJobClaim claim, CancellationToken token)
    {
        var check = await Checks(db, track).SingleOrDefaultAsync(token);
        var news = Listed.Contains(state) && (check == null || check.FileVersion != version || check.State != state);
        if (check == null)
            db.LibraryFileChecks.Add(check = new LibraryFileCheckRecord
            {
                Id = Guid.CreateVersion7(),
                Protocol = track.Protocol,
                BackendInstanceId = track.BackendInstanceId,
                BackendItemId = track.BackendItemId
            });
        else if (check.FileVersion != version) check.HiddenAt = null;
        check.FileVersion = version;
        check.State = state;
        check.RangesJson = JsonSerializer.Serialize(ranges);
        check.CheckedAt = clock.UtcNow;
        check.Revision++;
        if (news)
            db.AuditEvents.Add(new AuditEventRecord
            {
                Id = Guid.CreateVersion7(),
                ActorUserId = claim.OwnerUserId,
                Category = "library-file-check",
                Action = state == LibraryFileCheckRecord.Damaged ? "damage.found" : "file.unopened",
                Outcome = "succeeded",
                CorrelationId = claim.CorrelationId,
                SubjectType = "library-file-check",
                SubjectId = check.Id.ToString("N"),
                DetailsJson = JsonSerializer.Serialize(new { message = Sentence(track, ranges), title = track.Title, artist = track.Artist, backendItemId = track.BackendItemId }),
                CreatedAt = clock.UtcNow
            });
        await db.SaveChangesAsync(token);
    }

    // No path: listeners who are not administrators read this too.
    internal static string Sentence(LibraryTrackRecord track, IReadOnlyList<AudioDamageRange> ranges)
    {
        static string Clock(long milliseconds) => $"{milliseconds / 60000}:{milliseconds / 1000 % 60:00}";
        var song = string.IsNullOrWhiteSpace(track.Artist) ? $"“{track.Title}”" : $"“{track.Title}” by {track.Artist}";
        if (ranges.Count == 0)
            return $"Your media server can't open the file of {song}, so it doesn't play. It may not have permission to read the file.";
        var first = ranges[0];
        var where = $"from {Clock(first.StartMs)} to {Clock(first.EndMs)}" + (ranges.Count switch
        {
            1 => "",
            2 => ", and in 1 more place",
            var count => $", and in {count - 1} more places"
        });
        return $"The file of {song} can't be read {where}. Some apps stop there and go to the next song. Nothing was changed; a fresh copy of the file fixes it.";
    }

    private static DurableJobEnqueueRequest<LibraryFileCheckPayload> Request(Guid trackId, Guid owner, string key, bool again = false,
        bool refused = false) =>
        new(LibraryFileCheckJobHandler.Type, $"library-file:{key}", new(trackId, again, refused), owner, Priority: -200, MaxAttempts: 3,
            CorrelationId: "library-file-check");

    private static IQueryable<LibraryFileCheckRecord> Checks(AllstarrDbContext db, LibraryTrackRecord track) =>
        db.LibraryFileChecks.Where(item => item.Protocol == track.Protocol && item.BackendInstanceId == track.BackendInstanceId &&
            item.BackendItemId == track.BackendItemId);

    private static IQueryable<LibraryFileCheckRecord> Marked(AllstarrDbContext db, string protocol, string backendInstanceId, Guid id) =>
        db.LibraryFileChecks.Where(item => item.Id == id && item.Protocol == protocol && item.BackendInstanceId == backendInstanceId &&
            Listed.Contains(item.State));

    private static IReadOnlyList<AudioDamageRange> Ranges(LibraryFileCheckRecord check) =>
        JsonSerializer.Deserialize<AudioDamageRange[]>(check.RangesJson) ?? [];

    // Jellyfin writes one id with or without dashes.
    private static string[] Spellings(string id) =>
        Guid.TryParse(id, out var parsed) ? new[] { id, parsed.ToString("N"), parsed.ToString("D") }.Distinct(StringComparer.Ordinal).ToArray() : [id];
}

public sealed class LibraryFileCheckJobHandler(LibraryFileDamage files) : IDurableJobHandler
{
    public const string Type = "library.file-check";
    public string JobType => Type;

    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext context, CancellationToken cancellationToken)
    {
        if (context.Claim.Payload.Deserialize<LibraryFileCheckPayload>() is not { } payload || payload.LibraryTrackId == Guid.Empty)
            return DurableJobCompletion.Failure("library_file_check_invalid", "The file check request is invalid.");
        try { return await files.CheckAsync(context.Claim, payload, cancellationToken); }
        catch (DbUpdateException)
        {
            return DurableJobCompletion.Retry("library_file_check_unsaved", "The result could not be saved right now.");
        }
    }
}

public static class LibraryFileDamageRegistration
{
    public static IServiceCollection AddLibraryFileDamage(this IServiceCollection services)
    {
        // Library files are large and come from the media server alone, so the read has its own limit and no redirects.
        services.AddHttpClient(LibraryFileSource.HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan).RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddSingleton<AudioDamageCheck>();
        services.AddSingleton<LibraryFileSource>();
        services.AddSingleton<LibraryFileDamage>();
        services.AddSingleton<LibrarySongClips>();
        services.AddSingleton<IDurableJobHandler, LibraryFileCheckJobHandler>();
        return services;
    }
}
