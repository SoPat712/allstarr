using System.Text.Json;
using allstarr.Core.Downloads;
using allstarr.Core.Jobs;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Operations;
using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Providers.MusicBrainz;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Enrichment;

public sealed record StartSongReplacement(Guid LibraryTrackId, string ProviderId, string ExternalId, string Reason);

public sealed record SongReplacementPayload(Guid ReplacementId);

/// <summary>The service song chosen to take the old one's place, as its service describes it.</summary>
public sealed record SongReplacementSong(string Title, string Artist, string? Album, string? Isrc, string? Rating, long? DurationMilliseconds);

/// <summary>What one of the two files is. <c>Rating</c> is explicit, clean or null; <c>Check</c> is what the sound check found, for the new one.</summary>
public sealed record SongReplacementFile(string Format, string? Codec, int? BitDepth, int? SampleRate, int? Bitrate, double? DurationSeconds,
    long Size, string? Isrc, string? Rating, bool HasLyrics, string? Check = null);

public sealed record SongReplacementView(Guid Id, string State, string? Message, string Reason, Guid LibraryTrackId, string BackendItemId,
    string Title, string Artist, string? Album, string ProviderId, string ExternalId, SongReplacementSong Song, string Path,
    SongReplacementFile? Old, SongReplacementFile? New, DateTimeOffset CreatedAt, DateTimeOffset? ReplacedAt, DateTimeOffset? OldDeletedAt)
{
    public bool Working { get; init; }
    /// <summary>The last swap or put-back didn't happen, and <c>Message</c> says why.</summary>
    public bool LastTryFailed { get; init; }
    public bool CanReplace { get; init; }
    public bool CanRetry { get; init; }
    public bool CanDiscard { get; init; }
    public bool CanUndo { get; init; }
    public bool CanDeleteOld { get; init; }
}

/// <summary>Lyrics for the compare screen. <c>Timing</c> is word, line or none.</summary>
public sealed record SongReplacementLyrics(string Timing, IReadOnlyList<TimedLyricLine> Lines);

/// <summary>Why something about a replacement can't be done, in words for the person who asked.</summary>
public sealed class SongReplacementException(string message, int status = 409) : InvalidOperationException(message)
{
    public int Status { get; } = status;
}

/// <summary>
/// Replaces one library song with a version from a service, for administrators. The new file is downloaded, tagged like the
/// old one and kept outside the library until somebody compared the two and approved it. The old file then goes to the
/// holding folder of its library folder and the new one takes its place; it can be put back until it is deleted for good.
/// </summary>
public sealed partial class SongReplacements(IDbContextFactory<AllstarrDbContext> factory, DurableJobQueue jobs, PromotionRoots roots,
    LibraryFileLyrics fileLyrics, PromotionProfiles profiles, IBackendLibraryAccessResolver libraryAccess, IProtocolProviderGateway providers,
    ITrackIdentityService identities, ISongReplacementAudio audio, ISongReplacementDownloads downloads,
    ProviderDownloadWorkspaceOptions workspaces, IManagedFileOperations files, IPlatformClock clock, PromotionReplayGain? replayGain = null,
    IProtocolLyricsResolver? lyrics = null, IMusicBrainzCatalogClient? musicBrainz = null, IPlaybackMetadataResolver? artwork = null,
    MediaConversionGate? conversions = null, ILogger<SongReplacements>? logger = null, ISongPlaylists? playlists = null) : IDurableJobHandler
{
    public const string JobType = "library.replace-song";
    private const string Category = "song-replacement";
    public const string Clean = "clean", Version = "version", Damaged = "damaged";
    internal const string Preparing = "preparing", Ready = "ready", Replacing = "replacing", Replaced = "replaced", Restoring = "restoring", Failed = "failed";
    private static readonly string[] Reasons = [Clean, Version, Damaged];
    // One file is moved at a time, and nothing is decided about a replacement while its files move.
    private readonly SemaphoreSlim moving = new(1, 1);
    string IDurableJobHandler.JobType => JobType;

    /// <summary>The swap uses the music folders and the handover that adding songs to the library does, which are Jellyfin's.</summary>
    public static bool Supports(ProtocolExecutionContext context) => context.Protocol == ProtocolKind.Jellyfin;

    public async Task<SongReplacementView> StartAsync(ProtocolExecutionContext context, StartSongReplacement request, CancellationToken token)
    {
        var administrator = Administrator(context);
        if (!Supports(context)) throw new SongReplacementException("Replacing songs works with Jellyfin only.", 400);
        if (!Reasons.Contains(request.Reason, StringComparer.Ordinal))
            throw new SongReplacementException("Choose what's wrong with the song you have.", 400);
        if (string.IsNullOrWhiteSpace(request.ProviderId) || string.IsNullOrWhiteSpace(request.ExternalId))
            throw new SongReplacementException("Choose the version you want instead.", 400);
        await using var db = await factory.CreateDbContextAsync(token);
        var track = await LibraryTrackAccess.Query(db, context, await libraryAccess.ResolveAsync(context, token))
            .SingleOrDefaultAsync(item => item.Id == request.LibraryTrackId, token)
            ?? throw new SongReplacementException("This song isn't in your library any more.", 404);
        var path = await fileLyrics.LocalPathAsync(track.FilePath, token);
        switch (fileLyrics.WriteProblem(path))
        {
            case LibraryFileLyrics.Unreachable:
                throw new SongReplacementException("Allstarr can't reach this song's file. Set up its music folder under Settings → Library first.");
            case LibraryFileLyrics.ReadOnly:
                throw new SongReplacementException("Allstarr can only read this song's folder. Let it write there to replace the file.");
        }
        var root = (await roots.ReadAsync(token)).Select(item => Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.Path)))
            .Where(item => path!.StartsWith(item + Path.DirectorySeparatorChar, StringComparison.Ordinal)).MaxBy(item => item.Length)
            ?? throw new SongReplacementException("Allstarr can't reach this song's file. Set up its music folder under Settings → Library first.");
        if (await db.SongReplacements.AnyAsync(item => item.LibraryPath == path && item.State != Replaced, token))
            throw new SongReplacementException("This song already has a replacement waiting for you.");
        var song = await SongAsync(context, request) ?? throw new SongReplacementException("The service doesn't have that song any more.", 404);
        var now = clock.UtcNow;
        var row = new SongReplacementRecord
        {
            Id = Guid.CreateVersion7(),
            Protocol = track.Protocol,
            BackendInstanceId = track.BackendInstanceId,
            BackendLibraryId = track.BackendLibraryId,
            BackendItemId = track.BackendItemId,
            LibraryTrackId = track.Id,
            RequestedByUserId = administrator,
            Title = Clip(track.Title, 500)!,
            Artist = Clip(track.Artist, 500)!,
            Album = Clip(track.Album, 500),
            Reason = request.Reason,
            ProviderId = request.ProviderId,
            ExternalId = request.ExternalId,
            SongJson = JsonSerializer.Serialize(song),
            RootPath = root,
            LibraryPath = path!,
            OldRecordingId = track.CanonicalRecordingId,
            State = Preparing,
            Message = "Waiting to get the new version.",
            CreatedAt = now,
            UpdatedAt = now
        };
        db.SongReplacements.Add(row);
        await QueueAsync(db, row, token);
        return View(row, null);
    }

    public async Task<IReadOnlyList<SongReplacementView>> ListAsync(ProtocolExecutionContext context, CancellationToken token)
    {
        Administrator(context);
        await using var db = await factory.CreateDbContextAsync(token);
        var rows = await Mine(db, context).AsNoTracking().OrderByDescending(item => item.CreatedAt).ToArrayAsync(token);
        var ids = rows.Select(item => item.JobId).ToArray();
        var last = await db.Jobs.AsNoTracking().Where(item => ids.Contains(item.Id)).ToDictionaryAsync(item => item.Id, token);
        return rows.Select(item => View(item, item.JobId is { } job ? last.GetValueOrDefault(job) : null)).ToArray();
    }

    public async Task<SongReplacementView> GetAsync(ProtocolExecutionContext context, Guid id, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var row = await FindAsync(db, context, id, token);
        return View(row, await db.Jobs.AsNoTracking().SingleOrDefaultAsync(item => item.Id == row.JobId, token));
    }

    /// <summary>Swaps the new file in, after somebody compared the two.</summary>
    public Task<SongReplacementView> ApproveAsync(ProtocolExecutionContext context, Guid id, CancellationToken token) =>
        QueueStepAsync(context, id, Ready, Replacing, "Waiting to swap the files.", token);

    /// <summary>Puts the old file back. The new one waits outside the library again, so the choice stays open.</summary>
    public async Task<SongReplacementView> UndoAsync(ProtocolExecutionContext context, Guid id, CancellationToken token)
    {
        await using (var db = await factory.CreateDbContextAsync(token))
        {
            var row = await FindAsync(db, context, id, token);
            if (row.HeldPath == null) throw new SongReplacementException("The old file is gone for good, so it can't come back.");
            if (await db.SongReplacements.AnyAsync(item => item.Id != row.Id && item.LibraryPath == row.PlacedPath &&
                    (item.State == Replacing || item.State == Replaced || item.State == Restoring), token))
                throw new SongReplacementException("This song was replaced again since. Undo the newer one first.");
        }
        return await QueueStepAsync(context, id, Replaced, Restoring, "Waiting to put the old file back.", token);
    }

    /// <summary>Starts again where a replacement stopped.</summary>
    public async Task<SongReplacementView> RetryAsync(ProtocolExecutionContext context, Guid id, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var row = await FindAsync(db, context, id, token);
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(item => item.Id == row.JobId, token);
        if (!View(row, job).CanRetry) throw Changed();
        if (row.State == Failed) row.State = Preparing;
        row.Message = "Waiting to try again.";
        await QueueAsync(db, row, token);
        return View(row, null);
    }

    /// <summary>Drops a replacement whose files were not swapped, with the new file. The library was never touched.</summary>
    public async Task DiscardAsync(ProtocolExecutionContext context, Guid id, CancellationToken token)
    {
        await moving.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var row = await FindAsync(db, context, id, token);
            if (row.State is not (Preparing or Ready or Failed)) throw Changed();
            if (row.HeldPath is { } held && File.Exists(held))
                throw new SongReplacementException("Your old file is still in the holding folder, because another file has its place. Move that one away and try the swap again.");
            if (row.State == Preparing && row.JobId is { } job) await jobs.RequestCancellationAsync(job, row.RequestedByUserId, token);
            db.SongReplacements.Remove(row);
            await db.SaveChangesAsync(token);
            DeleteFolder(Workspace(row.Id));
            DeleteFolder(SetAside(row));
            DeleteWhenEmpty(Holding(row));
        }
        catch (DbUpdateConcurrencyException) { throw Changed(); }
        finally { moving.Release(); }
    }

    /// <summary>Deletes the old file from the holding folder. Nothing brings it back afterwards.</summary>
    public async Task<SongReplacementView> DeleteOldAsync(ProtocolExecutionContext context, Guid id, CancellationToken token)
    {
        await moving.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var row = await FindAsync(db, context, id, token);
            if (row.State != Replaced || row.HeldPath == null) throw Changed();
            DeleteFolder(Holding(row));
            if (File.Exists(row.HeldPath)) throw new SongReplacementException("The old file couldn't be deleted. Check that Allstarr can write in the music folder.");
            DeleteFolder(Workspace(row.Id));
            row.HeldPath = null;
            row.OldDeletedAt = clock.UtcNow;
            row.Message = "Replaced. The old file is deleted.";
            row.JobId = null;
            Touch(row);
            db.AuditEvents.Add(Audit(row, "song.old-file-deleted", Administrator(context)));
            await db.SaveChangesAsync(token);
            return View(row, null);
        }
        catch (DbUpdateConcurrencyException) { throw Changed(); }
        finally { moving.Release(); }
    }

    /// <summary>The old or the new file, wherever it is now, in a form every browser plays. Null when there is none yet.</summary>
    public async Task<string?> AudioAsync(ProtocolExecutionContext context, Guid id, bool old, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var row = await FindAsync(db, context, id, token);
        var file = Current(row, old);
        if (file == null || !File.Exists(file)) return null;
        PromotionRoots.RejectLinks(file);
        var playable = Preview(row.Id, old);
        return File.Exists(playable) ? playable : file;
    }

    public async Task<SongReplacementLyrics> LyricsAsync(ProtocolExecutionContext context, Guid id, bool old, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var row = await FindAsync(db, context, id, token);
        var text = Current(row, old) is { } file ? await Task.Run(() => LyricsOf(file), token) : null;
        if (text == null) return new("none", []);
        var lines = MusicLyrics.ParseSyncedLines(text);
        return lines.Count == 0
            ? new("none", text.Split('\n').Select(line => new TimedLyricLine(0, line.Trim())).ToArray())
            : new(lines.Any(line => line.Cues is { Count: > 0 }) ? "word" : "line", lines);
    }

    private async Task<SongReplacementView> QueueStepAsync(ProtocolExecutionContext context, Guid id, string from, string to, string message,
        CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var row = await FindAsync(db, context, id, token);
        if (row.State != from) throw Changed();
        row.State = to;
        row.Message = message;
        row.RequestedByUserId = Administrator(context);
        await QueueAsync(db, row, token);
        return View(row, null);
    }

    // The step and the work that carries it out are saved together, so neither can be there without the other.
    private async Task QueueAsync(AllstarrDbContext db, SongReplacementRecord row, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        try
        {
            Touch(row);
            row.JobId = (await jobs.EnqueueInExistingTransactionAsync(db, new DurableJobEnqueueRequest<SongReplacementPayload>(JobType,
                $"replacement:{row.Id:N}:{row.Revision}", new(row.Id), row.RequestedByUserId, MaxAttempts: 3, MaxDeferrals: 10000,
                CorrelationId: Category), token)).JobId;
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
        }
        catch (DbUpdateConcurrencyException) { throw Changed(); }
    }

    private async Task<SongReplacementSong?> SongAsync(ProtocolExecutionContext context, StartSongReplacement request)
    {
        Song? song;
        try { song = await providers.GetExactSongAsync(context, request.ProviderId, request.ExternalId); }
        catch (UnauthorizedAccessException) { throw new SongReplacementException("That service is turned off for you.", 403); }
        catch (Exception error) when (error is HttpRequestException or TimeoutException or InvalidOperationException)
        {
            throw new SongReplacementException("The service didn't answer. Try again in a moment.", 503);
        }
        return song == null ? null : new(Clip(song.Title, 500)!, Clip(song.Artist, 500) ?? "", Clip(song.Album, 500), Clip(song.Isrc, 32),
            Rating(song.ExplicitContentLyrics), song.PreciseDuration is { } precise && precise > TimeSpan.Zero
                ? (long)precise.TotalMilliseconds : song.Duration is > 0 ? song.Duration * 1000L : null);
    }

    internal static string? Rating(int? code) => code switch { 1 => "explicit", 3 => "clean", _ => null };

    private static IQueryable<SongReplacementRecord> Mine(AllstarrDbContext db, ProtocolExecutionContext context)
    {
        var protocol = context.Protocol.ToString().ToLowerInvariant();
        return db.SongReplacements.Where(item => item.Protocol == protocol && item.BackendInstanceId == context.BackendInstanceId);
    }

    private static async Task<SongReplacementRecord> FindAsync(AllstarrDbContext db, ProtocolExecutionContext context, Guid id, CancellationToken token)
    {
        Administrator(context);
        return await Mine(db, context).SingleOrDefaultAsync(item => item.Id == id, token)
            ?? throw new SongReplacementException("This replacement isn't on the list any more.", 404);
    }

    private static Guid Administrator(ProtocolExecutionContext context) => context.Principal is { IsAdministrator: true } principal ? principal.UserId
        : throw new UnauthorizedAccessException("Only an administrator replaces library songs.");

    private static SongReplacementException Changed() => new("This replacement changed in the meantime. Reload the page.");

    private static bool Working(SongReplacementRecord row) => row.State is Preparing or Replacing or Restoring;

    // A replacement whose work ended without saying so, as after three crashes in a row, says it stopped and can go on.
    private static SongReplacementView View(SongReplacementRecord row, DurableJobRecord? job)
    {
        var stopped = Working(row) && job?.State is DurableJobState.Failed or DurableJobState.Cancelled;
        return new(row.Id, row.State, stopped ? job!.LastErrorMessage ?? "This stopped part way. Try again to finish it." : row.Message, row.Reason,
            row.LibraryTrackId, row.BackendItemId, row.Title, row.Artist, row.Album, row.ProviderId, row.ExternalId,
            JsonSerializer.Deserialize<SongReplacementSong>(row.SongJson)!, Path.GetRelativePath(row.RootPath, row.PlacedPath ?? row.LibraryPath),
            Facts(row.OldFactsJson), Facts(row.NewFactsJson), row.CreatedAt, row.ReplacedAt, row.OldDeletedAt)
        {
            Working = Working(row) && !stopped,
            LastTryFailed = row.State is Ready or Replaced && job?.State == DurableJobState.Failed,
            CanReplace = row.State == Ready,
            CanRetry = stopped || row.State == Failed,
            CanDiscard = row.State is Preparing or Ready or Failed,
            CanUndo = row.State == Replaced && row.HeldPath != null,
            CanDeleteOld = row.State == Replaced && row.HeldPath != null
        };
    }

    private static SongReplacementFile? Facts(string? json) =>
        string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<SongReplacementFile>(json);

    private void Touch(SongReplacementRecord row)
    {
        row.UpdatedAt = clock.UtcNow;
        row.Revision++;
    }

    private AuditEventRecord Audit(SongReplacementRecord row, string action, Guid? actor, string outcome = "succeeded") => new()
    {
        Id = Guid.CreateVersion7(),
        ActorUserId = actor,
        Category = Category,
        Action = action,
        Outcome = outcome,
        CorrelationId = Category,
        SubjectType = "library-item",
        SubjectId = row.BackendItemId,
        DetailsJson = JsonSerializer.Serialize(new { replacementId = row.Id, providerId = row.ProviderId, reason = row.Reason }),
        CreatedAt = clock.UtcNow
    };

    // Where the two files are now: the old one leaves the library for the holding folder as the new one goes in.
    private static string? Current(SongReplacementRecord row, bool old) => row.State == Replaced
        ? old ? row.HeldPath : row.PlacedPath
        : old ? row.HeldPath is { } held && File.Exists(held) ? held : row.LibraryPath : row.NewPath;

    private string Workspace(Guid id) => Path.Combine(Path.GetFullPath(workspaces.RootPath), "replacements", id.ToString("N"));
    private string Preview(Guid id, bool old) => Path.Combine(Workspace(id), old ? "old-preview.flac" : "new-preview.flac");
    private static string Holding(SongReplacementRecord row) => Path.Combine(row.RootPath, LibraryDuplicates.HoldingFolder, row.Id.ToString("N"));
    // Where the new file waits after an undo, inside the replacement's own holding folder.
    private static string SetAside(SongReplacementRecord row) => Path.Combine(Holding(row), "new");

    private static string? Clip(string? value, int length) => value == null || value.Length <= length ? value : value[..length];

    // Only folders named after a replacement are deleted: its private workspace and its own part of the holding folder.
    private void DeleteFolder(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return;
            PromotionRoots.RejectLinks(path);
            Directory.Delete(path, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning("A song replacement's own folder was not removed ({ErrorType})", error.GetType().Name);
        }
    }

    private static void DeleteWhenEmpty(string path)
    {
        try { if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
