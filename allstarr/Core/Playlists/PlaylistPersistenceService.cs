using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Identity;
using allstarr.Core.Jobs;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Core.Settings;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Playlists;

public sealed record ExternalSnapshotInput(
    Guid? ProviderAccountId, string ProviderId, string ResourceKind,
    string ExternalIdHash, int SnapshotVersion, string ProviderRevision, string PayloadJson,
    string PayloadSha256, Guid? ProviderTrackIdentityId = null, Guid? SourceJobId = null);
public sealed record MatchDecisionInput(
    Guid ExternalSnapshotId, Guid? LibraryTrackId, Guid? CanonicalRecordingId,
    TrackMatchState State, double Confidence, double Threshold, int DecisionVersion,
    int SourceSnapshotVersion, long LibraryIndexRevision, string MatcherVersion,
    string PolicyVersion, string CandidateResultsJson, string ReasonsJson, string WarningsJson)
{
    public static MatchDecisionInput FromDecision(
        Guid externalSnapshotId,
        Guid? canonicalRecordingId,
        TrackMatchDecision decision,
        int decisionVersion,
        int sourceSnapshotVersion,
        long libraryIndexRevision,
        string policyVersion) => new(
        externalSnapshotId,
        decision.SelectedLibraryTrackId,
        canonicalRecordingId,
        Enum.Parse<TrackMatchState>(decision.State.ToString(), true),
        decision.Confidence,
        decision.AcceptThreshold,
        decisionVersion,
        sourceSnapshotVersion,
        libraryIndexRevision,
        TrackMatchDecisionEngine.AlgorithmVersion,
        policyVersion,
        JsonSerializer.Serialize(decision.Candidates),
        JsonSerializer.Serialize(decision.Reasons),
        JsonSerializer.Serialize(decision.Warnings));

    public static MatchDecisionInput FromExternalDecision(
        Guid externalSnapshotId,
        Guid canonicalRecordingId,
        TrackMatchDecision decision,
        int decisionVersion,
        int sourceSnapshotVersion,
        long libraryIndexRevision,
        string policyVersion) => new(
        externalSnapshotId,
        null,
        canonicalRecordingId,
        Enum.Parse<TrackMatchState>(decision.State.ToString(), true),
        decision.Confidence,
        decision.AcceptThreshold,
        decisionVersion,
        sourceSnapshotVersion,
        libraryIndexRevision,
        TrackMatchDecisionEngine.AlgorithmVersion,
        policyVersion,
        JsonSerializer.Serialize(decision.Candidates),
        JsonSerializer.Serialize(decision.Reasons),
        JsonSerializer.Serialize(decision.Warnings));
}
public sealed record ManualOverrideInput(
    Guid ExternalSnapshotId, ManualOverrideDecision Decision,
    Guid? LibraryTrackId, string Reason, ManualAuthorityRevision? ExpectedAuthority = null);

public sealed record PlaylistLinkInput(Guid? ProviderAccountId, string SourceProviderId, string SourcePlaylistId, string SourcePlaylistIdHash, string TargetProtocol, string TargetBackendInstanceId, PlaylistLinkMode Mode, PlaylistMaterializationMode MaterializationMode, string RuleVersion, string PolicyVersion, Guid? ScheduleId = null, string? TargetPlaylistId = null, Guid? TargetCredentialReferenceId = null, bool MirrorStaleEntries = false, bool PreserveManualEntries = true, bool SyncName = true, bool SyncDescription = true, bool SyncArtwork = true, PlaylistProjectionMode ProjectionMode = PlaylistProjectionMode.Resolved, PlaylistImportMode ImportMode = PlaylistImportMode.Linked, PlaylistTrackRetention TrackRetention = PlaylistTrackRetention.OnDemand, string? Name = null);
public sealed record PlaylistLinkUpdate(long ExpectedRevision, PlaylistLinkMode Mode, PlaylistMaterializationMode MaterializationMode, string RuleVersion, string PolicyVersion, Guid? ScheduleId, string? TargetPlaylistId, bool MirrorStaleEntries, bool PreserveManualEntries, bool SyncName, bool SyncDescription, bool SyncArtwork, Guid? TargetCredentialReferenceId = null, PlaylistProjectionMode ProjectionMode = PlaylistProjectionMode.Resolved, PlaylistImportMode? ImportMode = null, PlaylistTrackRetention? TrackRetention = null);
public sealed record PlaylistSourceEntryInput(int Position, Guid ExternalMetadataSnapshotId, string SourceEntryIdHash, DateTimeOffset? SourceAddedAt = null);
public sealed record PlaylistSourceSnapshotInput(int SnapshotVersion, string ProviderRevision, string? ETag, string Name, string? Description, string? ArtworkReferenceKey, string PayloadSha256, IReadOnlyList<PlaylistSourceEntryInput> Entries, Guid? SourceJobId = null);
public sealed record PersistedPlaylistPreviewEntry(
    int Position,
    Guid ExternalSnapshotId,
    TrackMatchState State,
    Guid? LibraryTrackId,
    ManualOverrideDecision? Override,
    Guid SourceEntryId = default,
    string SourceTrackReference = "",
    PlaylistSourceIdentity? SourceIdentity = null,
    PlaylistSourceMetadata? SourceMetadata = null,
    PlaylistResolvedRoute? ResolvedRoute = null,
    bool TargetEligible = false,
    string OutcomeCode = PlaylistMaterializationOutcomeCodes.SkippedUnresolved,
    int? TargetPosition = null,
    PlaylistPreviewEntryStatus Status = PlaylistPreviewEntryStatus.Unresolved,
    Guid? DuplicateOfSourceEntryId = null);
public sealed record PlaylistPreview(
    Guid LinkId,
    Guid SnapshotId,
    string Name,
    string? Description,
    string? ArtworkReferenceKey,
    IReadOnlyList<PersistedPlaylistPreviewEntry> Entries)
{
    public string SourceRevision { get; init; } = string.Empty;
    public string TargetProtocol { get; init; } = string.Empty;
    public string TargetBackendInstanceId { get; init; } = string.Empty;
}
public sealed record PlaylistRunInput(Guid SnapshotId, long Generation, string IdempotencyKey, string RuleVersion, PlaylistMaterializationMode MaterializationMode, PlaylistSyncState State, string? TargetRevisionBefore, Guid? ScheduleId = null, Guid? JobId = null);
public sealed record PlaylistRunEntryInput(Guid SourceEntryId, Guid? TrackMatchId, Guid? LibraryTrackId, int SourcePosition, int? TargetPosition, PlaylistEntryOutcome Outcome, string? OutcomeCode, string DetailsJson);

public interface IPlaylistPersistenceService
{
    Task<PlaylistLinkRecord> CreateLinkAsync(ProtocolExecutionContext context, PlaylistLinkInput input, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PlaylistLinkRecord>> ListLinksAsync(ProtocolExecutionContext context, CancellationToken cancellationToken = default);
    Task<PlaylistLinkRecord> GetLinkAsync(ProtocolExecutionContext context, Guid linkId, CancellationToken cancellationToken = default);
    Task<PlaylistLinkRecord> UpdateLinkAsync(ProtocolExecutionContext context, Guid linkId, PlaylistLinkUpdate update, CancellationToken cancellationToken = default);
    Task DeleteLinkAsync(ProtocolExecutionContext context, Guid linkId, long expectedRevision, CancellationToken cancellationToken = default);
    Task<PlaylistSourceSnapshotRecord> CaptureSourceSnapshotAsync(ProtocolExecutionContext context, Guid linkId, PlaylistSourceSnapshotInput input, CancellationToken cancellationToken = default);
    Task<PlaylistPreview> ReadPreviewAsync(ProtocolExecutionContext context, Guid linkId, Guid snapshotId, CancellationToken cancellationToken = default);
    Task<PlaylistPreview> ReadPreviewPageAsync(ProtocolExecutionContext context, Guid linkId, Guid snapshotId, int offset, int limit, CancellationToken cancellationToken = default);
    Task<PlaylistSyncRunRecord> RecordRunAsync(ProtocolExecutionContext context, Guid linkId, PlaylistRunInput input, IReadOnlyList<PlaylistRunEntryInput> results, CancellationToken cancellationToken = default);
}

/// <summary>Owns durable playlist links, source snapshots, previews, and sync-run evidence.</summary>
public sealed class PlaylistPersistenceService : IPlaylistPersistenceService
{
    private static readonly JsonSerializerOptions PreviewJson = new() { PropertyNameCaseInsensitive = true };
    private readonly IDbContextFactory<AllstarrDbContext> _factory;
    private readonly ProviderAccountResolver _accounts;
    private readonly IPlatformClock _clock;
    private readonly ITrackMatchRepository _trackMatches;
    private readonly PlaylistMaterializationPlanner _planner;
    private readonly IBackendLibraryAccessResolver _libraryAccess;
    private readonly IProtocolProviderGateway? _providerGateway;
    private readonly IProviderRegistry? _registry;
    private readonly IEffectiveProviderPolicyResolver? _providerPolicies;
    private readonly allstarr.Core.ManagedFiles.RecordingKeptFiles? _kept;
    public PlaylistPersistenceService(
        IDbContextFactory<AllstarrDbContext> factory,
        ProviderAccountResolver accounts,
        IPlatformClock clock,
        ITrackMatchRepository trackMatches,
        IBackendLibraryAccessResolver libraryAccess,
        PlaylistMaterializationPlanner? planner = null,
        IProtocolProviderGateway? providerGateway = null, IProviderRegistry? registry = null,
        allstarr.Core.ManagedFiles.RecordingKeptFiles? kept = null,
        IEffectiveProviderPolicyResolver? providerPolicies = null) =>
        (_factory, _accounts, _clock, _trackMatches, _planner, _libraryAccess, _providerGateway, _registry, _kept, _providerPolicies) =
        (factory, accounts, clock, trackMatches, planner ?? new PlaylistMaterializationPlanner(), libraryAccess, providerGateway, registry, kept, providerPolicies);

    public async Task<PlaylistLinkRecord> CreateLinkAsync(ProtocolExecutionContext context, PlaylistLinkInput input, CancellationToken cancellationToken = default)
    {
        var (principal, actor) = PersistenceGuard.Require(context);
        PersistenceGuard.Required(input.RuleVersion, nameof(input.RuleVersion)); PersistenceGuard.Required(input.PolicyVersion, nameof(input.PolicyVersion)); PersistenceGuard.ValidateStableReference(input.TargetPlaylistId, nameof(input.TargetPlaylistId));
        ValidateImportPolicy(input.ImportMode, input.TrackRetention, input.ScheduleId);
        if (input.SourcePlaylistIdHash.Length != 64) throw new ArgumentException("A source playlist hash is required.", nameof(input));
        var providerId = PersistenceGuard.Required(input.SourceProviderId, nameof(input.SourceProviderId)).ToLowerInvariant();
        if (providerId == "listenbrainz" && input.SourcePlaylistId.StartsWith("createdfor:", StringComparison.Ordinal))
        {
            if (!input.ProviderAccountId.HasValue) throw new UnauthorizedAccessException("Follow newest requires your personal ListenBrainz account.");
            if (input.ImportMode != PlaylistImportMode.Linked) throw new ArgumentException("Follow newest requires a linked playlist.", nameof(input));
        }
        if (input.ProviderAccountId.HasValue)
            _ = await _accounts.ResolveAsync(new ProviderAccountResolutionRequest(principal, providerId, "playlist", input.ProviderAccountId,
                AllowSharedAccount: providerId is not ("listenbrainz" or "lastfm")), cancellationToken)
                ?? throw new UnauthorizedAccessException("The provider account is unavailable.");
        else
        {
            PersistenceGuard.RequirePublicPlaylistSource(_registry, providerId);
            if (providerId == "spotify" && input.SourcePlaylistId == Core.Providers.Spotify.SpotifyPlaylistReference.LikedSongsId)
                throw new UnauthorizedAccessException("Liked Songs requires a selected Spotify account.");
        }
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var existing = await db.PlaylistLinks.AsNoTracking().SingleOrDefaultAsync(item => item.OwnerUserId == actor.EffectiveUserId && item.ProviderAccountId == input.ProviderAccountId && item.SourceProviderId == providerId && item.SourcePlaylistIdHash == input.SourcePlaylistIdHash && item.TargetProtocol == input.TargetProtocol && item.TargetBackendInstanceId == input.TargetBackendInstanceId, cancellationToken);
        if (PlaylistSourceKinds.Classify(providerId, input.SourcePlaylistId, null, null) == PlaylistSourceKinds.Feed &&
            (existing == null || existing.Mode == PlaylistLinkMode.Virtual && existing.TargetPlaylistId == null))
            input = input with
            {
                Mode = PlaylistLinkMode.Virtual,
                ProjectionMode = PlaylistProjectionMode.Resolved,
                TargetPlaylistId = null,
                TargetCredentialReferenceId = null
            };
        if (existing != null && await PlaylistUnlink.FindAsync(db, existing, cancellationToken) is { } unlinked)
            return await PlaylistUnlink.RelinkAsync(db, context, existing.Id, unlinked, input, _clock.UtcNow, cancellationToken);
        if (existing != null)
        {
            if (existing.ImportMode == PlaylistImportMode.Linked && input.ImportMode == PlaylistImportMode.Linked &&
                input.TargetPlaylistId == null &&
                await PlaylistAppRemoval.FindAsync(db, existing, cancellationToken) != null)
                return existing;
            if (existing.DestinationMode != (input.TargetPlaylistId == null ? PlaylistDestinationMode.New : PlaylistDestinationMode.Existing) ||
                existing.ImportMode != input.ImportMode || existing.TrackRetention != input.TrackRetention ||
                (input.TargetPlaylistId != null && !string.Equals(existing.TargetPlaylistId, input.TargetPlaylistId, StringComparison.Ordinal)))
                throw new ArgumentException("This source playlist is already imported with different settings. Edit its destination or storage settings, or remove its link before importing with different behavior.", nameof(input));
            return existing;
        }
        var record = new PlaylistLinkRecord
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = actor.EffectiveUserId!.Value,
            ProviderAccountId = input.ProviderAccountId,
            ScheduleId = input.ScheduleId,
            Enabled = true,
            SourceProviderId = providerId,
            SourcePlaylistId = PersistenceGuard.Required(input.SourcePlaylistId, nameof(input.SourcePlaylistId)),
            SourcePlaylistIdHash = input.SourcePlaylistIdHash,
            TargetProtocol = PersistenceGuard.Required(input.TargetProtocol, nameof(input.TargetProtocol)).ToLowerInvariant(),
            TargetBackendInstanceId = PersistenceGuard.Required(input.TargetBackendInstanceId, nameof(input.TargetBackendInstanceId)),
            TargetPlaylistId = input.TargetPlaylistId,
            DestinationMode = input.TargetPlaylistId == null ? PlaylistDestinationMode.New : PlaylistDestinationMode.Existing,
            TargetCredentialReferenceId = input.TargetCredentialReferenceId,
            Mode = input.Mode,
            ProjectionMode = input.ProjectionMode,
            MaterializationMode = input.MaterializationMode,
            ImportMode = input.ImportMode,
            TrackRetention = input.TrackRetention,
            MirrorStaleEntries = input.MirrorStaleEntries,
            PreserveManualEntries = input.PreserveManualEntries,
            // A link into a playlist the listener already had leaves its name, description and cover alone.
            SyncName = input.SyncName && input.TargetPlaylistId == null,
            SyncDescription = input.SyncDescription && input.TargetPlaylistId == null,
            SyncArtwork = input.SyncArtwork && input.TargetPlaylistId == null,
            RuleVersion = input.RuleVersion.Trim(),
            PolicyVersion = input.PolicyVersion.Trim(),
            CreatedAt = _clock.UtcNow,
            UpdatedAt = _clock.UtcNow
        };
        db.PlaylistLinks.Add(record);
        if (PlaylistFirstSync.NameMarker(record, input.Name, context.VerifiedBackendPrincipalId, context.CorrelationId, _clock.UtcNow) is { } name)
            db.ExternalMetadataSnapshots.Add(name);
        await db.SaveChangesAsync(cancellationToken); return record;
    }

    public async Task<IReadOnlyList<PlaylistLinkRecord>> ListLinksAsync(ProtocolExecutionContext context, CancellationToken cancellationToken = default)
    {
        var actor = context.RequireActor();
        _ = context.Principal ?? throw new UnauthorizedAccessException("A linked actor is required.");
        if (!actor.EffectiveUserId.HasValue) throw new UnauthorizedAccessException("A user owner is required.");
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var query = db.PlaylistLinks.AsNoTracking();
        if (actor.Kind != ProviderActorKind.Administrator) query = query.Where(item => item.OwnerUserId == actor.EffectiveUserId);
        return await query.OrderBy(item => item.CreatedAt).ToListAsync(cancellationToken);
    }

    public async Task<PlaylistLinkRecord> GetLinkAsync(ProtocolExecutionContext context, Guid linkId, CancellationToken cancellationToken = default)
    {
        var actor = context.RequireActor(); await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var record = await db.PlaylistLinks.AsNoTracking().SingleOrDefaultAsync(item => item.Id == linkId, cancellationToken) ?? throw new KeyNotFoundException("Playlist link not found.");
        PersistenceGuard.RequireOwner(actor, record.OwnerUserId); return record;
    }

    public async Task<PlaylistLinkRecord> UpdateLinkAsync(ProtocolExecutionContext context, Guid linkId, PlaylistLinkUpdate update, CancellationToken cancellationToken = default)
    {
        var actor = context.RequireActor(); PersistenceGuard.Required(update.RuleVersion, nameof(update.RuleVersion)); PersistenceGuard.Required(update.PolicyVersion, nameof(update.PolicyVersion)); PersistenceGuard.ValidateStableReference(update.TargetPlaylistId, nameof(update.TargetPlaylistId));
        var access = _kept != null && update.TrackRetention == PlaylistTrackRetention.KeepAll
            ? await _libraryAccess.ResolveUserAsync(actor.EffectiveUserId!.Value, cancellationToken)
            : BackendLibraryAccessContext.Unavailable;
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var preparation = _kept != null && update.TrackRetention == PlaylistTrackRetention.KeepAll
            ? await _kept.PreparePlaylistInterestsAsync(db, linkId, update.ExpectedRevision, actor.EffectiveUserId!.Value,
                access, cancellationToken)
            : null;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var record = await db.PlaylistLinks.SingleOrDefaultAsync(item => item.Id == linkId, cancellationToken) ?? throw new KeyNotFoundException("Playlist link not found.");
        PersistenceGuard.RequireOwner(actor, record.OwnerUserId); if (record.Revision != update.ExpectedRevision) throw new DbUpdateConcurrencyException("The playlist link changed before this update.");
        if (update.ImportMode.HasValue && update.ImportMode != record.ImportMode)
            throw new InvalidOperationException("Import behavior cannot be changed after playlist creation.");
        var trackRetention = update.TrackRetention ?? record.TrackRetention;
        var retentionChanged = trackRetention != record.TrackRetention;
        ValidateImportPolicy(record.ImportMode, trackRetention, update.ScheduleId);
        await PlaylistDestinationChange.ApplyAsync(db, record, update.TargetPlaylistId, _clock.UtcNow, cancellationToken);
        record.Mode = update.Mode; record.ProjectionMode = update.ProjectionMode; record.MaterializationMode = update.MaterializationMode; record.TrackRetention = trackRetention; record.RuleVersion = update.RuleVersion.Trim(); record.PolicyVersion = update.PolicyVersion.Trim(); record.ScheduleId = update.ScheduleId; record.TargetPlaylistId = update.TargetPlaylistId; record.TargetCredentialReferenceId = update.TargetCredentialReferenceId; record.MirrorStaleEntries = update.MirrorStaleEntries; record.PreserveManualEntries = update.PreserveManualEntries; record.SyncName = update.SyncName; record.SyncDescription = update.SyncDescription; record.SyncArtwork = update.SyncArtwork; record.UpdatedAt = _clock.UtcNow; record.Revision++;
        await db.SaveChangesAsync(cancellationToken);
        if (retentionChanged && _kept != null)
        {
            await _kept.StagePlaylistInterestsAsync(db, record, access, context.CorrelationId, cancellationToken,
                preparation: preparation);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return record;
    }

    private static void ValidateImportPolicy(
        PlaylistImportMode importMode,
        PlaylistTrackRetention trackRetention,
        Guid? scheduleId)
    {
        if (!Enum.IsDefined(importMode)) throw new ArgumentOutOfRangeException(nameof(importMode));
        if (!Enum.IsDefined(trackRetention)) throw new ArgumentOutOfRangeException(nameof(trackRetention));
        if (importMode == PlaylistImportMode.OneTime && scheduleId.HasValue)
            throw new ArgumentException("A one-time import cannot have an update schedule.", nameof(scheduleId));
    }

    public async Task DeleteLinkAsync(
        ProtocolExecutionContext context, Guid linkId, long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        var actor = context.RequireActor();
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var record = await db.PlaylistLinks.SingleOrDefaultAsync(item =>
            item.Id == linkId, cancellationToken)
            ?? throw new KeyNotFoundException("Playlist link not found.");
        PersistenceGuard.RequireOwner(actor, record.OwnerUserId);
        if (record.Revision != expectedRevision)
            throw new DbUpdateConcurrencyException("The playlist link changed before it could be removed.");

        if (_kept != null)
            await _kept.StagePlaylistInterestsAsync(db, record, BackendLibraryAccessContext.Unavailable,
                context.CorrelationId, cancellationToken, deleting: true);

        await allstarr.Core.Music.SavedLibraryReader.ArchiveSourceAsync(db, context, record, _clock.UtcNow, cancellationToken);

        var snapshotIds = await db.PlaylistSourceSnapshots
            .Where(item => item.PlaylistLinkId == linkId)
            .Select(item => item.Id).ToListAsync(cancellationToken);
        var sourceEntryIds = await db.PlaylistSourceEntries
            .Where(item => snapshotIds.Contains(item.PlaylistSourceSnapshotId))
            .Select(item => item.Id).ToListAsync(cancellationToken);
        var runIds = await db.PlaylistSyncRuns
            .Where(item => item.PlaylistLinkId == linkId)
            .Select(item => item.Id).ToListAsync(cancellationToken);

        await db.PlaylistSyncEntryResults
            .Where(item => runIds.Contains(item.PlaylistSyncRunId) || sourceEntryIds.Contains(item.PlaylistSourceEntryId))
            .ExecuteDeleteAsync(cancellationToken);
        await db.PlaylistTargetMemberships
            .Where(item => item.PlaylistLinkId == linkId)
            .ExecuteDeleteAsync(cancellationToken);
        await db.PlaylistSyncRuns
            .Where(item => item.PlaylistLinkId == linkId)
            .ExecuteDeleteAsync(cancellationToken);
        await db.PlaylistSourceEntries
            .Where(item => snapshotIds.Contains(item.PlaylistSourceSnapshotId))
            .ExecuteDeleteAsync(cancellationToken);
        await db.PlaylistSourceSnapshots
            .Where(item => item.PlaylistLinkId == linkId)
            .ExecuteDeleteAsync(cancellationToken);
        db.InvalidateFeedReads(record.OwnerUserId);

        if (record.ScheduleId is { } scheduleId &&
            !await db.PlaylistLinks.AnyAsync(item => item.Id != linkId &&
                                                     item.OwnerUserId == record.OwnerUserId &&
                                                     item.ScheduleId == scheduleId, cancellationToken))
        {
            var schedule = await db.JobSchedules.SingleOrDefaultAsync(item => item.Id == scheduleId &&
                                                                               item.OwnerUserId == record.OwnerUserId,
                cancellationToken);
            if (schedule != null)
            {
                schedule.Enabled = false;
                schedule.NextRunAt = null;
                schedule.Revision++;
            }
        }

        await DurableJobQueue.CancelPlaylistLinkWorkInExistingTransactionAsync(
            db, record.OwnerUserId, linkId, _clock.UtcNow, cancellationToken);
        db.PlaylistLinks.Remove(record);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<PlaylistSourceSnapshotRecord> CaptureSourceSnapshotAsync(ProtocolExecutionContext context, Guid linkId, PlaylistSourceSnapshotInput input, CancellationToken cancellationToken = default)
    {
        var actor = context.RequireActor(); if (input.SnapshotVersion <= 0 || input.Entries.Select((entry, index) => entry.Position == index).Any(valid => !valid)) throw new ArgumentException("Snapshot entries must use contiguous source order.", nameof(input));
        if (input.Entries.Any(entry => entry.SourceEntryIdHash.Length != 64 || entry.SourceEntryIdHash.Any(character => !Uri.IsHexDigit(character)))) throw new ArgumentException("Every source entry requires a SHA-256 identity hash.", nameof(input));
        PersistenceGuard.Required(input.ProviderRevision, nameof(input.ProviderRevision)); PersistenceGuard.Required(input.Name, nameof(input.Name)); PersistenceGuard.ValidateStableReference(input.ArtworkReferenceKey, nameof(input.ArtworkReferenceKey));
        if (input.PayloadSha256.Length != 64) throw new ArgumentException("A payload hash is required.", nameof(input));
        await using var db = await _factory.CreateDbContextAsync(cancellationToken); var link = await db.PlaylistLinks.SingleOrDefaultAsync(item => item.Id == linkId, cancellationToken) ?? throw new KeyNotFoundException("Playlist link not found."); PersistenceGuard.RequireOwner(actor, link.OwnerUserId);
        var existing = await db.PlaylistSourceSnapshots.AsNoTracking().SingleOrDefaultAsync(item =>
            item.OwnerUserId == link.OwnerUserId &&
            item.ProviderAccountId == link.ProviderAccountId &&
            item.PlaylistLinkId == link.Id &&
            item.SnapshotVersion == input.SnapshotVersion, cancellationToken);
        if (existing != null)
        {
            if (existing.PayloadSha256 != input.PayloadSha256)
                throw new InvalidOperationException("The immutable playlist snapshot version already has different content.");
            return existing;
        }
        var ids = input.Entries.Select(item => item.ExternalMetadataSnapshotId).Distinct().ToArray();
        var targetProtocols = TargetProtocols(link.TargetProtocol);
        var owned = await db.ExternalMetadataSnapshots.CountAsync(item =>
            ids.Contains(item.Id) &&
            item.OwnerUserId == link.OwnerUserId &&
            item.ProviderAccountId == link.ProviderAccountId &&
            item.ProviderId == link.SourceProviderId &&
            item.ResourceKind == "track" &&
            item.BackendInstanceId == link.TargetBackendInstanceId &&
            targetProtocols.Contains(item.Protocol), cancellationToken);
        if (owned != ids.Length)
            throw new UnauthorizedAccessException("A source entry snapshot is outside the playlist scope or account.");
        var snapshot = new PlaylistSourceSnapshotRecord { Id = Guid.CreateVersion7(), OwnerUserId = link.OwnerUserId, PlaylistLinkId = link.Id, ProviderAccountId = link.ProviderAccountId, SourceJobId = input.SourceJobId, SnapshotVersion = input.SnapshotVersion, ProviderRevision = input.ProviderRevision.Trim(), ETag = input.ETag, Name = input.Name.Trim(), Description = input.Description?.Trim(), ArtworkReferenceKey = input.ArtworkReferenceKey, PayloadSha256 = input.PayloadSha256, CorrelationId = context.CorrelationId, RetrievedAt = _clock.UtcNow };
        db.PlaylistSourceSnapshots.Add(snapshot); await db.SaveChangesAsync(cancellationToken);
        db.PlaylistSourceEntries.AddRange(input.Entries.Select(entry => new PlaylistSourceEntryRecord { Id = Guid.CreateVersion7(), PlaylistSourceSnapshotId = snapshot.Id, ExternalMetadataSnapshotId = entry.ExternalMetadataSnapshotId, SourcePosition = entry.Position, SourceEntryIdHash = entry.SourceEntryIdHash, SourceAddedAt = entry.SourceAddedAt })); await db.SaveChangesAsync(cancellationToken); return snapshot;
    }

    public Task<PlaylistPreview> ReadPreviewAsync(ProtocolExecutionContext context, Guid linkId, Guid snapshotId, CancellationToken cancellationToken = default) =>
        ReadPreviewCoreAsync(context, linkId, snapshotId, 0, null, cancellationToken);

    public Task<PlaylistPreview> ReadPreviewPageAsync(ProtocolExecutionContext context, Guid linkId, Guid snapshotId, int offset, int limit, CancellationToken cancellationToken = default) =>
        ReadPreviewCoreAsync(context, linkId, snapshotId, Math.Max(0, offset), Math.Clamp(limit, 1, 100), cancellationToken);

    private async Task<PlaylistPreview> ReadPreviewCoreAsync(ProtocolExecutionContext context, Guid linkId, Guid snapshotId, int offset, int? limit, CancellationToken cancellationToken)
    {
        var actor = context.RequireActor();
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var link = await db.PlaylistLinks.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == linkId,
            cancellationToken) ?? throw new KeyNotFoundException("Playlist link not found.");
        PersistenceGuard.RequireOwner(actor, link.OwnerUserId);
        var snapshot = await db.PlaylistSourceSnapshots.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == snapshotId &&
                    item.OwnerUserId == link.OwnerUserId &&
                    item.ProviderAccountId == link.ProviderAccountId &&
                    item.PlaylistLinkId == link.Id,
            cancellationToken) ?? throw new KeyNotFoundException("Playlist snapshot not found.");
        var entries = await db.PlaylistSourceEntries.AsNoTracking()
            .Where(item => item.PlaylistSourceSnapshotId == snapshot.Id)
            .OrderBy(item => item.SourcePosition).Skip(offset).Take(limit ?? int.MaxValue)
            .ToListAsync(cancellationToken);
        var externalSnapshotIds = entries.Select(item => item.ExternalMetadataSnapshotId).Distinct().ToArray();
        var resolution = await _trackMatches.GetResolutionDataAsync(
            new TrackMatchActor(
                actor.EffectiveUserId ?? link.OwnerUserId,
                actor.Kind == ProviderActorKind.Administrator),
            link.OwnerUserId,
            externalSnapshotIds,
            cancellationToken);

        var targetProtocols = TargetProtocols(link.TargetProtocol);
        var snapshots = resolution.Snapshots
            .Where(item => item.OwnerUserId == link.OwnerUserId &&
                           item.ProviderAccountId == link.ProviderAccountId &&
                           item.ProviderId == link.SourceProviderId &&
                           item.ResourceKind == "track" &&
                           item.BackendInstanceId == link.TargetBackendInstanceId &&
                           targetProtocols.Contains(item.Protocol))
            .ToDictionary(item => item.Id);
        var sourceIdentities = resolution.ProviderIdentities.ToDictionary(item => item.Id);
        var sourceIdentityLookup = resolution.ProviderIdentities
            .Where(item => item.ResourceKind == ProviderResourceKind.Track)
            .ToLookup(item => (item.ProviderId.ToLowerInvariant(), item.ExternalIdHash));
        var linkedSourceIdentityByExternalId = snapshots.Values.ToDictionary(
            external => external.Id,
            external =>
                external.ProviderTrackIdentityId is { } identityId &&
                sourceIdentities.TryGetValue(identityId, out var identity) &&
                MatchesSourceIdentity(external, identity)
                    ? identity
                    : null);
        var sourceIdentityByExternalId = snapshots.Values.ToDictionary(
            external => external.Id,
            external => linkedSourceIdentityByExternalId[external.Id] ??
                sourceIdentityLookup[(external.ProviderId.ToLowerInvariant(), external.ExternalIdHash)]
                    .FirstOrDefault(identity => MatchesSourceIdentity(external, identity)));
        var identitiesByCanonical = resolution.ProviderIdentities
            .Where(item => item.ResourceKind == ProviderResourceKind.Track)
            .GroupBy(item => item.CanonicalRecordingId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var viewerUserId = actor.EffectiveUserId ?? link.OwnerUserId;
        var providerPolicy = _providerPolicies == null ? context.Policy :
            await _providerPolicies.ResolveForUserAsync(viewerUserId, cancellationToken);
        var manualOverrides = ManualTrackOverrides.Index(
            snapshots.Values, resolution.ActiveOverrides, viewerUserId);
        var latestMatches = resolution.LatestDecisions.ToDictionary(item => item.ExternalSnapshotId);
        var access = await _libraryAccess.ResolveAsync(context, cancellationToken);
        var libraryTracks = await LibraryTrackAccess.Query(db, context, access)
            .Where(item => item.BackendInstanceId == link.TargetBackendInstanceId &&
                           targetProtocols.Contains(item.Protocol))
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        var libraryRoutes = new TrackRouteLibrary(libraryTracks.Values);
        var providerPriority = _providerGateway == null
            ? new[] { link.SourceProviderId }
                .Concat(resolution.ProviderIdentities.Select(item => item.ProviderId))
                .Concat(manualOverrides.Values.Select(item => item.Effective?.TargetProviderId)
                    .OfType<string>())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : await _providerGateway.GetPlayableProviderOrderAsync(actor, cancellationToken);
        var source = new ImmutablePlaylistSourceSnapshot(
            snapshot.Id,
            link.Id,
            snapshot.ProviderRevision,
            snapshot.Name,
            entries.Select(entry =>
            {
                var external = snapshots.GetValueOrDefault(entry.ExternalMetadataSnapshotId);
                var identity = external == null
                    ? null
                    : linkedSourceIdentityByExternalId.GetValueOrDefault(external.Id);
                return new ImmutablePlaylistSourceEntry(
                    entry.Id,
                    entry.SourcePosition,
                    entry.ExternalMetadataSnapshotId,
                    external?.ExternalIdHash ?? entry.SourceEntryIdHash,
                    external == null ? null : new PlaylistSourceIdentity(
                        external.ProviderId,
                        external.ProviderAccountId,
                        external.ExternalIdHash,
                        external.ProviderRevision,
                        external.SnapshotVersion,
                        identity?.ExternalId),
                    external == null ? null : ReadSourceMetadata(external.PayloadJson));
            }),
            snapshot.Description,
            snapshot.ArtworkReferenceKey);
        var sourceEntriesById = source.Entries.ToDictionary(item => item.SourceEntryId);
        var decisions = new List<PersistedPlaylistMatchDecision>(entries.Count);
        foreach (var entry in entries)
        {
            snapshots.TryGetValue(entry.ExternalMetadataSnapshotId, out var external);
            var manual = manualOverrides.GetValueOrDefault(entry.ExternalMetadataSnapshotId)?.Effective;
            latestMatches.TryGetValue(entry.ExternalMetadataSnapshotId, out var match);
            if (external == null)
            {
                decisions.Add(new(entry.Id, entry.ExternalMetadataSnapshotId,
                    TrackMatchReviewState.Unresolved, null, null, null, 0, 1, 0, [], []));
                continue;
            }

            var sourceIdentity = sourceIdentityByExternalId.GetValueOrDefault(external.Id);
            var canonicalId = match?.CanonicalRecordingId ?? sourceIdentity?.CanonicalRecordingId;
            var routeIdentities = canonicalId.HasValue &&
                                  identitiesByCanonical.TryGetValue(canonicalId.Value, out var canonicalIdentities)
                ? canonicalIdentities
                : [];
            var projection = TrackRouteProjector.Project(external, match, manual, sourceIdentity,
                libraryRoutes, routeIdentities, providerPriority, providerPolicy);
            var classification = projection.Classification;
            var library = projection.LibraryTrack;
            var route = classification.RouteKind switch
            {
                TrackRouteKind.Local => new PlaylistResolvedRoute(
                    TrackRouteKind.Local,
                    classification.LibraryTrackId ?? match?.LibraryTrackId,
                    library?.BackendItemId,
                    library?.BackendInstanceId,
                    library?.Protocol,
                    library?.BackendLibraryId,
                    CanonicalRecordingId: canonicalId),
                TrackRouteKind.External when classification.PrimaryProviderRoute is { } selected => new PlaylistResolvedRoute(
                    TrackRouteKind.External,
                    ProviderId: selected.ProviderId,
                    ExternalId: selected.ExternalId,
                    CanonicalRecordingId: canonicalId),
                _ => new PlaylistResolvedRoute(TrackRouteKind.Unresolved, CanonicalRecordingId: canonicalId)
            };
            decisions.Add(new(
                entry.Id,
                external.Id,
                ToPlannerState(classification.ReviewState),
                classification.LibraryTrackId,
                library?.BackendItemId,
                library?.BackendInstanceId,
                // Verified routes can establish acceptance without a scored match.
                classification.State == TrackMatchState.Unresolved &&
                classification.ReviewState == TrackMatchState.Accepted
                    ? 1
                    : match?.Confidence ?? 0,
                match?.Threshold ?? 1,
                match?.DecisionVersion ?? 0,
                ReadStringArray(match?.ReasonsJson),
                ReadStringArray(match?.WarningsJson),
                Route: route));
        }

        var plan = _planner.Plan(
            PlaylistPlanMode.Virtual,
            source,
            decisions,
            new PlaylistPlanningTarget(link.TargetProtocol, link.TargetBackendInstanceId, link.TargetPlaylistId),
            new PlaylistPlanningRules(link.RuleVersion, 1, link.PreserveManualEntries, link.MirrorStaleEntries,
                syncName: PlaylistDestinationChange.TakesName(link), syncDescription: PlaylistDestinationChange.TakesDescription(link), syncArtwork: link.SyncArtwork));
        var decisionsByEntry = decisions.ToDictionary(item => item.SourceEntryId);
        var result = plan.Entries.Select(item =>
        {
            decisionsByEntry.TryGetValue(item.SourceEntryId, out var decision);
            var sourceEntry = sourceEntriesById[item.SourceEntryId];
            manualOverrides.TryGetValue(sourceEntry.ExternalSnapshotId, out var manual);
            return new PersistedPlaylistPreviewEntry(
                item.SourcePosition,
                sourceEntry.ExternalSnapshotId,
                // The plan holds back an accepted match when another recording in the playlist already has its file.
                item.Status == PlaylistPreviewEntryStatus.Suggested ? TrackMatchState.Suggested
                    : ToTrackMatchState(decision?.State ?? TrackMatchReviewState.Unresolved),
                item.LibraryTrackId,
                manual?.Effective?.Decision,
                item.SourceEntryId,
                item.SourceTrackReference,
                item.SourceIdentity,
                item.SourceMetadata,
                item.ResolvedRoute,
                item.TargetEligible,
                item.OutcomeCode,
                item.TargetPosition,
                item.Status,
                item.DuplicateOfSourceEntryId);
        }).ToArray();
        return new PlaylistPreview(link.Id, snapshot.Id, snapshot.Name, snapshot.Description, snapshot.ArtworkReferenceKey, result)
        {
            SourceRevision = snapshot.ProviderRevision,
            TargetProtocol = link.TargetProtocol,
            TargetBackendInstanceId = link.TargetBackendInstanceId
        };
    }

    private static string[] TargetProtocols(string protocol) => protocol.Trim().ToLowerInvariant() switch
    {
        "jellyfin" => ["jellyfin"],
        "subsonic" or "opensubsonic" or "navidrome" => ["subsonic", "opensubsonic", "navidrome"],
        _ => [protocol.Trim().ToLowerInvariant()]
    };

    private static bool MatchesSourceIdentity(
        ExternalMetadataSnapshotRecord external,
        ProviderTrackIdentityRecord identity) =>
        identity.ResourceKind == ProviderResourceKind.Track &&
        identity.ProviderId.Equals(external.ProviderId, StringComparison.OrdinalIgnoreCase) &&
        identity.ExternalIdHash.Equals(external.ExternalIdHash, StringComparison.Ordinal) &&
        (identity.ProviderAccountId == null || identity.ProviderAccountId == external.ProviderAccountId);

    private static TrackMatchReviewState ToPlannerState(TrackMatchState state) => state switch
    {
        TrackMatchState.Suggested => TrackMatchReviewState.Suggested,
        TrackMatchState.Accepted => TrackMatchReviewState.Accepted,
        TrackMatchState.Rejected => TrackMatchReviewState.Rejected,
        TrackMatchState.Pinned => TrackMatchReviewState.Pinned,
        TrackMatchState.Ambiguous => TrackMatchReviewState.Ambiguous,
        _ => TrackMatchReviewState.Unresolved
    };

    private static TrackMatchState ToTrackMatchState(TrackMatchReviewState state) => state switch
    {
        TrackMatchReviewState.Suggested => TrackMatchState.Suggested,
        TrackMatchReviewState.Accepted => TrackMatchState.Accepted,
        TrackMatchReviewState.Rejected => TrackMatchState.Rejected,
        TrackMatchReviewState.Pinned => TrackMatchState.Pinned,
        TrackMatchReviewState.Ambiguous => TrackMatchState.Ambiguous,
        _ => TrackMatchState.Unresolved
    };

    private static string[] ReadStringArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<string[]>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static PlaylistSourceMetadata ReadSourceMetadata(string payload)
    {
        try
        {
            return JsonSerializer.Deserialize<PlaylistSourceMetadata>(payload, PreviewJson) ?? new();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    public async Task<PlaylistSyncRunRecord> RecordRunAsync(ProtocolExecutionContext context, Guid linkId, PlaylistRunInput input, IReadOnlyList<PlaylistRunEntryInput> results, CancellationToken cancellationToken = default)
    {
        var actor = context.RequireActor(); PersistenceGuard.Required(input.IdempotencyKey, nameof(input.IdempotencyKey)); PersistenceGuard.Required(input.RuleVersion, nameof(input.RuleVersion)); if (input.Generation <= 0) throw new ArgumentException("Run generation must be positive.", nameof(input));
        await using var db = await _factory.CreateDbContextAsync(cancellationToken); var link = await db.PlaylistLinks.SingleOrDefaultAsync(item => item.Id == linkId, cancellationToken) ?? throw new KeyNotFoundException("Playlist link not found."); PersistenceGuard.RequireOwner(actor, link.OwnerUserId); if (!await db.PlaylistSourceSnapshots.AnyAsync(item => item.Id == input.SnapshotId && item.OwnerUserId == link.OwnerUserId && item.PlaylistLinkId == link.Id, cancellationToken)) throw new UnauthorizedAccessException("The run snapshot is outside the playlist link.");
        var existing = await db.PlaylistSyncRuns.AsNoTracking().SingleOrDefaultAsync(item => item.PlaylistLinkId == link.Id && item.IdempotencyKey == input.IdempotencyKey, cancellationToken); if (existing != null) { if (existing.PlaylistSourceSnapshotId != input.SnapshotId || existing.Generation != input.Generation || existing.RuleVersion != input.RuleVersion.Trim() || existing.MaterializationMode != input.MaterializationMode) throw new InvalidOperationException("The sync-run idempotency key already belongs to different inputs."); return existing; }
        foreach (var result in results) PersistenceGuard.ValidateSafeJson(result.DetailsJson, nameof(results));
        if (results.Select(result => result.SourcePosition).Distinct().Count() != results.Count) throw new ArgumentException("A run may record only one result per source position.", nameof(results));
        var sourceEntryIds = results.Select(result => result.SourceEntryId).Distinct().ToArray();
        var sourceEntries = await db.PlaylistSourceEntries.AsNoTracking().Where(item => sourceEntryIds.Contains(item.Id) && item.PlaylistSourceSnapshotId == input.SnapshotId).ToDictionaryAsync(item => item.Id, cancellationToken);
        if (sourceEntries.Count != sourceEntryIds.Length || results.Any(result => sourceEntries[result.SourceEntryId].SourcePosition != result.SourcePosition)) throw new UnauthorizedAccessException("A run result is outside the immutable source snapshot order.");
        var libraryIds = results.Where(result => result.LibraryTrackId.HasValue).Select(result => result.LibraryTrackId!.Value).Distinct().ToArray();
        var access = await _libraryAccess.ResolveAsync(context, cancellationToken);
        if (await LibraryTrackAccess.Query(db, context, access).CountAsync(item =>
                libraryIds.Contains(item.Id) && item.BackendInstanceId == link.TargetBackendInstanceId, cancellationToken) != libraryIds.Length)
            throw new UnauthorizedAccessException("A run result selected a library track unavailable to this viewer.");
        var run = new PlaylistSyncRunRecord { Id = Guid.CreateVersion7(), OwnerUserId = link.OwnerUserId, PlaylistLinkId = link.Id, PlaylistSourceSnapshotId = input.SnapshotId, ScheduleId = input.ScheduleId, JobId = input.JobId, Generation = input.Generation, IdempotencyKey = input.IdempotencyKey.Trim(), RuleVersion = input.RuleVersion.Trim(), MaterializationMode = input.MaterializationMode, State = input.State, TargetRevisionBefore = input.TargetRevisionBefore, StartedAt = _clock.UtcNow, CompletedAt = input.State is PlaylistSyncState.Pending or PlaylistSyncState.Running ? null : _clock.UtcNow };
        db.PlaylistSyncRuns.Add(run); await db.SaveChangesAsync(cancellationToken); db.PlaylistSyncEntryResults.AddRange(results.Select(result => new PlaylistSyncEntryResultRecord { Id = Guid.CreateVersion7(), PlaylistSyncRunId = run.Id, PlaylistSourceEntryId = result.SourceEntryId, TrackMatchId = result.TrackMatchId, LibraryTrackId = result.LibraryTrackId, SourcePosition = result.SourcePosition, TargetPosition = result.TargetPosition, Outcome = result.Outcome, OutcomeCode = result.OutcomeCode, DetailsJson = result.DetailsJson })); await db.SaveChangesAsync(cancellationToken); return run;
    }
}

internal static class PersistenceGuard
{
    // A property name is refused by the meaning of its words, not by any substring, so a harmless name such as
    // audioQuality, hasAudio, nextPageToken or tokenCount is kept while a secret or a media payload is still refused.
    // The name is split into lowercase words at camelCase, snake_case, kebab-case and dot boundaries, then:
    //  - a name that holds one of these anywhere, even run together ("authpassword"), is always refused: they have no
    //    harmless use in a stored match or playlist payload;
    //  - a word that contains "token" is refused (access, refresh, auth, api, bearer, session, id and plain tokens),
    //    except a pagination cursor (pageToken, nextPageToken, continuationToken, cursorToken, syncToken) or a count
    //    of tokens (tokenCount), which carry no credential;
    //  - "audio" or "media" is refused when it names the payload itself: a bare "audio", rawAudio/rawMedia, or either
    //    followed by bytes, data, base64, blob, payload, buffer or content. A word that describes audio (audioQuality,
    //    hasAudio) is kept, and so is a bare "Media", which stored track media facts use for codec and container.
    // String values are checked separately, whatever their name: data: media URIs, signed URLs and long base64 runs.
    private static readonly string[] ForbiddenFragments =
    [
        "password", "passwd", "passphrase", "secret", "cookie", "credential", "authorization", "bearer", "base64",
        "mediabytes", "audiobytes", "audiodata", "apikey", "privatekey", "signingkey"
    ];
    private static readonly HashSet<string> TokenCursorPrefixes = ["page", "next", "prev", "previous", "continuation", "cursor", "sync"];
    private static readonly HashSet<string> TokenCountSuffixes = ["count", "counts"];
    private static readonly HashSet<string> AllowedTokenWords = ["pagetoken", "nextpagetoken", "nexttoken", "prevtoken", "continuationtoken", "cursortoken", "synctoken", "tokencount"];
    private static readonly HashSet<string> PayloadSuffixes = ["bytes", "data", "base64", "blob", "payload", "buffer", "content"];
    private static readonly HashSet<string> MediaWords = ["audio", "media"];
    private static readonly string[] SignedUrlMarkers = ["X-Amz-Signature=", "X-Goog-Signature=", "Key-Pair-Id="];

    // Every stored payload carries the same few hundred names, so each is judged once. Names made of letters only are
    // remembered: a payload can be keyed by ids, and those would fill the memory with names that never come back.
    private const int MaximumJudgedNames = 4096;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> JudgedNames = new(StringComparer.Ordinal);

    internal static bool IsForbiddenName(string name)
    {
        if (JudgedNames.TryGetValue(name, out var judged)) return judged;
        judged = JudgeName(name);
        if (name.Length <= 64 && name.All(char.IsAsciiLetter) && JudgedNames.Count < MaximumJudgedNames) JudgedNames[name] = judged;
        return judged;
    }

    private static bool JudgeName(string name)
    {
        var words = NameWords(name);
        var joined = string.Concat(words);
        if (ForbiddenFragments.Any(fragment => joined.Contains(fragment, StringComparison.Ordinal))) return true;
        for (var index = 0; index < words.Count; index++)
        {
            var word = words[index];
            var previous = index > 0 ? words[index - 1] : null;
            var next = index + 1 < words.Count ? words[index + 1] : null;
            if (word.Contains("token", StringComparison.Ordinal))
            {
                var cursor = word is "token" or "tokens" &&
                    ((previous != null && TokenCursorPrefixes.Contains(previous)) || (next != null && TokenCountSuffixes.Contains(next)));
                if (!cursor && !AllowedTokenWords.Contains(word)) return true;
            }
            if (MediaWords.Contains(word) && ((words.Count == 1 && word == "audio") || previous == "raw" ||
                (next != null && PayloadSuffixes.Contains(next)))) return true;
        }
        return false;
    }

    private static List<string> NameWords(string name)
    {
        var words = new List<string>();
        var current = new System.Text.StringBuilder();
        for (var index = 0; index < name.Length; index++)
        {
            var character = name[index];
            if (!char.IsLetterOrDigit(character))
            {
                Flush();
                continue;
            }
            // A new word starts at a lower-to-upper change (pageToken) and at the last capital of an acronym
            // that is followed by lowercase (APIToken is api + token).
            if (char.IsUpper(character) && current.Length > 0 &&
                (char.IsLower(name[index - 1]) || char.IsDigit(name[index - 1]) ||
                 index + 1 < name.Length && char.IsLower(name[index + 1]) && char.IsUpper(name[index - 1])))
                Flush();
            current.Append(char.ToLowerInvariant(character));
        }
        Flush();
        return words;

        void Flush()
        {
            if (current.Length > 0) words.Add(current.ToString());
            current.Clear();
        }
    }

    public static bool IsPublicPlaylistSource(IProviderRegistry? registry, string providerId) =>
        registry != null && registry.TryGet(providerId, out var descriptor) && descriptor!.Capabilities.Any(item => item.Capability == ProviderCapabilityKind.Playlist &&
            item.SupportsPublicRead && item.SupportState == ProviderCapabilitySupportState.Supported) &&
        registry.TryGetCapability<IProviderPlaylistCapability>(providerId, ProviderCapabilityKind.Playlist, out _);

    public static void RequirePublicPlaylistSource(IProviderRegistry? registry, string providerId)
    {
        if (!IsPublicPlaylistSource(registry, providerId))
            throw new UnauthorizedAccessException("The source provider does not support public playlist reads.");
    }

    public static (AllstarrPrincipal Principal, ProviderActorContext Actor) Require(ProtocolExecutionContext context) { var actor = context.RequireActor(); var principal = context.Principal ?? throw new UnauthorizedAccessException("A linked actor is required."); if (!actor.EffectiveUserId.HasValue) throw new UnauthorizedAccessException("A user owner is required."); return (principal, actor); }
    public static void RequireOwner(ProviderActorContext actor, Guid owner) { if (actor.Kind != ProviderActorKind.Administrator && actor.EffectiveUserId != owner) throw new UnauthorizedAccessException("The record belongs to another user."); }
    public static string Required(string value, string name) { if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("A value is required.", name); return value.Trim(); }
    public static void ValidateStableReference(string? value, string name) { if (value?.Contains("://", StringComparison.Ordinal) == true) throw new ArgumentException("Only stable provider/backend reference keys may be persisted.", name); }
    public static void ValidateSafeJson(string json, string name)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 1_048_576) throw new ArgumentException("A bounded JSON payload is required.", name);
        using var document = JsonDocument.Parse(json); Walk(document.RootElement, name);
    }
    private static void Walk(JsonElement value, string name)
    {
        if (value.ValueKind == JsonValueKind.Object) foreach (var property in value.EnumerateObject()) { if (IsForbiddenName(property.Name)) throw new ArgumentException("Credentials and media payloads may not be persisted.", name); Walk(property.Value, name); }
        else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) Walk(item, name);
        else if (value.ValueKind == JsonValueKind.String) { var text = value.GetString(); if (text?.StartsWith("data:audio", StringComparison.OrdinalIgnoreCase) == true || SignedUrlMarkers.Any(marker => text?.Contains(marker, StringComparison.OrdinalIgnoreCase) == true) || IsEncodedBlob(text)) throw new ArgumentException("Signed URLs and media payloads may not be persisted.", name); }
    }

    // A long unbroken run of base64 characters is an encoded file whatever its property is called.
    private static bool IsEncodedBlob(string? text) =>
        text is { Length: >= 4096 } && text.All(character => char.IsAsciiLetterOrDigit(character) || character is '+' or '/' or '=' or '-' or '_');
}
