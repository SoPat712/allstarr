using System.Text.Json.Serialization;
using allstarr.Providers.Contracts;
using allstarr.Core.Downloads;
using allstarr.Core.Matching;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.ManagedFiles;

public sealed record KeptRecordingPublication(
    Guid RecordingId,
    Guid InitiatingUserId,
    Guid DurableJobId,
    Guid SourceArtifactId,
    string SourceProviderId,
    string ReferenceKey,
    ManagedTrackPathValues Track)
{
    public int AttemptNumber { get; init; }
    public KeptRecordingMetadata? Metadata { get; init; }
}

public sealed record KeptRecordingFile(Guid RecordingId, Guid ManagedFileId, long Length,
    string ContentSha256, string MimeType, [property: JsonIgnore] string Path)
{
    public ProviderMediaFormat? Media { get; init; }

    /// <summary>The source the file was downloaded from; null when that isn't known.</summary>
    [JsonIgnore] public string? SourceProviderId { get; init; }
}

public sealed record KeptRecordingRead(KeptRecordingFile File, [property: JsonIgnore] Stream? Content);

public sealed class RecordingKeptRouteEntity
{
    public Guid CanonicalRecordingId { get; set; }
    public Guid ManagedFileId { get; set; }
    public Guid PublishedByUserId { get; set; }
    public Guid PublicationJobId { get; set; }
    public Guid SourceArtifactId { get; set; }
    public string? DisplayMetadataJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Revision { get; set; }
}

public sealed partial class RecordingKeptFiles(
    IDbContextFactory<AllstarrDbContext> factory,
    ProviderDownloadArtifactResolver artifacts,
    IServiceScopeFactory scopes,
    ManagedTrackPlacementOptions placement,
    ITrackIdentityService identities,
    IPlatformClock clock,
    ILogger<RecordingKeptFiles>? logger = null,
    DurableJobQueue? jobs = null,
    allstarr.Core.Protocols.IBackendLibraryAccessResolver? libraryAccess = null,
    allstarr.Core.Music.IProviderAudioVerifier? audioVerifier = null,
    allstarr.Core.ClientEvents.IClientEventChanges? events = null)
{
    public async Task<KeptRecordingFile> PublishAsync(KeptRecordingPublication publication,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publication);
        if (publication.InitiatingUserId == Guid.Empty || publication.DurableJobId == Guid.Empty ||
            publication.RecordingId == Guid.Empty || publication.SourceArtifactId == Guid.Empty || publication.AttemptNumber < 1 ||
            string.IsNullOrWhiteSpace(publication.ReferenceKey) || publication.ReferenceKey.Length > 1000 ||
            publication.ReferenceKey.StartsWith("pending:kept:", StringComparison.Ordinal))
            throw Denied();
        var display = publication.Metadata ?? new(publication.Track.Title,
            [publication.Track.Artist], publication.Track.Album);
        display = display with
        {
            Track = (display.Track ?? publication.Track.Track) is > 0 and var number ? number : null,
            AlbumArtist = display.AlbumArtist ?? publication.Track.AlbumArtist
        };
        var track = publication.Track with { Track = display.Track, AlbumArtist = display.AlbumArtist };
        var proof = await AuthorizeAsync(publication, cancellationToken);
        var source = await artifacts.FindByJobAsync(publication.DurableJobId, publication.SourceProviderId, cancellationToken);
        if (source == null || source.Id != publication.SourceArtifactId || source.State != ProviderDownloadArtifactState.Verified ||
            source.OwnerUserId != publication.InitiatingUserId || source.SourceExternalTrackId == null)
            throw Denied();
        var metadata = SerializeMetadata(display with { Artwork = new(source.ProviderId, source.SourceExternalTrackId) });
        var actor = new ProviderActorContext(ProviderActorKind.SystemJob, null,
            durableJobId: publication.DurableJobId, actingForUserId: publication.InitiatingUserId);
        var execution = new ProviderExecutionContext(actor, source.ProviderId, proof.Account,
            new(new(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, false),
                ProviderExplicitContentPolicy.Allow, true, true, true),
            "kept-publication", proof.CorrelationId, clock.UtcNow.AddMinutes(5), cancellationToken);
        var (link, recording) = await ResolveSourceAsync(execution, source, publication.RecordingId, cancellationToken);
        await (audioVerifier ?? new allstarr.Core.Music.ProviderAudioVerifier()).VerifyFileAsync(source.SourcePath,
            new(source.MimeType ?? "application/octet-stream", source.Container ?? "unknown", source.Codec ?? "unknown",
                source.Bitrate, source.SampleRate, source.BitDepth, source.Channels),
            publication.Metadata?.DurationMilliseconds / 1000d, cancellationToken);

        await using var scope = scopes.CreateAsyncScope();
        var files = scope.ServiceProvider.GetRequiredService<FilePlacementService>();
        var ownership = scope.ServiceProvider.GetRequiredService<IManagedFileOwnershipStore>();
        var records = scope.ServiceProvider.GetRequiredService<IManagedFileRemovalStore>();
        var db = scope.ServiceProvider.GetRequiredService<AllstarrDbContext>();
        var pendingPrefix = $"pending:kept:{publication.DurableJobId:N}:";
        var interestHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(publication.ReferenceKey)));
        var pendingKey = $"{pendingPrefix}{recording.Id:N}:{publication.AttemptNumber}:{interestHash}";
        ManagedFileRecord? prepared = null;
        var provisional = false;
        try
        {
            var unavailable = new List<ManagedFileRecord>();
            var existing = await FindCandidateAsync(db, files, records, recording.Id, true, cancellationToken,
                unavailable: unavailable);
            if (existing != null) prepared = existing.File;
            else
            {
                prepared = await PlaceAsync(files, source, track, pendingKey, fresh: unavailable.Count > 0, cancellationToken);
                provisional = true;
            }
            KeptRecordingFile result;
            await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
            {
                await FenceFavoritePublicationAsync(db, publication, cancellationToken);
                var refreshed = await AuthorizeAsync(publication, cancellationToken, proof.PlaylistAccess);
                if (!SameSource(proof.Artifact, refreshed.Artifact)) throw Denied();
                await RequireUnchangedLinkAsync(db, actor, link, source, recording.Id, cancellationToken);

                unavailable.Clear();
                var winner = await FindCandidateAsync(db, files, records, recording.Id, true, cancellationToken,
                    unavailable: unavailable);
                var serving = winner?.File ?? prepared;
                var mime = winner?.MimeType ?? source.MimeType;
                await files.VerifyOwnedFileAsync(serving, cancellationToken);
                var replacement = winner is { Route: null }
                    ? (CanonicalReplaced: false, RetiredFiles: (IReadOnlyList<Guid>)[])
                    : await ReplaceUnavailableKeptFilesAsync(db, ownership, unavailable,
                        serving, recording.Id, winner?.Route, publication, proof.CorrelationId, cancellationToken);
                await ownership.AddReferenceAsync(serving.Id, new(Guid.CreateVersion7(), serving.Id, null,
                    serving.ScopeKey, publication.ReferenceKey, clock.UtcNow), cancellationToken);
                foreach (var fileId in new[] { prepared.Id, serving.Id }.Distinct())
                    await ReleasePendingAsync(db, ownership, fileId, pendingPrefix, cancellationToken);
                if (winner == null || replacement.CanonicalReplaced)
                    await SaveRouteAsync(db, recording.Id, serving.Id, winner?.Route, publication, metadata, proof.CorrelationId, cancellationToken);
                await CancelCleanupAsync(db, serving.Id, clock.UtcNow, cancellationToken);
                foreach (var fileId in replacement.RetiredFiles)
                    await QueueRetiredCleanupAsync(db, recording.Id, fileId, publication, proof.CorrelationId, cancellationToken);
                if (jobs != null)
                    await jobs.EnqueueInExistingTransactionAsync(db,
                        AudioQualityCheckJobHandler.Request(source.Id, publication.InitiatingUserId), cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                result = ToResult(recording.Id, serving, mime);
            }
            if (provisional) await CleanupPendingAsync(prepared, pendingKey);
            if (events != null) await events.KeptAsync(result.RecordingId);
            await EnsureLyricsAsync(result, publication.InitiatingUserId, proof.CorrelationId, cancellationToken);
            return result;
        }
        catch
        {
            if (provisional && prepared != null) await CleanupPendingAsync(prepared, pendingKey);
            throw;
        }
    }

    // Puts the download in the kept folder; fresh writes a new copy because the household's earlier one can't be used.
    private async Task<ManagedFileRecord> PlaceAsync(FilePlacementService files, VerifiedProviderDownloadArtifact source,
        ManagedTrackPathValues track, string pendingKey, bool fresh, CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(source.SourcePath);
        var request = new ManagedFilePlacementRequest(
            new(placement.RootId, Path.GetFullPath(placement.RootPath), null), source.SourcePath,
            KeptPathTemplate(placement.PathTemplate, track), track with { Extension = string.IsNullOrWhiteSpace(extension) ? ".bin" : extension },
            null, ManagedFileScopeKey.Create(null, placement.RootId), true, true, source.ContentSha256, source.Length)
        {
            ReferenceKey = pendingKey,
            DestinationIsImmutable = true
        };
        var placed = fresh
            ? await files.PlaceFreshHouseholdAsync(request, cancellationToken)
            : await files.PlaceAsync(request, cancellationToken);
        return placed.File;
    }

    private static async Task ReleasePendingAsync(AllstarrDbContext db, IManagedFileOwnershipStore ownership, Guid fileId,
        string pendingPrefix, CancellationToken cancellationToken)
    {
        var pending = await db.ManagedFileReferences.AsNoTracking().Where(item =>
            item.ManagedFileId == fileId && item.ReleasedAt == null &&
            item.ReferenceKey.StartsWith(pendingPrefix)).Select(item => item.ReferenceKey).ToArrayAsync(cancellationToken);
        foreach (var key in pending)
            await ownership.ReleaseReferenceAsync(fileId, key, cancellationToken);
    }

    // The recording plays from this file from now on. A replaced copy keeps who published it and from which download.
    private async Task SaveRouteAsync(AllstarrDbContext db, Guid recordingId, Guid fileId, RecordingKeptRouteEntity? earlier,
        KeptRecordingPublication publication, string metadata, string correlationId, CancellationToken cancellationToken)
    {
        var route = await db.Set<RecordingKeptRouteEntity>()
            .SingleOrDefaultAsync(item => item.CanonicalRecordingId == recordingId, cancellationToken);
        if (route == null)
        {
            route = new() { CanonicalRecordingId = recordingId, CreatedAt = clock.UtcNow };
            db.Add(route);
        }
        route.ManagedFileId = fileId;
        route.PublishedByUserId = earlier?.PublishedByUserId ?? publication.InitiatingUserId;
        route.PublicationJobId = earlier?.PublicationJobId ?? publication.DurableJobId;
        route.SourceArtifactId = earlier?.SourceArtifactId ?? publication.SourceArtifactId;
        var qualityJson = await db.Set<ProviderDownloadArtifactEntity>().Where(item => item.Id == route.SourceArtifactId)
            .Select(item => item.QualityCheckJson).SingleAsync(cancellationToken);
        route.DisplayMetadataJson = AudioQualityCheckJobHandler.WithCheck(metadata, AudioQualityCheckJobHandler.ReadCheck(qualityJson));
        route.UpdatedAt = clock.UtcNow;
        route.Revision++;
        db.AuditEvents.Add(new()
        {
            Id = Guid.CreateVersion7(),
            ActorUserId = publication.InitiatingUserId,
            Category = "kept-recording",
            Action = "published",
            Outcome = "success",
            CorrelationId = correlationId,
            SubjectType = "recording",
            SubjectId = recordingId.ToString("D"),
            CreatedAt = clock.UtcNow,
            DetailsJson = System.Text.Json.JsonSerializer.Serialize(new { recordingId, managedFileId = fileId })
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task QueueRetiredCleanupAsync(AllstarrDbContext db, Guid recordingId, Guid fileId, KeptRecordingPublication publication,
        string correlationId, CancellationToken cancellationToken)
    {
        if (jobs == null) throw new InvalidOperationException("The kept cleanup queue is unavailable.");
        await CancelCleanupAsync(db, fileId, clock.UtcNow, cancellationToken);
        await jobs.EnqueueInExistingTransactionAsync(db,
            new DurableJobEnqueueRequest<KeptRecordingCleanupPayload>(KeptCleanupJobType,
                $"kept:{fileId:N}:replacement:{publication.DurableJobId:N}",
                new(recordingId, fileId), publication.InitiatingUserId,
                CorrelationId: correlationId), cancellationToken);
    }

    // The source's link to the recording it is published for; refused unless a person or the catalog confirmed it.
    private async Task<(TrackIdentityResolution Link, CanonicalRecordingIdentity Recording)> ResolveSourceAsync(
        ProviderExecutionContext execution, VerifiedProviderDownloadArtifact source, Guid recordingId, CancellationToken cancellationToken)
    {
        var link = await identities.ResolveAsync(execution,
            new(source.ProviderId, ProviderResourceKind.Track, source.SourceExternalTrackId!), cancellationToken);
        if (link == null || link.Verification is not (ProviderIdentityVerification.Verified or ProviderIdentityVerification.Pinned) ||
            link.VerificationMethod is "automatic-suggestion" or
                ManualTrackAuthorityPolicy.ReleasedProviderVerificationMethod or ManualTrackAuthorityPolicy.ReplacedProviderVerificationMethod)
            throw Denied();
        var recording = await identities.ResolveRecordingAsync(execution.Actor, recordingId.ToString("D"), cancellationToken);
        var sourceRecording = await identities.ResolveRecordingAsync(execution.Actor, link.CanonicalRecordingId.ToString("D"), cancellationToken);
        if (recording == null || sourceRecording?.Id != recording.Id) throw Denied();
        return (link, recording);
    }

    private async Task RequireUnchangedLinkAsync(AllstarrDbContext db, ProviderActorContext actor, TrackIdentityResolution link,
        VerifiedProviderDownloadArtifact source, Guid recordingId, CancellationToken cancellationToken)
    {
        var currentLink = await db.ProviderTrackIdentities.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == link.LinkId, cancellationToken);
        if (currentLink == null || currentLink.Verification != link.Verification ||
            currentLink.VerificationMethod != link.VerificationMethod || currentLink.Scope != link.Scope ||
            currentLink.ProviderAccountId != link.ProviderAccountId || currentLink.ProviderId != source.ProviderId ||
            currentLink.ExternalId != source.SourceExternalTrackId) throw Denied();
        var currentRecording = await identities.ResolveRecordingAsync(actor,
            currentLink.CanonicalRecordingId.ToString("D"), cancellationToken);
        if (currentRecording?.Id != recordingId) throw Denied();
    }

    public async Task<KeptRecordingFile?> FindBySourceAsync(ProviderActorContext actor,
        ProviderExternalResourceId source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        source.RequireOwner(source.ProviderId, ProviderResourceKind.Track);
        if (actor.EffectiveUserId == null) return null;
        try
        {
            var recordingId = await ResolveKeptRecordingIdAsync(actor,
                $"ext-{source.ProviderId}-song-{source.Value}", cancellationToken);
            return recordingId == null ? null : await FindAsync(actor, recordingId.Value, cancellationToken);
        }
        catch (UnauthorizedAccessException) { return null; }
    }

    public async Task<KeptRecordingFile?> FindAsync(ProviderActorContext actor, Guid recordingId,
        CancellationToken cancellationToken = default)
    {
        if (actor.EffectiveUserId == null || recordingId == Guid.Empty) return null;
        try
        {
            var recording = await identities.ResolveRecordingAsync(actor, recordingId.ToString("D"), cancellationToken);
            if (recording == null) return null;
            await using var scope = scopes.CreateAsyncScope();
            var candidate = await FindCandidateAsync(scope.ServiceProvider.GetRequiredService<AllstarrDbContext>(),
                scope.ServiceProvider.GetRequiredService<FilePlacementService>(),
                scope.ServiceProvider.GetRequiredService<IManagedFileRemovalStore>(), recording.Id, true, cancellationToken);
            return candidate == null ? null : ToResult(recording.Id, candidate.File, candidate.MimeType);
        }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>The recording behind each of a song's ids, or nothing for a listener who may not ask.</summary>
    internal async Task<IReadOnlyDictionary<string, Guid>> ResolveForLyricsAsync(ProviderActorContext actor,
        IReadOnlyCollection<string> itemIds, CancellationToken cancellationToken)
    {
        try { return await ResolveKeptRecordingIdsAsync(actor, itemIds, cancellationToken); }
        catch (UnauthorizedAccessException) { return new Dictionary<string, Guid>(); }
    }

    internal async Task<KeptRecordingFile?> FindForLyricsAsync(Guid recordingId, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var candidate = await FindCandidateAsync(scope.ServiceProvider.GetRequiredService<AllstarrDbContext>(),
                scope.ServiceProvider.GetRequiredService<FilePlacementService>(),
                scope.ServiceProvider.GetRequiredService<IManagedFileRemovalStore>(), recordingId, true,
                cancellationToken, verifyContent: false);
            return candidate == null ? null : ToResult(recordingId, candidate.File, candidate.MimeType);
        }
        catch (UnauthorizedAccessException) { return null; }
    }

    public async Task<KeptRecordingRead?> OpenForPlaybackAsync(ProviderActorContext actor,
        ProviderExternalResourceId source, bool headOnly, CancellationToken cancellationToken = default)
    {
        source.RequireOwner(source.ProviderId, ProviderResourceKind.Track);
        if (actor.EffectiveUserId == null) return null;
        try
        {
            var recordingId = await ResolveKeptRecordingIdAsync(actor,
                $"ext-{source.ProviderId}-song-{source.Value}", cancellationToken);
            if (recordingId == null) return null;
            await using var scope = scopes.CreateAsyncScope();
            var files = scope.ServiceProvider.GetRequiredService<FilePlacementService>();
            var candidate = await FindCandidateAsync(scope.ServiceProvider.GetRequiredService<AllstarrDbContext>(), files,
                scope.ServiceProvider.GetRequiredService<IManagedFileRemovalStore>(), recordingId.Value, true, cancellationToken,
                verifyContent: false);
            if (candidate == null) return null;
            var result = ToResult(recordingId.Value, candidate.File, candidate.MimeType);
            var (media, provider) = await ReadSourceAsync(scope.ServiceProvider.GetRequiredService<AllstarrDbContext>(),
                result.ManagedFileId, result.ContentSha256, result.Length, cancellationToken);
            result = result with { Media = media, SourceProviderId = provider };
            var stream = files.OpenOwnedPlaybackRead(candidate.File, cancellationToken);
            if (headOnly) { await stream.DisposeAsync(); stream = null; }
            return new(result, stream);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static async Task<(ProviderMediaFormat? Media, string? Provider)> ReadSourceAsync(AllstarrDbContext db,
        Guid fileId, string hash, long length, CancellationToken cancellationToken)
    {
        var source = await (from route in db.Set<RecordingKeptRouteEntity>().AsNoTracking()
                            join artifact in db.Set<ProviderDownloadArtifactEntity>().AsNoTracking()
                                on route.SourceArtifactId equals artifact.Id
                            where route.ManagedFileId == fileId && artifact.ContentSha256 == hash && artifact.Length == length
                            select artifact).FirstOrDefaultAsync(cancellationToken);
        return source == null ? default : (new(source.MimeType ?? "application/octet-stream",
            source.Container ?? "unknown", source.Codec ?? "unknown", source.Bitrate is > 0 ? source.Bitrate : null,
            source.SampleRate is > 0 ? source.SampleRate : null, source.BitDepth is > 0 ? source.BitDepth : null,
            source.Channels is > 0 ? source.Channels : null), source.ProviderId);
    }

    private async Task<Candidate?> FindCandidateAsync(AllstarrDbContext db, FilePlacementService files,
        IManagedFileRemovalStore records, Guid recordingId, bool skipUnavailable, CancellationToken cancellationToken,
        bool verifyContent = true, ICollection<ManagedFileRecord>? unavailable = null)
    {
        // Recording merges flatten all earlier aliases onto the surviving recording.
        var routes = await (from route in db.Set<RecordingKeptRouteEntity>().AsNoTracking()
                            join recording in db.CanonicalRecordings.AsNoTracking() on route.CanonicalRecordingId equals recording.Id
                            where recording.Id == recordingId || recording.MergedIntoId == recordingId
                            orderby route.CanonicalRecordingId == recordingId descending, route.CreatedAt, route.ManagedFileId
                            select route).ToArrayAsync(cancellationToken);
        foreach (var route in routes)
        {
            var file = await records.GetAsync(route.ManagedFileId, cancellationToken);
            if (file == null) continue;
            try
            {
                ValidateHousehold(file);
                if (verifyContent) await files.VerifyOwnedFileAsync(file, cancellationToken);
                else files.VerifyOwnedFileIdentity(file, cancellationToken);
                var mime = await db.Set<ProviderDownloadArtifactEntity>().AsNoTracking()
                    .Where(item => item.Id == route.SourceArtifactId).Select(item => item.MimeType).SingleAsync(cancellationToken);
                return new(file, mime, route);
            }
            catch (Exception error) when (skipUnavailable && error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                unavailable?.Add(file);
            }
        }
        return await FindLegacyCandidateAsync(db, files, records, recordingId, skipUnavailable, verifyContent, cancellationToken);
    }

    private async Task CleanupPendingAsync(ManagedFileRecord file, string pendingKey)
    {
        try
        {
            await using var cleanup = scopes.CreateAsyncScope();
            var db = cleanup.ServiceProvider.GetRequiredService<AllstarrDbContext>();
            if (await db.ManagedFileReferences.AsNoTracking().AnyAsync(item => item.ManagedFileId == file.Id &&
                item.ReferenceKey == pendingKey && item.ReleasedAt == null))
                await cleanup.ServiceProvider.GetRequiredService<IManagedFileOwnershipStore>()
                    .ReleaseReferenceAsync(file.Id, pendingKey, CancellationToken.None);
            await cleanup.ServiceProvider.GetRequiredService<ManagedFileRemovalService>()
                .RemoveUnpublishedAsync(file.Id, file.ScopeKey, CancellationToken.None);
        }
        catch (Exception error)
        {
            logger?.LogWarning("Unpublished kept cleanup did not finish ({ExceptionType})", error.GetType().Name);
        }
    }

    private sealed record Candidate(ManagedFileRecord File, string? MimeType, RecordingKeptRouteEntity? Route);

    private async Task<(ProviderAccountContext? Account, string CorrelationId, ProviderDownloadArtifactEntity Artifact,
        allstarr.Core.Protocols.BackendLibraryAccessContext? PlaylistAccess)> AuthorizeAsync(
        KeptRecordingPublication request, CancellationToken cancellationToken,
        allstarr.Core.Protocols.BackendLibraryAccessContext? playlistAccess = null)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(item => item.Id == request.DurableJobId &&
            item.OwnerUserId == request.InitiatingUserId && item.State == DurableJobState.Running &&
            item.AttemptCount == request.AttemptNumber &&
            item.CancellationRequestedAt == null, cancellationToken);
        var artifact = await db.Set<ProviderDownloadArtifactEntity>().AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == request.SourceArtifactId && item.DurableJobId == request.DurableJobId &&
            item.OwnerUserId == request.InitiatingUserId && item.ProviderId == request.SourceProviderId &&
            item.State == ProviderDownloadArtifactState.Verified && item.SupersededAt == null &&
            item.SourceExternalTrackId != null, cancellationToken);
        if (job == null || artifact == null || !await db.Users.AnyAsync(item =>
                item.Id == request.InitiatingUserId && item.Enabled, cancellationToken)) throw Denied();
        if (await PublicationPredatesDeletionAsync(db, request.RecordingId, job, cancellationToken)) throw Denied();
        await AuthorizeFavoritePublicationAsync(db, job, request, cancellationToken);
        playlistAccess = await AuthorizePlaylistPublicationAsync(db, job, request, playlistAccess, cancellationToken);
        await AuthorizeExplicitKeepPublicationAsync(db, job, request, cancellationToken);
        if (!await db.Set<ProviderDownloadWorkspaceEntity>().AsNoTracking().AnyAsync(workspace =>
                workspace.Id == artifact.WorkspaceRecordId && workspace.WorkspaceId == artifact.WorkspaceId &&
                workspace.OwnerUserId == artifact.OwnerUserId && workspace.DurableJobId == artifact.DurableJobId &&
                workspace.ProviderId == artifact.ProviderId && workspace.ProviderAccountId == artifact.ProviderAccountId,
                cancellationToken)) throw Denied();
        ProviderAccountContext? account = null;
        if (artifact.ProviderAccountId is { } accountId)
        {
            var saved = await db.ProviderAccounts.AsNoTracking().SingleOrDefaultAsync(item => item.Id == accountId &&
                item.ProviderId == artifact.ProviderId && item.Enabled && item.Revision == artifact.SourceAccountRevision &&
                (item.OwnerUserId == null || item.OwnerUserId == request.InitiatingUserId), cancellationToken);
            if (saved == null) throw Denied();
            account = new(saved.Id, saved.ProviderId, saved.Scope, saved.Revision,
                ownerUserId: saved.OwnerUserId, secretReferenceId: saved.SecretReferenceId);
        }
        else if (artifact.SourceAccountRevision != null) throw Denied();
        return (account, job.CorrelationId, artifact, playlistAccess);
    }

    private static bool SameSource(ProviderDownloadArtifactEntity first, ProviderDownloadArtifactEntity second) =>
        first.Id == second.Id && first.OwnerUserId == second.OwnerUserId && first.DurableJobId == second.DurableJobId &&
        first.ProviderId == second.ProviderId && first.ProviderAccountId == second.ProviderAccountId &&
        first.SourceExternalTrackId == second.SourceExternalTrackId && first.SourceAccountRevision == second.SourceAccountRevision &&
        first.ContentSha256 == second.ContentSha256 && first.Length == second.Length &&
        first.WorkspaceRecordId == second.WorkspaceRecordId && first.WorkspaceId == second.WorkspaceId &&
        first.RelativePath == second.RelativePath &&
        first.MimeType == second.MimeType && first.Container == second.Container && first.Codec == second.Codec;

    private static void ValidateHousehold(ManagedFileRecord file)
    {
        if (file.OwnerUserId != null || file.SourceJobId != null || !file.IsManaged)
            throw Denied();
    }
    private static KeptRecordingFile ToResult(Guid recordingId, ManagedFileRecord file, string? mime) =>
        new(recordingId, file.Id, file.Length, file.ContentSha256, mime ?? "application/octet-stream", file.CanonicalPath);
    private static UnauthorizedAccessException Denied() => new("The source is not authorized for household kept publication.");
}
