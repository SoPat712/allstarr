using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.Storage;
using allstarr.Providers.Spotify;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

public sealed partial class TrackMatchCommandService
{
    public async Task<TrackMatchCommandResult> ResolveSnapshotAsync(
        TrackMatchActor actor,
        Guid externalSnapshotId,
        ResolveTrackMatchCommand command,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        var targetType = command.TargetType?.Trim().ToLowerInvariant() ?? string.Empty;
        if (targetType is not ("local" or "provider" or "reject"))
            return TrackMatchCommandResult.Fail(TrackMatchCommandFailure.Invalid, "TargetType must be local, provider, or reject");
        if (command.AuthorityScope is not ("personal" or "household"))
            return TrackMatchCommandResult.Fail(TrackMatchCommandFailure.Invalid, "AuthorityScope must be personal or household");
        if (command.AuthorityScope == "household" && !actor.IsAdministrator)
            return TrackMatchCommandResult.Fail(TrackMatchCommandFailure.Forbidden, "Household choices require administrator permissions");

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        if (!await db.Users.AnyAsync(user => user.Id == actor.UserId && user.Enabled, cancellationToken))
            return TrackMatchCommandResult.Fail(TrackMatchCommandFailure.Forbidden, "The user is unavailable");
        var snapshot = await db.ExternalMetadataSnapshots.SingleOrDefaultAsync(
            item => item.Id == externalSnapshotId, cancellationToken);
        if (snapshot == null)
            return TrackMatchCommandResult.Fail(TrackMatchCommandFailure.NotFound, "This song isn't in the list any more. Reload the page.");
        if (!actor.IsAdministrator && snapshot.OwnerUserId != actor.UserId)
            return TrackMatchCommandResult.Fail(TrackMatchCommandFailure.Forbidden, "This song belongs to another listener's list.");

        if (snapshot.ResourceKind != "track" || snapshot.ProviderId == "allstarr")
            return TrackMatchCommandResult.Fail(TrackMatchCommandFailure.Invalid, "A track snapshot is required");

        var cleanOnly = effectivePolicies != null &&
            (await effectivePolicies.ResolveForUserAsync(actor.UserId, cancellationToken)).Preferences.ExplicitFilter == "CleanOnly";
        var cleanSource = ReadMetadata(snapshot.PayloadJson).IsExplicit == false;
        Guid? libraryTrackId = null;
        string? providerId = null, externalId = null;
        if (targetType == "local")
        {
            var localQuery = (await AccessibleTracksAsync(db, actor, cancellationToken))
                .Where(item => item.BackendInstanceId == snapshot.BackendInstanceId);
            if (!command.LibraryTrackId.HasValue)
                return TrackMatchCommandResult.Fail(TrackMatchCommandFailure.Invalid, "Choose a song from your library to match it with.");
            var localTrack = await localQuery.SingleOrDefaultAsync(item => item.Id == command.LibraryTrackId.Value, cancellationToken);
            if (localTrack == null)
                return TrackMatchCommandResult.Fail(TrackMatchCommandFailure.NotFound, "Local track was not found");
            if (cleanOnly || cleanSource)
            {
                var explicitness = await StoredLocalExplicitnessAsync(db, localTrack.Id, cancellationToken);
                if (cleanOnly && explicitness != false || cleanSource && explicitness == true)
                    return TrackMatchCommandResult.Fail(TrackMatchCommandFailure.Invalid, "That recording does not satisfy the listener's clean content choice");
            }
            libraryTrackId = localTrack.Id;
        }
        else if (targetType == "provider")
        {
            providerId = command.ExternalProvider?.Trim().ToLowerInvariant();
            externalId = command.ExternalId?.Trim();
            if (string.IsNullOrWhiteSpace(providerId) || providerId.Length > 100 ||
                string.IsNullOrWhiteSpace(externalId) || externalId.Length > 500)
                return TrackMatchCommandResult.Fail(TrackMatchCommandFailure.Invalid, "ExternalProvider and ExternalId are required for a provider match");
            if (effectivePolicies != null &&
                !(await effectivePolicies.ResolveForUserAsync(actor.UserId, cancellationToken)).IsEnabled(providerId))
                return TrackMatchCommandResult.Fail(TrackMatchCommandFailure.Invalid, "That source is disabled for this listener");
            var access = playableSearch == null ? null : await libraryAccess.ResolveUserAsync(actor.UserId, cancellationToken);
            if (!ExternalTrackPlaybackPolicy.CanUseForPlayback(providerId, externalId) ||
                playableSearch != null && (access?.Context?.Actor is not { } viewer ||
                    !await playableSearch.CanUseProviderAsync(viewer, providerId, cancellationToken)))
                return TrackMatchCommandResult.Fail(TrackMatchCommandFailure.Invalid, "That provider cannot supply playback audio");
            if (cleanOnly || cleanSource)
            {
                var explicitness = await StoredProviderExplicitnessAsync(db, snapshot, providerId, externalId, cancellationToken);
                if (cleanOnly && explicitness != false || cleanSource && explicitness == true)
                    return TrackMatchCommandResult.Fail(TrackMatchCommandFailure.Invalid, "That recording does not satisfy the listener's clean content choice");
            }
        }
        else
        {
            var latest = await db.TrackMatches.AsNoTracking()
                .Where(item => item.ExternalSnapshotId == snapshot.Id)
                .OrderByDescending(item => item.DecisionVersion).FirstOrDefaultAsync(cancellationToken);
            libraryTrackId = TrackMatchOverridePolicy.TopCandidateLibraryTrackId(latest?.CandidateResultsJson) ?? latest?.LibraryTrackId;
            if (command.ExpectedMatchRevision != null && libraryTrackId.HasValue &&
                !await (await AccessibleTracksAsync(db, actor, cancellationToken)).AnyAsync(item =>
                    item.Id == libraryTrackId && item.BackendInstanceId == snapshot.BackendInstanceId, cancellationToken))
                libraryTrackId = null;
        }

        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            if (command.ExpectedMatchRevision != null &&
                command.ExpectedMatchRevision != await TrackMatchRevision.ReadAsync(db, snapshot, actor.UserId, cancellationToken))
                return TrackMatchCommandResult.Fail(TrackMatchCommandFailure.Conflict, "The match changed; refresh and try again");
            var ownerId = command.AuthorityScope == "personal" ? (Guid?)actor.UserId : null;
            await ReplaceOverrideAsync(db, snapshot, ownerId,
                targetType == "reject" ? ManualOverrideDecision.Reject : ManualOverrideDecision.Pin,
                libraryTrackId, providerId, externalId,
                CleanReason(command.Reason, targetType == "reject" ? "Rejected during manual review" : "Selected during manual review"),
                command.ExpectedAuthority, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            if (events != null) await events.MatchAsync(snapshot.Id, ownerId);
        }
        catch (Exception exception) when (DbErrors.IsUniqueViolation(exception) || DbErrors.IsTransientConflict(exception))
        {
            return TrackMatchCommandResult.Fail(TrackMatchCommandFailure.Conflict, "The selected authority changed; refresh and try again");
        }
        return TrackMatchCommandResult.Success(snapshot.Id);
    }

    private static Task<bool?> StoredLocalExplicitnessAsync(
        AllstarrDbContext db, Guid libraryTrackId, CancellationToken cancellationToken) =>
        (from local in db.LibraryTracks.AsNoTracking()
         join recording in db.CanonicalRecordings.AsNoTracking() on local.CanonicalRecordingId equals (Guid?)recording.Id
         where local.Id == libraryTrackId
         select recording.IsExplicit).FirstOrDefaultAsync(cancellationToken);

    private static async Task<bool?> StoredProviderExplicitnessAsync(
        AllstarrDbContext db, ExternalMetadataSnapshotRecord source, string providerId, string externalId,
        CancellationToken cancellationToken)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(externalId))).ToLowerInvariant();
        var target = await db.ExternalMetadataSnapshots.AsNoTracking().Where(item =>
                item.OwnerUserId == source.OwnerUserId && item.Protocol == source.Protocol &&
                item.BackendInstanceId == source.BackendInstanceId && item.BackendPrincipalId == source.BackendPrincipalId &&
                item.ResourceKind == "track" && item.ProviderId == providerId && item.ExternalIdHash == hash)
            .Where(item => item.ProviderAccountId == null || db.ProviderAccounts.Any(account => account.Id == item.ProviderAccountId &&
                account.Enabled && (account.OwnerUserId == null || account.OwnerUserId == source.OwnerUserId)))
            .OrderByDescending(item => item.RetrievedAt).ThenByDescending(item => item.SnapshotVersion).Select(item => item.PayloadJson)
            .FirstOrDefaultAsync(cancellationToken);
        if (target != null) return ReadMetadata(target).IsExplicit;
        var latest = await db.TrackMatches.AsNoTracking().Where(item =>
                item.ExternalSnapshotId == source.Id && item.SourceSnapshotVersion == source.SnapshotVersion)
            .OrderByDescending(item => item.DecisionVersion).Select(item => item.CandidateResultsJson)
            .FirstOrDefaultAsync(cancellationToken);
        if (latest == null) return null;
        try
        {
            return StoredProviderExplicitness(StoredProviderEvidence(latest), providerId, externalId);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool? StoredProviderExplicitness(
        IEnumerable<JsonElement> candidates, string providerId, string externalId)
    {
        var matches = candidates.Where(candidate =>
            candidate.TryGetProperty("ProviderTrackIds", out var ids) && ids.ValueKind == JsonValueKind.Object &&
            ids.EnumerateObject().Any(item =>
                TrackMatchDecisionEngine.NormalizeProvider(item.Name) == TrackMatchDecisionEngine.NormalizeProvider(providerId) &&
                item.Value.ValueKind == JsonValueKind.String && item.Value.GetString() == externalId))
            .Select(TrackSnapshotMetadata.IsExplicit).ToArray();
        return matches.Any(item => item == true) ? true :
            matches.Length > 0 && matches.All(item => item == false) ? false : null;
    }
}
