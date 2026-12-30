using System.Globalization;
using System.Security.Cryptography;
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
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Enrichment;

public sealed partial class LibraryPromotionService
{
    internal static PromotionAlbumPlan? ReadAlbum(PromotionRunRecord run)
    {
        using var json = JsonDocument.Parse(run.PlanJson);
        return json.RootElement.TryGetProperty("Version", out var version) && version.GetInt32() == 2
            ? JsonSerializer.Deserialize<PromotionAlbumPlan>(run.PlanJson) : null;
    }

    private static void HydrateTracks(PromotionRunRecord run) => run.Tracks = ReadAlbum(run)?.Tracks ?? [];

    private static async Task ProjectHandoverAsync(AllstarrDbContext db, PromotionRunRecord run, CancellationToken token)
    {
        var album = ReadAlbum(run);
        if (album == null) return;
        var legacyRefresh = !run.Tracks.Any(item => item.RefreshJobId != null);
        var refreshIds = run.Tracks.Select(item => item.RefreshJobId ?? (legacyRefresh ? album.RefreshJobId : null))
            .OfType<Guid>().Distinct().ToArray();
        var refreshes = await db.Jobs.AsNoTracking().Where(item => refreshIds.Contains(item.Id) && item.OwnerUserId == run.OwnerUserId)
            .ToDictionaryAsync(item => item.Id, token);
        var keys = refreshIds.Select(id => $"promotion-refresh:{id:N}").ToArray();
        var links = await db.Jobs.AsNoTracking().Where(item => item.Type == allstarr.Core.Matching.LibraryRecordingLinkQueue.JobType &&
            item.OwnerUserId == run.OwnerUserId && keys.Contains(item.IdempotencyKey)).ToDictionaryAsync(item => item.IdempotencyKey, token);
        var correlations = links.Values.Select(item => item.CorrelationId).ToArray();
        var confirmations = await ReadHandoverConfirmationsAsync(db, correlations, token);
        foreach (var track in run.Tracks.Where(item => item.ManagedFileId != null || item.Steps.Any(step => step.Name == "Dedupe")))
        {
            var id = track.RefreshJobId ?? (legacyRefresh ? album.RefreshJobId : null);
            if (id == null || !refreshes.TryGetValue(id.Value, out var refresh)) continue;
            var link = links.GetValueOrDefault($"promotion-refresh:{id.Value:N}");
            var confirmed = link?.State == DurableJobState.Succeeded || link != null && confirmations.Contains((link.CorrelationId, track.RecordingId));
            track.Steps.RemoveAll(item => item.Name is "Refresh" or "Handover");
            track.Steps.Add(new("Refresh", refresh.State == DurableJobState.Succeeded ? "Complete" : refresh.State.ToString(),
                refresh.State == DurableJobState.Succeeded ? "The backend accepted the refresh request." : "Waiting for the backend refresh request."));
            track.Steps.Add(new("Handover", confirmed ? "Complete" : link?.State.ToString() ?? "Pending",
                confirmed ? "The library links and listener handover are confirmed." : link?.LastErrorMessage ?? "Waiting for confirmed library links."));
        }
    }

    private static async Task<HashSet<(string, Guid)>> ReadHandoverConfirmationsAsync(AllstarrDbContext db, string[] correlations, CancellationToken token)
    {
        var audits = await db.AuditEvents.AsNoTracking().Where(item => item.Action == "promotion.handover-confirmed" &&
            correlations.Contains(item.CorrelationId)).Select(item => new { item.CorrelationId, item.DetailsJson }).ToArrayAsync(token);
        return audits.Select(item => (item.CorrelationId, JsonSerializer.Deserialize<Dictionary<string, Guid>>(item.DetailsJson)!["RecordingId"])).ToHashSet();
    }

    private async Task<PromotionPreview> PreviewAlbumAsync(ProtocolExecutionContext context, PromoteSongRequest request, CancellationToken token, IReadOnlyList<Song>? savedSongs = null)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        await AuthorizeAsync(db, context, token);
        var access = await libraryAccess.ResolveAsync(context, token);
        var profile = (await (profiles ?? new PromotionProfiles(factory)).GetMineAsync(context, token)).Values;
        var root = await roots.RequireAsync(request.RootId == Guid.Empty ? profile.LibraryRootId ?? Guid.Empty : request.RootId, token);
        var library = string.IsNullOrWhiteSpace(request.BackendLibraryId) ? root.BackendLibraryId : request.BackendLibraryId;
        if (library == null || !access.Allows(library)) throw new UnauthorizedAccessException();
        if (root.BackendLibraryId != library) throw new PromotionException(PromotionFailure.LibraryFolderMismatch);
        if (!profile.NamingConfirmed) throw new PromotionException(PromotionFailure.NamingPatternNotSelected);
        var songs = savedSongs ?? await promotionCatalog.ResolveAsync(context, request.RecordingId, Unit(request, profile), token);
        if (songs.Count is 0 or > 256) throw new PromotionException(PromotionFailure.InvalidRequest);
        var opened = songs.FirstOrDefault(song => song.CanonicalRecordingId == request.RecordingId)
            ?? throw new PromotionException(PromotionFailure.InvalidRequest);
        var already = 0;
        foreach (var song in songs.DistinctBy(song => song.CanonicalRecordingId))
            if (song.CanonicalRecordingId is { } id && await AlreadyInLibraryAsync(db, context, library,
                    new PromotionTrack { RecordingId = id, Song = song }, token)) already++;
        var stored = identities == null ? [] : await identities.GetStoredSongsAsync(context.RequireActor(), request.RecordingId.ToString("D"), token);
        var candidates = CandidateSources(profile, stored.Append(opened)).OrderByDescending(song =>
            PromotionQuality.Accepts(profile, song.Codec, song.BitDepth, song.SampleRate) ? 2 :
            string.IsNullOrWhiteSpace(song.Codec) || song.SampleRate == null ||
                PromotionQuality.IsLossless(song.Codec) && song.BitDepth == null ? 1 : 0).ToArray();
        var best = candidates.FirstOrDefault(song => PromotionQuality.Accepts(profile, song.Codec, song.BitDepth, song.SampleRate));
        var destination = await PromotionDestinationNaming.ResolveAsync(db, context, access, root, profile, opened, request.NamingYear, token);
        // Adding checks every song's folder, so the preview does too: a song that needs a folder choice or cannot be
        // named shows here and not as a refusal once the add starts.
        foreach (var song in songs.DistinctBy(song => song.CanonicalRecordingId).Where(song => song.CanonicalRecordingId != opened.CanonicalRecordingId))
        {
            var other = await PromotionDestinationNaming.ResolveAsync(db, context, access, root, profile, song, request.NamingYear, token);
            if (other.RequiresChoice && !destination.RequiresChoice) destination = other;
            var relative = PromotionNaming.RenderForPromotion(profile.NamingScript, PromotionSongFields.FromSong(song, namingYear: request.NamingYear)).RelativePath
                ?? throw new ArgumentException("The naming script does not produce a safe path.");
            PromotionRoots.RejectLinks(PromotionNaming.ContainedPath(root.Path, relative));
        }
        var fields = PromotionSongFields.FromSong(opened, namingYear: request.NamingYear ??
            (destination.RequiresChoice ? destination.Choices.FirstOrDefault()?.Year : null));
        var pathKnown = false;
        if (best?.BitDepth is { } bits && best.SampleRate is { } rate)
        {
            var converts = PromotionQuality.IsLossless(best.Codec) &&
                (bits > profile.HiResCeiling.MaxBitDepth || rate > profile.HiResCeiling.MaxSampleRate);
            var format = new allstarr.Models.Domain.Song
            {
                Codec = converts ? "flac" : best.Codec,
                Container = converts ? "flac" : best.Container,
                BitDepth = converts ? Math.Min(bits, profile.HiResCeiling.MaxBitDepth) : bits,
                SampleRate = converts ? Math.Min(rate, profile.HiResCeiling.MaxSampleRate) : rate
            };
            var quality = PromotionSongFields.FromSong(format);
            fields["_extension"] = quality["_extension"];
            fields["_quality"] = quality["_quality"];
            pathKnown = !string.IsNullOrWhiteSpace(format.Container);
        }
        var rendered = PromotionNaming.RenderForPromotion(profile.NamingScript, fields);
        if (rendered.RelativePath == null) throw new ArgumentException("The naming script does not produce a safe path.");
        var path = PromotionNaming.ContainedPath(root.Path, rendered.RelativePath);
        PromotionRoots.RejectLinks(path);
        static string Rate(int value) => (value == 44100 ? 44 : value / 1000.0).ToString("0.#", CultureInfo.InvariantCulture);
        var floor = $"{profile.QualityFloor.CodecFamily} {profile.QualityFloor.MinBitDepth}/{Rate(profile.QualityFloor.MinSampleRate)}";
        var ceiling = $"{profile.HiResCeiling.MaxBitDepth}/{Rate(profile.HiResCeiling.MaxSampleRate)}";
        var copies = candidates.Select(song =>
        {
            var meets = PromotionQuality.Accepts(profile, song.Codec, song.BitDepth, song.SampleRate);
            var unknown = string.IsNullOrWhiteSpace(song.Codec) || song.SampleRate == null ||
                PromotionQuality.IsLossless(song.Codec) && song.BitDepth == null;
            return new PromotionCopyPreview(song.ExternalProvider!, song.Codec, song.BitDepth, song.SampleRate,
                song == best ? "meets-your-floor" : meets || unknown ? "fallback" : "skipped-below-floor",
                song == best ? $"Your floor is {floor} · keeps hi-res up to {ceiling}" :
                meets ? $"Next choice if {best!.ExternalProvider} fails" :
                unknown ? $"Source format unknown · the downloaded file must meet {floor}" :
                "Below your floor · never used for the library");
        }).ToArray();
        var steps = ProfileSteps(profile);
        return new(pathKnown && !destination.RequiresChoice ? path : "", steps.Where(step => step.Enabled).Select(step => step.Title).ToArray(), 0)
        {
            Album = AlbumSummary(opened, songs.Count),
            RequiresDestinationChoice = destination.RequiresChoice,
            DestinationChoices = destination.Choices,
            NamingYear = request.NamingYear,
            AlreadyInLibrary = already,
            BestCopies = copies,
            ProfileSteps = steps,
            BackendLibraryId = library,
            RootId = root.Id
        };
    }

    private static string Unit(PromoteSongRequest request, PromotionProfile profile) => (request.Unit ?? profile.DefaultUnit) switch
    {
        "song" => "song",
        "album" => "album",
        _ => throw new ArgumentException("Choose album or song.")
    };

    // Creating a run never waits for the gate a running addition holds for its whole pass. Its callers hold the request
    // gate, which keeps two creations of one addition apart.
    private async Task<PromotionRunRecord> StartRunAsync(ProtocolExecutionContext context, PromoteSongRequest request, CancellationToken token,
        IReadOnlyList<allstarr.Models.Domain.Song>? savedSongs = null, Guid? requestId = null, Guid? approver = null,
        AuditEventRecord? clientReceipt = null)
    {
        if (request.RecordingId == Guid.Empty || string.IsNullOrWhiteSpace(request.BackendLibraryId) ||
            string.IsNullOrWhiteSpace(request.RequestKey) || request.RequestKey.Length > 100)
            throw new ArgumentException("A recording, library and request key are required.");
        await using var db = await factory.CreateDbContextAsync(token);
        await AuthorizeAsync(db, context, token);
        var owner = context.Principal!.UserId;
        var json = JsonSerializer.Serialize(request);
        var existing = await db.Set<PromotionRunRecord>().SingleOrDefaultAsync(item => item.OwnerUserId == owner && item.RequestKey == request.RequestKey, token);
        if (existing != null)
        {
            if (existing.RequestJson != json) throw new PromotionException(PromotionFailure.PromotionChanged);
            HydrateTracks(existing);
            return existing;
        }
        var access = await libraryAccess.ResolveAsync(context, token);
        if (!access.Allows(request.BackendLibraryId)) throw new UnauthorizedAccessException();
        var profile = (await (profiles ?? new PromotionProfiles(factory)).GetMineAsync(context, token)).Values;
        var root = await roots.RequireAsync(request.RootId == Guid.Empty ? profile.LibraryRootId ?? Guid.Empty : request.RootId, token, backendLibraryId: request.BackendLibraryId);
        if (!profile.NamingConfirmed) throw new PromotionException(PromotionFailure.NamingPatternNotSelected);
        var songs = savedSongs ?? await promotionCatalog.ResolveAsync(context, request.RecordingId, Unit(request, profile), token);
        if (songs.Count is 0 or > 256 || songs.Any(song => song.CanonicalRecordingId is null || song.CanonicalRecordingId == Guid.Empty))
            throw new PromotionException(PromotionFailure.InvalidRequest);
        var tracks = new List<PromotionTrack>();
        foreach (var song in songs.DistinctBy(song => song.CanonicalRecordingId))
        {
            var track = new PromotionTrack { RecordingId = song.CanonicalRecordingId!.Value, Song = song };
            if (await AlreadyInLibraryAsync(db, context, request.BackendLibraryId, track, token))
            {
                track.Outcome = "Skipped";
                track.Reason = track.LibraryCopyItemId == null ? EarlierFileReason : "This recording or ISRC is already in the backend library.";
                track.Steps.Add(new("Dedupe", "Skipped", track.Reason));
            }
            var destination = await PromotionDestinationNaming.ResolveAsync(db, context, access, root, profile, song, request.NamingYear, token);
            if (destination.RequiresChoice) throw new PromotionException(PromotionFailure.DestinationChoiceRequired);
            var rendered = PromotionNaming.RenderForPromotion(profile.NamingScript, PromotionSongFields.FromSong(song, namingYear: request.NamingYear));
            if (rendered.RelativePath == null) throw new ArgumentException("The naming script does not produce a safe path.");
            PromotionRoots.RejectLinks(PromotionNaming.ContainedPath(root.Path, rendered.RelativePath));
            tracks.Add(track);
        }
        var id = Guid.CreateVersion7();
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var queued = await jobs.EnqueueInExistingTransactionAsync(db, new DurableJobEnqueueRequest<Guid>(JobType,
            $"promotion:{id:N}", id, owner, MaxAttempts: 3, MaxDeferrals: 10000), token);
        var run = new PromotionRunRecord
        {
            Id = id,
            OwnerUserId = owner,
            JobId = queued.JobId,
            RequestKey = request.RequestKey,
            RequestJson = json,
            RootPath = root.Path,
            PlanJson = JsonSerializer.Serialize(new PromotionAlbumPlan(profile, tracks)
            {
                MusicBrainzUnansweredAt = profile.MusicBrainzTags && PromotionCatalog.MusicBrainzUnanswered(songs)
                    ? (time ?? TimeProvider.System).GetUtcNow() : null
            }),
            CreatedAt = DateTimeOffset.UtcNow,
            Step = "Acquire",
            Reason = "Waiting to acquire the release tracks.",
            Tracks = tracks
        };
        db.Add(run);
        AttachClientReceipt(db, clientReceipt, run.Id);
        if (requestId is { } approvalId) await LinkApprovedRequestAsync(db, approvalId, run, approver, token);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        await PublishRunAsync(run, token);
        return run;
    }

    private async Task<bool> AlreadyInLibraryAsync(AllstarrDbContext db, ProtocolExecutionContext context, string library,
        PromotionTrack track, CancellationToken token)
    {
        track.LibraryCopyItemId = await LibraryCopyAsync(db, context, library, track, token);
        if (track.LibraryCopyItemId != null) return true;
        track.DestinationPath = await EarlierAdditionFileAsync(db, library, track.RecordingId, token);
        return track.DestinationPath != null;
    }

    private const string EarlierFileReason = "An earlier addition already saved this song to the library folder.";

    // The file an earlier addition of this song wrote to this library's folder, while it is still there. The media
    // server may not list it yet, or not under this song; adding the song again would only write a second copy beside it.
    private async Task<string?> EarlierAdditionFileAsync(AllstarrDbContext db, string library, Guid recordingId, CancellationToken token)
    {
        var folders = (await roots.ReadAsync(token)).Where(root => root.BackendLibraryId == library).Select(root => root.Id).ToArray();
        if (folders.Length == 0) return null;
        var suffix = ":" + recordingId.ToString("N");
        var paths = await (from reference in db.ManagedFileReferences.AsNoTracking()
                           join file in db.ManagedFiles.AsNoTracking() on reference.ManagedFileId equals file.Id
                           where reference.ReleasedAt == null && reference.ReferenceKey.StartsWith("promotion:") &&
                               reference.ReferenceKey.EndsWith(suffix) && file.RemovedAt == null && file.IsManaged && folders.Contains(file.RootId)
                           select file.CanonicalPath).Distinct().OrderBy(path => path).Take(20).ToArrayAsync(token);
        return paths.FirstOrDefault(File.Exists);
    }

    // The media server's id of a copy of this song the library already holds, by recording, ISRC or MusicBrainz id.
    private async Task<string?> LibraryCopyAsync(AllstarrDbContext db, ProtocolExecutionContext context, string library,
        PromotionTrack track, CancellationToken token)
    {
        var isrc = track.Song.Isrc?.Replace("-", "", StringComparison.Ordinal).Trim().ToUpperInvariant();
        var mbid = track.Song.ProviderIds.GetValueOrDefault("musicbrainz_recordingid");
        var copies = await LibraryTrackAccess.Query(db, context, await libraryAccess.ResolveAsync(context, token)).Where(item =>
            item.BackendInstanceId == context.BackendInstanceId && item.BackendLibraryId == library &&
            (item.CanonicalRecordingId == track.RecordingId || isrc != null && isrc != "" && item.Isrc != null &&
                item.Isrc.Replace("-", "").ToUpper() == isrc || mbid != null && item.MusicBrainzRecordingId == mbid))
            .Select(item => item.BackendItemId).Distinct().OrderBy(item => item).Take(50).ToArrayAsync(token);
        if (copies.Length == 0 || scanners == null) return copies.FirstOrDefault();
        // The index keeps a song after it is deleted from the media server. A copy the server no longer has is not in
        // the library, or a deleted song could never be added again.
        try
        {
            var gone = await scanners.Resolve(context.Protocol).GoneAsync(context, library, copies, token);
            return copies.FirstOrDefault(copy => !gone.Contains(copy));
        }
        catch (Exception error) when (error is HttpRequestException or NotSupportedException ||
            error is OperationCanceledException && !token.IsCancellationRequested)
        {
            return copies[0];
        }
    }

    public async Task<PromotionRunRecord> ReviewAsync(ProtocolExecutionContext context, Guid runId, Guid recordingId,
        string action, string? reason, CancellationToken token = default)
    {
        if (action is not ("try-next-source" or "add-anyway" or "skip") ||
            action == "add-anyway" && (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 500))
            throw new ArgumentException("Choose a review action and explain any quality override.");
        using (await ChangeAsync(context, runId, token))
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var run = await OwnedAsync(db, context, runId, token);
            var album = ReadAlbum(run) ?? throw new PromotionException(PromotionFailure.InvalidRequest);
            var track = album.Tracks.SingleOrDefault(item => item.RecordingId == recordingId) ?? throw new KeyNotFoundException();
            if (run.Outcome == "Cancelled" || track.Outcome != "Needs review") throw new PromotionException(PromotionFailure.PromotionChanged);
            if (action == "add-anyway" && (track.ArtifactId == null || track.Step != "Quality" || track.QualityCheck == null ||
                track.QualityCheck.Verdict is "standard" or "true-hi-res"))
                throw new PromotionException(PromotionFailure.InvalidRequest);
            if (action == "skip") { track.Outcome = "Skipped"; track.Reason = "Skipped by the reviewer."; }
            else if (action == "add-anyway")
            {
                track.ApprovedByUserId = context.Principal!.UserId;
                track.ApprovalReason = reason!.Trim();
                track.Lossy = true;
                track.Outcome = "Queued";
            }
            else
            {
                NextSource(track);
            }
            var superseded = run.JobId;
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            var queued = await jobs.EnqueueInExistingTransactionAsync(db, new DurableJobEnqueueRequest<Guid>(JobType,
                $"promotion:{runId:N}:review:{run.Revision}", runId, run.OwnerUserId, MaxAttempts: 3, MaxDeferrals: 10000), token);
            run.JobId = queued.JobId;
            run.Outcome = "Queued";
            run.PlanJson = JsonSerializer.Serialize(album);
            run.Revision++;
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            await StopSupersededPassAsync(superseded, queued.JobId, run.OwnerUserId, token);
            await PublishRunAsync(run, token);
            HydrateTracks(run);
            return run;
        }
    }

    // The pass a review or resume replaced may still be queued, waiting for a download or a turn. It would only end by
    // itself at its next run, and a cancel, which stops the addition's current pass, would leave it waiting.
    private async Task StopSupersededPassAsync(Guid superseded, Guid current, Guid owner, CancellationToken token)
    {
        if (superseded != current) await jobs.RequestCancellationAsync(superseded, owner, token);
    }

    /// <summary>One pass over an addition: what each of its steps reads and changes.</summary>
    private sealed record AlbumPass(AllstarrDbContext Db, PromotionRunRecord Run, PromotionAlbumPlan Album, PromoteSongRequest Request,
        ProtocolExecutionContext Owner, PromotionRoot Root, DurableJobExecutionContext Execution, CancellationToken Token);

    // The songs measured so far for the addition whose loudness is being measured. A review of one of its songs stops
    // the pass, and the next pass goes on from the next song instead of measuring a long album again. Passes take
    // turns, so only one touches it at a time.
    private (Guid Run, Dictionary<string, PromotionReplayGainMeasurement> Songs) measured;

    private async Task<DurableJobCompletion> ExecuteAlbumAsync(AllstarrDbContext db, PromotionRunRecord run,
        PromotionAlbumPlan album, DurableJobExecutionContext execution, CancellationToken token)
    {
        var request = JsonSerializer.Deserialize<PromoteSongRequest>(run.RequestJson)!;
        CarryAlbumRefresh(album);
        var access = await libraryAccess.ResolveUserAsync(run.OwnerUserId, token);
        if (access.Context == null || !access.Access.Allows(request.BackendLibraryId)) throw new UnauthorizedAccessException();
        var root = await roots.RequireAsync(request.RootId == Guid.Empty ? album.Profile.LibraryRootId ?? Guid.Empty : request.RootId,
            token, checkFreeSpace: false, backendLibraryId: request.BackendLibraryId);
        if (root.Path != run.RootPath) throw new PromotionException(PromotionFailure.PromotionChanged);
        var pass = new AlbumPass(db, run, album, request, access.Context, root, execution, token);
        run.Outcome = "Running";
        await PersistAsync(pass);
        foreach (var track in album.Tracks.Where(item => item.Outcome is not ("Skipped" or "Placed" or "Needs review")))
            await PrepareTrackAsync(pass, track);
        // An album reaches the library whole: while any song still has tries left, the ready ones wait in the addition's
        // own folder. Once every song is ready, or has had its tries, the ready ones are placed together.
        if (album.Tracks.Any(item => item.Outcome == "Queued")) return await AwaitRemainingSongsAsync(pass);
        var ready = album.Tracks.Where(item => item.Outcome == "Ready").ToArray();
        if (album.Profile.ReplayGain && ready.Any(item => !item.Steps.Any(step => step.Name == "ReplayGain")))
            await WriteReplayGainAsync(pass, ready);
        await PlaceReadyAsync(pass, ready);
        await QueueHandoverAsync(pass);
        run.ManagedFileId = album.Tracks.FirstOrDefault(item => item.ManagedFileId != null)?.ManagedFileId;
        if (album.Tracks.Any(item => item.Outcome == "Needs review"))
        {
            run.Outcome = "Needs review";
            run.Reason = "Ready songs were placed; review the held songs individually. " +
                MissingSongs(album.Tracks.Where(item => item.Outcome == "Needs review"));
            await PersistAsync(pass);
            return DurableJobCompletion.Success();
        }
        run.Outcome = "Placed";
        run.Step = "Refresh";
        run.Reason = album.Tracks.All(item => item.Outcome == "Skipped") ? "All tracks were skipped." : "Placement complete; refresh and recording handover queued.";
        await PersistAsync(pass);
        Cleanup(run.Id);
        return DurableJobCompletion.Success();
    }

    private async Task PersistAsync(AlbumPass pass)
    {
        if (!await jobs.IsExecutionCurrentAsync(pass.Execution.Claim, pass.Token)) throw new OperationCanceledException();
        pass.Run.PlanJson = JsonSerializer.Serialize(pass.Album);
        pass.Run.Revision++;
        await pass.Db.SaveChangesAsync(pass.Token);
        await PublishRunAsync(pass.Run, pass.Token);
    }

    private async Task StepAsync(AlbumPass pass, PromotionTrack track, string name, string outcome, string reason)
    {
        track.Step = name;
        track.Reason = reason;
        track.Steps.RemoveAll(item => item.Name == name);
        track.Steps.Add(new(name, outcome, reason));
        pass.Run.Step = name;
        pass.Run.Reason = reason;
        await PersistAsync(pass);
        await pass.Execution.ReportProgressAsync(new(name, reason, pass.Album.Tracks.Count(item => item.Outcome is "Ready" or "Placed" or "Skipped"),
            pass.Album.Tracks.Count, Track: track.Song.Title), pass.Token);
    }

    // Takes one song from its source to a checked, tagged file in the addition's own folder. A song that has to wait, is
    // held or moves to its next source stops here; the pass goes on with the others.
    private async Task PrepareTrackAsync(AlbumPass pass, PromotionTrack track)
    {
        try
        {
            // The owner's access context lasts half a minute and a pass over an album can take far longer, so
            // each song's lookups get a context of their own.
            var owner = Renewed(pass.Owner, pass.Token);
            if (track.PendingTags != null && track.PendingMetadataStep != null)
                await WriteTrackTagsAsync(pass, track, track.PendingTags, track.PendingMetadataStep);
            if (track.Outcome == "Ready") return;
            if (track.ArtifactId == null && await AlreadyInLibraryAsync(pass.Db, owner, pass.Request.BackendLibraryId, track, pass.Token))
            {
                track.Outcome = "Skipped";
                await StepAsync(pass, track, "Dedupe", "Skipped", track.LibraryCopyItemId == null ? EarlierFileReason : "The recording is already in the backend library.");
                return;
            }
            var workspace = TrackWorkspace(pass.Run.Id, track);
            Directory.CreateDirectory(workspace);
            PromotionRoots.RejectLinks(workspace);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(workspace, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (track.ArtifactId == null && !await AcquireTrackAsync(pass, track, owner)) return;
            var path = TrackPath(pass.Run.Id, track);
            if (!await PassesQualityAsync(pass, track, path)) return;
            if (!track.Steps.Any(item => item.Name == "Ceiling"))
            {
                track.Step = "Ceiling";
                await ConvertCeilingAsync(pass.Run, track, pass.Album.Profile, pass.Token);
                path = TrackPath(pass.Run.Id, track);
                await StepAsync(pass, track, "Ceiling", "Complete", "Audio is within the profile ceiling.");
            }
            if (!track.Steps.Any(item => item.Name == "Lyrics")) await WriteLyricsAsync(pass, track, owner, path);
            if (!track.Steps.Any(item => item.Name == "Tags" && item.Outcome != "Running") && !await WriteReleaseTagsAsync(pass, track, owner, path)) return;
            track.Outcome = "Ready";
            await PersistAsync(pass);
        }
        catch (Exception error) when (error is IOException or HttpRequestException or TimeoutException or
            TagLib.CorruptFileException or TagLib.UnsupportedFormatException)
        {
            if (track.Provider != null)
            {
                track.Reason = "The source could not be prepared; trying the next source.";
                NextSource(track);
                await StepAsync(pass, track, "Acquire", "Running", track.Reason);
            }
            else
            {
                track.Outcome = "Needs review";
                await StepAsync(pass, track, track.Step, "Needs review", "This source could not be prepared; try another source or skip this song.");
            }
        }
    }

    // Copies the song's source into the addition's folder; false when it still has to be downloaded, nothing fits or the
    // next source is up.
    private async Task<bool> AcquireTrackAsync(AlbumPass pass, PromotionTrack track, ProtocolExecutionContext owner)
    {
        var result = await promotionAcquisition.AcquireAsync(pass.Run.OwnerUserId, pass.Run.Id, track, pass.Album.Profile, pass.Token);
        track.WaitingUntil = result.WaitingUntil;
        if (result.Pending) { await StepAsync(pass, track, "Acquire", "Running", result.Reason); return false; }
        if (result.Artifact is not { } source)
        {
            track.Outcome = "Needs review";
            await StepAsync(pass, track, "Acquire", "Needs review", PromotionAudioFit.NoneFits(track) ?? result.Reason);
            return false;
        }
        if (!PromotionQuality.Accepts(pass.Album.Profile, source.Codec, source.BitDepth, source.SampleRate))
        {
            track.Outcome = "Needs review";
            await StepAsync(pass, track, "Acquire", "Needs review", "The acquired file is below the quality floor and cannot be approved.");
            return false;
        }
        // Another version than the one the tags describe is passed over like a source that failed.
        if (await DifferentVersionAsync(owner, track, source, pass.Token) is { } different)
        {
            track.Provider = source.ProviderId;
            track.ArtifactId = source.Id;
            track.Outcome = PromotionAudioFit.DifferentVersion;
            track.Reason = different;
            NextSource(track);
            await StepAsync(pass, track, "Acquire", "Running", different + " Trying the next source.");
            return false;
        }
        track.Extension = Path.GetExtension(source.SourcePath).ToLowerInvariant();
        track.WorkingFileName = "song" + track.Extension;
        track.Provider = source.ProviderId;
        track.Song.Codec = source.Codec;
        track.Song.BitDepth = source.BitDepth;
        track.Song.SampleRate = source.SampleRate;
        track.Lossy = !PromotionQuality.IsLossless(source.Codec);
        var destination = TrackPath(pass.Run.Id, track);
        await VerifyAsync(source.SourcePath, source.ContentSha256, source.Length, pass.Token);
        var partial = destination + ".partial";
        PromotionRoots.RejectLinks(partial);
        if (File.Exists(partial)) File.Delete(partial);
        await using (var input = File.OpenRead(source.SourcePath))
        await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await input.CopyToAsync(output, pass.Token);
        await VerifyAsync(partial, source.ContentSha256, source.Length, pass.Token);
        PromotionRoots.RejectLinks(destination);
        File.Move(partial, destination, true);
        track.ArtifactId = source.Id;
        track.ContentSha256 = source.ContentSha256;
        track.Length = source.Length;
        await StepAsync(pass, track, "Acquire", "Complete", result.Reason);
        return true;
    }

    // False when the song is held for a review of its quality.
    private async Task<bool> PassesQualityAsync(AlbumPass pass, PromotionTrack track, string path)
    {
        if (!track.Steps.Any(item => item.Name == "Quality"))
        {
            await VerifyAsync(path, track.ContentSha256!, track.Length, pass.Token);
            var quality = pass.Album.Profile.FakeLosslessCheck ? await analyzer.AnalyzeAsync(path, pass.Token) : null;
            track.QualityCheck = quality;
            // Only a finding holds a song. A screen that could not tell says nothing against the file, which
            // has already met the quality floor.
            var clean = quality == null || quality.Verdict is "standard" or "true-hi-res" or "unknown";
            if (!clean && track.ApprovedByUserId == null)
            {
                track.Outcome = "Needs review";
                await StepAsync(pass, track, "Quality", "Needs review", $"Audio quality screen: {quality!.Verdict}.");
                return false;
            }
            await StepAsync(pass, track, "Quality", "Complete", quality == null ? "Quality screen disabled by profile." : $"Audio quality screen: {quality.Verdict}.");
        }
        else if (track.Steps.Any(item => item.Name == "Quality" && item.Outcome == "Needs review"))
        {
            await VerifyAsync(path, track.ContentSha256!, track.Length, pass.Token);
            if (track.ApprovedByUserId == null) { track.Outcome = "Needs review"; return false; }
            await StepAsync(pass, track, "Quality", "Complete", "Quality result accepted: " + track.ApprovalReason);
        }
        return true;
    }

    private async Task WriteLyricsAsync(AlbumPass pass, PromotionTrack track, ProtocolExecutionContext owner, string path)
    {
        track.Step = "Lyrics";
        await VerifyAsync(path, track.ContentSha256!, track.Length, pass.Token);
        using (var file = TagLib.File.Create(path)) track.DurationMilliseconds = (long)file.Properties.Duration.TotalMilliseconds;
        var found = await PromotionLyricsAsync(owner, track, pass.Album.Profile, pass.Token);
        var lyricsStep = new PromotionTrackStep("Lyrics", found == null ? "None fits" : "Complete",
            found == null ? "No rank-1 lyrics version fits the measured file duration." : "Rank-1 lyrics fit the measured file duration.");
        if (found != null && pass.Album.Profile.LyricsMode is "both" or ".lrc") await WritePrivateAsync(Path.ChangeExtension(path, ".lrc"), found, pass.Token);
        // The tag everything reads as lyrics carries line times only. Word times go beside it in a tag of
        // their own, which Allstarr reads back from the file, and in the sidecar, which is read as written.
        var embedded = found != null && pass.Album.Profile.LyricsMode is "both" or "embedded" ? found : null;
        await WriteTrackTagsAsync(pass, track, new()
        {
            ["lyrics"] = embedded == null ? "" : LyricsTiming.TagContent(embedded),
            ["wordlyrics"] = embedded != null && LyricsTiming.HasWordTimes(embedded) ? embedded : ""
        }, lyricsStep);
        await StepAsync(pass, track, lyricsStep.Name, lyricsStep.Outcome, lyricsStep.Reason);
    }

    // False while MusicBrainz is asked again for the names.
    private async Task<bool> WriteReleaseTagsAsync(AlbumPass pass, PromotionTrack track, ProtocolExecutionContext owner, string path)
    {
        track.Step = "Tags";
        if (await AwaitMusicBrainzAsync(pass, owner))
        {
            await StepAsync(pass, track, "Tags", "Running", MusicBrainzWaitReason);
            return false;
        }
        var tags = TrackTags(track, pass.Album.Profile);
        byte[]? coverBytes = null;
        if (artwork != null && pass.Album.Profile.CoverMode != "none" && track.Song.ExternalProvider != null && track.Song.ExternalId != null)
        {
            try { coverBytes = (await artwork.ResolveArtworkAsync($"ext-{track.Song.ExternalProvider}-song-{track.Song.ExternalId}", owner, pass.Token))?.Content; }
            // A cover that cannot be had in time leaves the file's own; it is no reason to fetch the song again.
            catch (Exception error) when (error is HttpRequestException or TimeoutException) { }
        }
        if (pass.Album.Profile.CoverMode != "none" && !PromotionCover.IsCover(coverBytes))
        {
            using var file = TagLib.File.Create(path);
            coverBytes = file.Tag.Pictures.FirstOrDefault()?.Data.Data;
        }
        // A file with no real cover gets none: a service's mark or a thumbnail is not written as one.
        if (PromotionCover.IsCover(coverBytes))
        {
            if (pass.Album.Profile.CoverMode is "both" or "embedded") tags["cover"] = Convert.ToBase64String(PromotionCover.Embedded(coverBytes, pass.Album.Profile.EmbeddedCoverSize));
            if (pass.Album.Profile.CoverMode is "both" or "cover.jpg" && PromotionCover.Jpeg(coverBytes) is { } jpeg)
                await WritePrivateBytesAsync(Path.Combine(Path.GetDirectoryName(path)!, "cover.jpg"), jpeg, pass.Token);
        }
        if (pass.Album.Profile.CoverMode is "none" or "cover.jpg" || !PromotionCover.IsCover(coverBytes)) tags["cover"] = "";
        // Says so when the names are the service's own: MusicBrainz had no release that agreed, or did not answer.
        var tagged = !pass.Album.Profile.MusicBrainzTags || track.Song.ProviderIds.ContainsKey("musicbrainz_releaseid")
            ? "Release metadata and profile artwork written."
            : "The service's own tags and profile artwork written; MusicBrainz gave no release for this song.";
        await WriteTrackTagsAsync(pass, track, tags, new("Tags", "Complete", tagged));
        await StepAsync(pass, track, "Tags", "Complete", tagged);
        return true;
    }

    private async Task WriteReplayGainAsync(AlbumPass pass, PromotionTrack[] ready)
    {
        var partialAlbum = pass.Album.Tracks.Any(item => item.Outcome is "Needs review" or "Placed");
        if (pass.Album.ReplayGainTags != null && ready.Any(item => !pass.Album.ReplayGainTags.ContainsKey(item.RecordingId)))
            pass.Album.ReplayGainTags = null;
        if (pass.Album.ReplayGainTags == null)
        {
            pass.Run.Step = "ReplayGain";
            pass.Run.Reason = partialAlbum ? "Measuring track loudness and gain for the ready batch; the complete album is not available." : "Measuring track and album loudness and true peaks.";
            foreach (var track in ready) track.Step = "ReplayGain";
            await PersistAsync(pass);
            foreach (var track in ready) await VerifyAsync(TrackPath(pass.Run.Id, track), track.ContentSha256!, track.Length, pass.Token);
            if (measured.Run != pass.Run.Id) measured = (pass.Run.Id, []);
            var gain = await (replayGain ?? new PromotionReplayGain(conversions)).AnalyzeAsync(ready.Select(track => TrackPath(pass.Run.Id, track)).ToArray(), pass.Token, measured.Songs);
            measured = default;
            pass.Album.ReplayGainTags = ready.Select((track, index) => (track.RecordingId, Tags: gain.Tracks[index].Tags.Concat(gain.AlbumTags).ToDictionary(item => item.Key, item => item.Value)))
                .ToDictionary(item => item.RecordingId, item => item.Tags);
            await RememberTransitionsAsync(pass.Run.OwnerUserId, ready.Select(track => track.RecordingId).ToArray(), gain, pass.Token);
            await PersistAsync(pass);
        }
        foreach (var track in ready.Where(item => !item.Steps.Any(step => step.Name == "ReplayGain")))
        {
            var gainReason = partialAlbum ? "Track gain and ready-batch group gain measured at the -18 LUFS reference with true peak; this is not complete album gain." :
                "Track and album gain measured at the -18 LUFS reference with true peak.";
            await WriteTrackTagsAsync(pass, track, pass.Album.ReplayGainTags[track.RecordingId],
                new("ReplayGain", "Complete", gainReason));
            await StepAsync(pass, track, "ReplayGain", "Complete", gainReason);
        }
        pass.Album.ReplayGainComplete = true;
        await PersistAsync(pass);
    }

    private async Task PlaceReadyAsync(AlbumPass pass, PromotionTrack[] ready)
    {
        var unplaced = ready.Where(item => item.ManagedFileId == null).ToArray();
        if (unplaced.Length > 0) roots.RequireFreeSpace(pass.Root.Path, unplaced.Sum(item => item.Length));
        var batch = new List<(PromotionTrack Track, PromotionPlacement Placement)>();
        foreach (var track in unplaced)
        {
            try
            {
                var current = await libraryAccess.ResolveUserAsync(pass.Run.OwnerUserId, pass.Token);
                if (current.Context == null || !current.Access.Allows(pass.Request.BackendLibraryId)) throw new UnauthorizedAccessException();
                await VerifyAsync(TrackPath(pass.Run.Id, track), track.ContentSha256!, track.Length, pass.Token);
                var destination = await PromotionDestinationNaming.ResolveAsync(pass.Db, current.Context, current.Access, pass.Root, pass.Album.Profile, track.Song, pass.Request.NamingYear, pass.Token);
                if (destination.RequiresChoice) throw new PromotionException(PromotionFailure.DestinationChoiceRequired);
                var relative = PromotionNaming.RenderForPromotion(pass.Album.Profile.NamingScript, PromotionSongFields.FromSong(track.Song, track.Extension, namingYear: pass.Request.NamingYear)).RelativePath
                    ?? throw new ArgumentException("The naming script does not produce a safe path.");
                batch.Add((track, new(new(
                    new(pass.Root.Id, pass.Root.Path, pass.Run.OwnerUserId), TrackPath(pass.Run.Id, track), pass.Album.Profile.NamingScript,
                    new(track.Song.Title, track.Song.Artist, track.Song.Album, track.Song.AlbumArtist, Year: track.Song.Year, Track: track.Song.Track, Extension: track.Extension!),
                    pass.Execution.Claim.JobId, ManagedFileScopeKey.Create(pass.Run.OwnerUserId, pass.Root.Id), true, false, track.ContentSha256!, track.Length)
                { ReferenceKey = $"promotion:{pass.Run.Id:N}:{track.RecordingId:N}" }, relative)));
            }
            catch (Exception error) when (Holdable(error)) { await HoldAsync(pass, track, error); }
        }
        if (batch.Count > 0)
        {
            using var scope = scopes.CreateScope();
            var outcomes = await scope.ServiceProvider.GetRequiredService<FilePlacementService>()
                .PlacePromotionBatchAsync(batch.Select(item => item.Placement).ToArray(), pass.Token);
            for (var index = 0; index < batch.Count; index++)
            {
                if (outcomes[index].Result is { } placed)
                {
                    batch[index].Track.ManagedFileId = placed.File.Id;
                    batch[index].Track.DestinationPath = placed.File.CanonicalPath;
                }
            }
            await PersistAsync(pass);
            for (var index = 0; index < batch.Count; index++)
                if (outcomes[index].Error is { } error) await HoldAsync(pass, batch[index].Track, error);
        }
        foreach (var track in ready.Where(item => item.ManagedFileId != null && item.Outcome == "Ready"))
        {
            try
            {
                await PlaceSidecarsAsync(pass.Run.Id, track, pass.Token);
                track.Outcome = "Placed";
                await StepAsync(pass, track, "Placement", "Complete", "Placed with a durable library reference.");
            }
            catch (Exception error) when (Holdable(error)) { await HoldAsync(pass, track, error); }
        }
    }

    private async Task HoldAsync(AlbumPass pass, PromotionTrack track, Exception error)
    {
        track.Outcome = "Needs review";
        if (error is PromotionException held)
        {
            await StepAsync(pass, track, "Placement", "Needs review", held.Message);
            return;
        }
        // What the folder answered, such as a network share that dropped or refused the write, says what to check.
        var detail = SafeOperationalText.Sanitize(error.Message, 300)?.TrimEnd('.');
        logger?.LogWarning("Addition {RunId} could not write a song to the library folder ({Kind}): {Detail}",
            pass.Run.Id, error.GetType().Name, detail ?? "no detail");
        await StepAsync(pass, track, "Placement", "Needs review", detail == null
            ? "This song could not be written to the library folder. Check the folder, then resume the addition."
            : $"This song could not be written to the library folder: {detail}. Check the folder, then resume the addition.");
    }

    // One song the library folder will not take is held on its own; the others are still placed and the addition
    // can be resumed once the folder is sorted out.
    private static bool Holdable(Exception error) => error is IOException || error is PromotionException
    {
        Failure: PromotionFailure.DestinationChoiceRequired or PromotionFailure.ExistingAlbumLayoutMismatch or
            PromotionFailure.NamingMetadataMissing or PromotionFailure.SourceChanged
    };

    // Asks the media server to look for what was placed, and moves playlists, hearts and history over once it has.
    private async Task QueueHandoverAsync(AlbumPass pass)
    {
        var handoverTracks = pass.Album.Tracks.Where(item => item.RefreshJobId == null &&
            (item.Outcome == "Placed" || item.Steps.Any(step => step.Name == "Dedupe"))).ToArray();
        var handoverRecordings = handoverTracks.Select(item => item.RecordingId).Distinct().ToArray();
        if (handoverRecordings.Length > 0)
        {
            var batchHash = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                string.Join('-', handoverRecordings.Order().Select(id => id.ToString("N"))))));
            var batchKey = pass.Album.RefreshJobId == null ? $"promotion:{pass.Run.Id:N}" : $"promotion:{pass.Run.Id:N}:batch:{batchHash}";
            var queued = await jobs.EnqueueAsync(new DurableJobEnqueueRequest<BackendLibraryRefreshJobPayload>("library.refresh",
                batchKey, HandoverPayload(pass.Run, pass.Album, pass.Request, pass.Owner, handoverTracks), pass.Run.OwnerUserId), pass.Token);
            pass.Album.RefreshJobId = queued.JobId;
            foreach (var track in handoverTracks) track.RefreshJobId = queued.JobId;
        }
    }

    // Songs placed or found in the library are handed over by where their file is, or by the library's own id for a
    // copy it already listed.
    private static BackendLibraryRefreshJobPayload HandoverPayload(PromotionRunRecord run, PromotionAlbumPlan album, PromoteSongRequest request,
        ProtocolExecutionContext owner, IReadOnlyCollection<PromotionTrack> tracks) => new(request.BackendLibraryId, owner.BackendInstanceId,
            owner.VerifiedBackendPrincipalId, request.CredentialReferenceId)
        {
            RecordingIds = tracks.Select(item => item.RecordingId).Distinct().ToArray(),
            RemoveKeptCopy = album.Profile.RemoveKeptCopy,
            Placed = tracks.Where(item => item.DestinationPath != null)
                .Select(item => (item.RecordingId, Path: Path.GetRelativePath(run.RootPath, item.DestinationPath!)))
                .Where(item => !Path.IsPathRooted(item.Path) && !item.Path.StartsWith("..", StringComparison.Ordinal))
                .GroupBy(item => item.RecordingId).ToDictionary(group => group.Key, group => group.First().Path),
            Known = tracks.Where(item => item.Outcome != "Placed" && item.LibraryCopyItemId != null)
                .GroupBy(item => item.RecordingId).ToDictionary(group => group.Key, group => group.First().LibraryCopyItemId!)
        };

    private async Task<DurableJobCompletion> AwaitRemainingSongsAsync(AlbumPass pass)
    {
        var (run, album) = (pass.Run, pass.Album);
        var waiting = album.Tracks.Where(item => item.Outcome == "Queued").ToArray();
        var naming = album.MusicBrainzUnansweredAt != null && waiting.All(item => item.Step == "Tags");
        run.Outcome = "Running";
        if (naming) run.Step = "Tags";
        var ready = album.Tracks.Count(item => item.Outcome == "Ready");
        run.Reason = naming ? MusicBrainzWaitReason : ready == 0 ? "Waiting for the managed downloads." :
            $"{ready} of {album.Tracks.Count(item => item.Outcome != "Skipped")} songs are ready; they go into the library together once the rest are.";
        await PersistAsync(pass);
        // Songs that wait their turn on a paced account start at known times; the addition checks back then without
        // spending its waiting budget, however long the turn. A turn that has come while its download has not started
        // yet is looked at again shortly: waiting for it would bring this pass straight back, again and again, while the
        // download waits for the worker.
        if (!naming && waiting.All(item => item.WaitingUntil != null))
        {
            var turn = waiting.Min(item => item.WaitingUntil!.Value);
            var now = (time ?? TimeProvider.System).GetUtcNow();
            return DurableJobCompletion.WaitUntil("promotion_download_waiting_turn", run.Reason, turn > now ? turn : now + DownloadRecheck);
        }
        return naming ? DurableJobCompletion.Defer("promotion_musicbrainz_pending", run.Reason, MusicBrainzAskEvery)
            : DurableJobCompletion.Defer("promotion_download_pending", run.Reason, DownloadRecheck);
    }

    private static readonly TimeSpan DownloadRecheck = TimeSpan.FromSeconds(10);

    // Names the songs an addition placed without, for the run's reason; the wanted list tries them again.
    internal static string MissingSongs(IEnumerable<PromotionTrack> held)
    {
        var titles = held.Select(item => $"\"{item.Song.Title}\"").ToArray();
        if (titles.Length == 0) return "";
        var shown = string.Join(", ", titles.Take(5)) + (titles.Length > 5 ? $" and {titles.Length - 5} more" : "");
        return $"Not added yet: {shown}.";
    }

    // Plans from before each song kept its own refresh shared one for the album.
    private static void CarryAlbumRefresh(PromotionAlbumPlan album)
    {
        if (album.RefreshJobId == null || album.Tracks.Any(item => item.RefreshJobId != null)) return;
        foreach (var track in album.Tracks.Where(item => item.Outcome == "Placed" || item.Steps.Any(step => step.Name == "Dedupe")))
            track.RefreshJobId = album.RefreshJobId;
    }

    private static ProtocolExecutionContext Renewed(ProtocolExecutionContext context, CancellationToken token) =>
        new(context.Protocol, context.BackendInstanceId, context.VerifiedBackendPrincipalId, context.Principal,
            context.CorrelationId, DateTimeOffset.UtcNow.AddMinutes(5), token)
        { Policy = context.Policy };

    // MusicBrainz did not answer when the add started. It is asked again a few times over about ten minutes before the
    // service's own names are written; an answer that it has no such release ends the wait at once. True while waiting.
    private const string MusicBrainzWaitReason = "MusicBrainz did not answer; asking it again before the tags are written.";
    internal static readonly TimeSpan MusicBrainzWait = TimeSpan.FromMinutes(10), MusicBrainzAskEvery = TimeSpan.FromMinutes(3);

    private async Task<bool> AwaitMusicBrainzAsync(AlbumPass pass, ProtocolExecutionContext context)
    {
        var album = pass.Album;
        if (album.MusicBrainzUnansweredAt is not { } since) return false;
        var clock = time ?? TimeProvider.System;
        if (album.MusicBrainzAskedAt is { } asked && clock.GetUtcNow() - asked < MusicBrainzAskEvery && clock.GetUtcNow() - since < MusicBrainzWait)
            return true;
        IReadOnlyList<Song>? named = null;
        try { named = await promotionCatalog.ResolveAsync(context, pass.Request.RecordingId, Unit(pass.Request, album.Profile), pass.Token); }
        catch (Exception error) when (error is PromotionException or InvalidOperationException or KeyNotFoundException or HttpRequestException or TimeoutException) { }
        album.MusicBrainzAskedAt = clock.GetUtcNow();
        if (named != null && !PromotionCatalog.MusicBrainzUnanswered(named))
        {
            foreach (var track in album.Tracks)
                if (named.FirstOrDefault(song => song.CanonicalRecordingId == track.RecordingId) is { } song) PromotionCatalog.TakeNames(track.Song, song);
            album.MusicBrainzUnansweredAt = null;
        }
        else if (clock.GetUtcNow() - since >= MusicBrainzWait) album.MusicBrainzUnansweredAt = null;
        await PersistAsync(pass);
        return album.MusicBrainzUnansweredAt != null;
    }

    private string TrackWorkspace(Guid runId, PromotionTrack track) => Path.Combine(Workspace(runId), $"{track.RecordingId:N}-{track.SourceAttempt}");
    private string TrackPath(Guid runId, PromotionTrack track) => Path.Combine(TrackWorkspace(runId, track), track.WorkingFileName ?? "song" + track.Extension);

    private static void NextSource(PromotionTrack track)
    {
        track.SourceAttempts.Add(new(track.Provider, track.ArtifactId, track.Outcome, track.Reason));
        if (track.Provider != null) track.RejectedProviders.Add(track.Provider);
        track.SourceAttempt++;
        track.AcquisitionJobId = null;
        track.ArtifactId = null;
        track.ContentSha256 = null;
        track.Extension = null;
        track.WorkingFileName = null;
        track.Provider = null;
        track.ApprovedByUserId = null;
        track.ApprovalReason = null;
        track.QualityCheck = null;
        track.PendingTags = null;
        track.PendingMetadataStep = null;
        track.Steps.Clear();
        track.Outcome = "Queued";
        track.Step = "Acquire";
    }

    private async Task WriteTrackTagsAsync(AlbumPass pass, PromotionTrack track, Dictionary<string, string> tags, PromotionTrackStep step)
    {
        var (run, token) = (pass.Run, pass.Token);
        track.PendingTags ??= tags;
        track.PendingMetadataStep ??= step;
        tags = track.PendingTags;
        step = track.PendingMetadataStep;
        track.Step = step.Name;
        run.Step = step.Name;
        run.Reason = step.Reason;
        await PersistAsync(pass);
        var operation = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(tags)));
        var result = await writer.WriteAsync(new(TrackPath(run.Id, track), track.ContentSha256!)
        { TargetRootPath = TrackWorkspace(run.Id, track), OperationFingerprint = operation }, tags, token);
        await using var lease = result.Lease;
        track.ContentSha256 = result.ContentSha256;
        track.Length = result.Length;
        track.Steps.RemoveAll(item => item.Name == step.Name);
        track.Steps.Add(step);
        track.PendingTags = null;
        track.PendingMetadataStep = null;
        await PersistAsync(pass);
        if (lease != null) await lease.CommitAsync(token);
    }

    private static Dictionary<string, string> TrackTags(PromotionTrack track, PromotionProfile profile)
    {
        var song = track.Song;
        var tags = new Dictionary<string, string>
        {
            ["title"] = song.Title,
            ["artist"] = song.Artist,
            ["album"] = song.Album,
            ["albumArtist"] = song.AlbumArtist ?? song.Artist,
            ["track"] = (song.Track ?? 0).ToString(CultureInfo.InvariantCulture),
            ["disc"] = (song.DiscNumber ?? 1).ToString(CultureInfo.InvariantCulture),
            ["totaltracks"] = (song.TotalTracks ?? 0).ToString(CultureInfo.InvariantCulture),
            ["totaldiscs"] = (song.TotalDiscs ?? 1).ToString(CultureInfo.InvariantCulture),
            ["year"] = song.Year?.ToString(CultureInfo.InvariantCulture) ?? "",
            ["date"] = song.ReleaseDate ?? "",
            ["isrc"] = song.Isrc ?? ""
        };
        if (profile.MusicBrainzTags)
        {
            foreach (var key in new[] { "musicbrainz_recordingid", "musicbrainz_releaseid", "musicbrainz_releasegroupid", "musicbrainz_artistid" }) tags[key] = "";
            // Everything the release says about the song, as a music tagger writes it.
            foreach (var pair in song.ProviderIds.Where(pair => pair.Value.Length > 0 && TagLibManagedTagFileMutator.ReleaseTags.Contains(pair.Key)))
                tags[pair.Key] = pair.Value;
        }
        foreach (var key in new[] { "track", "totaltracks", "year", "date" })
            if (tags[key] is "" or "0") tags.Remove(key);
        if (track.Lossy) tags["comment"] = "Lossy source";
        // Only what the service states: 0 means it isn't explicit, not that it is an edited version.
        if (song.ExplicitContentLyrics switch { 1 => "explicit", 3 => "clean", _ => null } is { } advisory) tags["advisory"] = advisory;
        return tags;
    }

    private static Task WritePrivateAsync(string path, string content, CancellationToken token) => WritePrivateBytesAsync(path, System.Text.Encoding.UTF8.GetBytes(content), token);

    /// <summary>
    /// Keeps the fade points the loudness pass found, so apps can blend the library copy into the next song. Losing them
    /// costs only smoother transitions, so a failure here never holds up the addition.
    /// </summary>
    private async Task RememberTransitionsAsync(Guid owner, IReadOnlyList<Guid> recordings, PromotionReplayGainResult gain, CancellationToken token)
    {
        var measured = new Dictionary<Guid, TrackTransitions>();
        for (var index = 0; index < recordings.Count && index < gain.Tracks.Count; index++)
            if (gain.Tracks[index].Transitions is { } transitions) measured.TryAdd(recordings[index], transitions);
        try { await RecordingTransitionsStore.RememberAsync(factory, owner, measured, (time ?? TimeProvider.System).GetUtcNow(), token); }
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested) { }
    }

    private static async Task WritePrivateBytesAsync(string path, byte[] content, CancellationToken token)
    {
        PromotionRoots.RejectLinks(path);
        var temporary = path + ".partial";
        PromotionRoots.RejectLinks(temporary);
        await File.WriteAllBytesAsync(temporary, content, token);
        File.Move(temporary, path, true);
    }

    // Why a copy from another service than the add's song is another version of it, or null when it fits. Costs one
    // read of that service's catalog, skipped when the measured length already tells.
    private async Task<string?> DifferentVersionAsync(ProtocolExecutionContext context, PromotionTrack track,
        VerifiedProviderDownloadArtifact source, CancellationToken token)
    {
        if (PromotionAudioFit.SameService(source.ProviderId, track.Song.ExternalProvider)) return null;
        TimeSpan? measured = null;
        try
        {
            using var file = TagLib.File.Create(source.SourcePath);
            measured = file.Properties.Duration;
        }
        // A file that cannot be measured here fails at the lyrics step, which passes it to the next source.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            TagLib.CorruptFileException or TagLib.UnsupportedFormatException)
        {
        }
        if (PromotionAudioFit.FarOff(track.Song, measured) is { } length) return PromotionAudioFit.Rejected(source.ProviderId, length);
        var copy = await DownloadedSongAsync(context, source, token);
        return PromotionAudioFit.Mismatch(track.Song, copy, measured) is { } why ? PromotionAudioFit.Rejected(source.ProviderId, why) : null;
    }

    // The downloaded song as its own service lists it. A service that cannot say, fails or does not answer in time
    // gives nothing, and the copy is judged by its length.
    private async Task<Song?> DownloadedSongAsync(ProtocolExecutionContext context, VerifiedProviderDownloadArtifact source, CancellationToken token)
    {
        if (providers == null || string.IsNullOrWhiteSpace(source.SourceExternalTrackId)) return null;
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(token);
        limited.CancelAfter(PromotionAudioFit.LookupTime);
        var lookup = new ProtocolExecutionContext(context.Protocol, context.BackendInstanceId, context.VerifiedBackendPrincipalId,
            context.Principal, context.CorrelationId, DateTimeOffset.UtcNow.Add(PromotionAudioFit.LookupTime), limited.Token)
        { Policy = context.Policy };
        try { return await providers.GetExactSongAsync(lookup, source.ProviderId, source.SourceExternalTrackId); }
        catch (Exception) when (!token.IsCancellationRequested) { return null; }
    }

    private async Task<string?> PromotionLyricsAsync(ProtocolExecutionContext context, PromotionTrack track, PromotionProfile profile, CancellationToken token) =>
        lyrics == null || profile.LyricsMode == "off" || track.DurationMilliseconds is not > 0 ? null
            : await FindLyricsAsync(lyrics, context, track.Song, track.RecordingId.ToString("N"), track.DurationMilliseconds.Value, token);

    /// <summary>The best lyrics that fit a file of this measured length, as they are written to a song's file; null when none fit.</summary>
    internal static async Task<string?> FindLyricsAsync(IProtocolLyricsResolver lyrics, ProtocolExecutionContext context, Song known, string recording,
        long durationMilliseconds, CancellationToken token)
    {
        var song = MusicLyrics.ForLookup(known);
        song.PreciseDuration = TimeSpan.FromMilliseconds(durationMilliseconds);
        song.Duration = null;
        var lookup = new ProtocolExecutionContext(context.Protocol, context.BackendInstanceId, context.VerifiedBackendPrincipalId,
            context.Principal, context.CorrelationId, DateTimeOffset.UtcNow.AddMinutes(5), token)
        { Policy = context.Policy };
        var candidates = await lyrics.FindAllAsync(lookup, song, recording, new() { ForPermanentSidecar = true });
        return SelectPromotionLyrics(candidates, song, durationMilliseconds);
    }

    internal static string? SelectPromotionLyrics(IReadOnlyList<ProtocolLyricsCandidate> candidates, allstarr.Models.Domain.Song song, long measuredDurationMilliseconds)
    {
        // Scored again against the measured length, keeping the lift a version's source has from listener picks.
        var ranked = candidates.Select(item => (Candidate: item, Score: LyricsQuality.WithPickBonus(
                LyricsQuality.Evaluate(item.Lyrics, song, measuredDurationMilliseconds), item.Assessment?.PickBonus ?? 0)))
            .Where(item => item.Candidate.AutomaticEligible && item.Score != null).OrderByDescending(item => item.Score!.Ranked)
            .ThenByDescending(item => item.Score!.LineCount).FirstOrDefault();
        if (ranked.Score?.Reasons.Contains("duration_fits") != true) return null;
        return ranked.Candidate.Lyrics is { } selected ? LyricsTiming.SidecarContent(selected, measuredDurationMilliseconds) : null;
    }

    private async Task ConvertCeilingAsync(PromotionRunRecord run, PromotionTrack track, PromotionProfile profile, CancellationToken token)
    {
        if (!AboveCeiling(track.Song, profile)) return;
        var oldPath = TrackPath(run.Id, track);
        await VerifyAsync(oldPath, track.ContentSha256!, track.Length, token);
        var (newPath, media) = await ApplyCeilingAsync(oldPath, track.Song, profile, conversions, token);
        track.Extension = ".flac";
        track.WorkingFileName = Path.GetFileName(newPath);
        track.Song.Codec = media.Codec;
        track.Song.BitDepth = media.BitDepth;
        track.Song.SampleRate = media.SampleRate;
        await using var stream = File.OpenRead(newPath);
        track.ContentSha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token));
        track.Length = stream.Length;
    }

    internal static bool AboveCeiling(Song song, PromotionProfile profile) => PromotionQuality.IsLossless(song.Codec) &&
        (song.BitDepth > profile.HiResCeiling.MaxBitDepth || song.SampleRate > profile.HiResCeiling.MaxSampleRate);

    /// <summary>Writes a copy within the profile's quality ceiling beside a lossless file that is above it.</summary>
    internal static async Task<(string Path, allstarr.Core.Capabilities.ProviderMediaFormat Media)> ApplyCeilingAsync(string path, Song song,
        PromotionProfile profile, MediaConversionGate? gate, CancellationToken token)
    {
        var type = Path.GetExtension(path).TrimStart('.');
        var source = new allstarr.Core.Capabilities.ProviderMediaFormat("audio/" + type, type, song.Codec!, sampleRate: song.SampleRate, bitDepth: song.BitDepth);
        var delivery = new ProviderAudioDeliveryRequest
        {
            MaxSampleRate = profile.HiResCeiling.MaxSampleRate,
            MaxBitDepth = profile.HiResCeiling.MaxBitDepth,
            SampleRate = Math.Min(song.SampleRate ?? profile.HiResCeiling.MaxSampleRate, profile.HiResCeiling.MaxSampleRate),
            PreferredCodec = "flac",
            Formats = [new(["flac"], ["flac"], [])]
        };
        var plan = ProviderAudioTranscoder.Plan(delivery, source) ?? throw new IOException("The quality ceiling could not be applied.");
        if (!PromotionQuality.Accepts(profile, plan.Media.Codec, plan.Media.BitDepth, plan.Media.SampleRate))
            throw new IOException("The ceiling conversion would fall below the quality floor.");
        var workspace = Path.GetDirectoryName(path)!;
        var converted = Path.Combine(workspace, "converted.flac");
        PromotionRoots.RejectLinks(converted);
        if (File.Exists(converted)) File.Delete(converted);
        // Written to a file rather than a pipe, so the header carries the song's length.
        await ProviderAudioTranscoder.ConvertFileAsync(path, converted, plan, gate, token);
        var expected = TimeSpan.Zero;
        try { using var original = TagLib.File.Create(path); expected = original.Properties.Duration; }
        catch (Exception error) when (error is TagLib.UnsupportedFormatException or TagLib.CorruptFileException) { }
        using (var file = TagLib.File.Create(converted))
        {
            if (!PromotionQuality.Accepts(profile, file.Properties.Codecs.OfType<TagLib.IAudioCodec>().FirstOrDefault()?.Description.Contains("FLAC", StringComparison.OrdinalIgnoreCase) == true ? "flac" : plan.Media.Codec,
                    file.Properties.BitsPerSample, file.Properties.AudioSampleRate)) throw new IOException("The converted file failed its quality floor.");
            // A file whose header gives no length, or one far from the source's, would reach the library without a
            // length: no seek bar, no lyrics that fit, no end-of-song scrobble.
            if (!ConvertedLengthFits(expected, file.Properties.Duration))
                throw new IOException("The converted file's length does not match its source.");
        }
        var newPath = Path.Combine(workspace, "ceiling.flac");
        PromotionRoots.RejectLinks(newPath);
        File.Move(converted, newPath, true);
        return (newPath, plan.Media);
    }

    // A converted song keeps its length to within a second, or a fiftieth of a long one; one whose header gives no length
    // never fits. A source that gives none itself only needs the converted file to give one.
    internal static bool ConvertedLengthFits(TimeSpan source, TimeSpan converted) => converted > TimeSpan.Zero &&
        (source <= TimeSpan.Zero || Math.Abs((converted - source).TotalSeconds) <= Math.Max(1, source.TotalSeconds * 0.02));

    private async Task PlaceSidecarsAsync(Guid runId, PromotionTrack track, CancellationToken token)
    {
        var path = TrackPath(runId, track);
        foreach (var pair in new[] { (Source: Path.ChangeExtension(path, ".lrc"), Target: Path.ChangeExtension(track.DestinationPath!, ".lrc")),
                     (Source: Path.Combine(TrackWorkspace(runId, track), "cover.jpg"), Target: Path.Combine(Path.GetDirectoryName(track.DestinationPath!)!, "cover.jpg")) })
        {
            PromotionRoots.RejectLinks(pair.Source);
            PromotionRoots.RejectLinks(pair.Target);
            if (!File.Exists(pair.Source)) continue;
            var bytes = await File.ReadAllBytesAsync(pair.Source, token);
            if (File.Exists(pair.Target))
            {
                if (pair.Target.EndsWith("cover.jpg", StringComparison.Ordinal)) continue;
                if (!(await File.ReadAllBytesAsync(pair.Target, token)).AsSpan().SequenceEqual(bytes)) throw new IOException("An unrelated lyrics sidecar already exists.");
            }
            else
            {
                var temporary = Path.Combine(Path.GetDirectoryName(pair.Target)!, $".allstarr-sidecar-{Guid.NewGuid():N}.partial");
                PromotionRoots.RejectLinks(temporary);
                try
                {
                    await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        await output.WriteAsync(bytes, token);
                        await output.FlushAsync(token);
                    }
                    PromotionRoots.RejectLinks(pair.Target);
                    File.Move(temporary, pair.Target, false);
                    LibraryFileOwner.MatchParent(pair.Target);
                }
                finally { File.Delete(temporary); }
            }
        }
    }
}
