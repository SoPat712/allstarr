using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Configuration;

public sealed partial class LegacyEnvMigrationService
{
    public async Task<LegacyEnvMigrationPreview> PreviewAsync(
        ReadOnlyMemory<byte> source,
        LegacyEnvMigrationActor actor,
        CancellationToken cancellationToken = default, bool serviceAccessOnly = false, string? sourceKind = null)
    {
        ValidateActor(actor);
        PurgeExpired();
        var document = LegacyEnvParser.Parse(source, tolerant: actor.Automatic);
        if (serviceAccessOnly) document = await KeepServiceKeyOnlyAsync(document, actor, cancellationToken);
        var media = _mediaInventory?.Preview(document, cancellationToken) ?? LegacyMediaPlan.Empty;
        if (media.Files.Count > 0)
            document = document with
            {
                SourceSha256 = Convert.ToHexStringLower(SHA256.HashData(
                Encoding.UTF8.GetBytes(document.SourceSha256 + JsonSerializer.Serialize(media.Files, JsonOptions))))
            };
        var scoped = actor.ActorUserId.HasValue || actor.Household;
        var saved = scoped ? await ReadSavedStateAsync(document, actor, cancellationToken) : SavedState.None;

        var conflicts = new List<string>();
        if (!scoped)
        {
            conflicts.Add("The administrator session is not linked to an Allstarr user.");
        }

        var accountPreviews = BuildProviderPreviews(document, saved.SharedProviders, conflicts).ToList();
        var identityPlan = BuildBackendIdentityPlan(
            document, actor, saved.Identities, _backendSelection.Type);
        document = document with
        {
            Playlists = actor.Household
                ? document.Playlists.Select(item => item with
                {
                    Action = HouseholdWaitAction,
                    Reason = HouseholdPlaylistReason
                }).ToArray()
                : PlanPlaylists(
                document.Playlists,
                identityPlan,
                saved.SharedProviders.Contains("spotify") || saved.OwnProviders.Contains("spotify") ||
                accountPreviews.Any(item =>
                    item.ProviderId == "spotify" && item.Action == "create_disabled_if_missing"),
                saved.PlaylistTargets)
        };
        var backend = await BuildBackendSnapshotAsync(actor.ActorUserId, actor.Household, cancellationToken);
        document = document with
        {
            Playlists = await CompletePlaylistPlanAsync(document, identityPlan, backend, cancellationToken)
        };
        var planner = new EntryPlanner(this, document, actor, saved, backend, conflicts);
        var previewItems = document.Entries.Select(planner.Plan).ToList();
        CheckBrowserAccess(document, saved, previewItems, conflicts);

        if (actor.Automatic) SkipWhatCannotBeRead(document, previewItems, accountPreviews);
        var rerun = await ReviewRerunAsync(document, previewItems, accountPreviews, backend, cancellationToken);
        var revision = await ComputeRevisionAsync(document.SourceSha256, actor.ActorUserId, actor.Household, cancellationToken);
        var rawToken = Base64Url(RandomNumberGenerator.GetBytes(32));
        var tokenHash = HashToken(rawToken);
        var expiresAt = _clock.UtcNow.Add(PreviewLifetime);
        var canApply = scoped &&
                       !previewItems.Any(item => item.Action is "conflict_missing_user" or "conflict_invalid_value") &&
                       !accountPreviews.Any(item => item.Action is "conflict_incomplete" or "conflict_invalid_value");
        var state = new PreviewState(
            document,
            actor.SessionId,
            actor.ActorUserId,
            actor.CorrelationId,
            revision,
            expiresAt,
            canApply,
            previewItems,
            accountPreviews,
            media,
            backend)
        {
            PreviouslyImported = rerun.PreviouslyImported,
            SourceKind = KnownSourceKind(sourceKind),
            Household = actor.Household,
            Automatic = actor.Automatic
        };
        StorePreview(tokenHash, state);

        return new(
            rawToken,
            document.SourceSha256,
            LegacyEnvParser.ParserVersion,
            revision,
            expiresAt,
            canApply,
            previewItems.Count(item => item.Action == "import_if_absent"),
            accountPreviews.Count(item => item.Action == "create_disabled_if_missing") +
            previewItems.Where(item => item.Action == "import_for_current_user")
                .Select(item => item.ProviderId).Where(item => item != null)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            previewItems.Count(item => item.Action is "retain_in_deployment" or "per_user_manual" or
                "manual_review" or "deprecated_manual_review" or "requires_target_selection" or "choose_source" or "setup_apple" or
                HouseholdWaitAction),
            previewItems,
            accountPreviews,
            document.Playlists,
            conflicts,
            DuplicateAssignmentWarnings(document))
        {
            Backend = BackendPreview(backend, document),
            Media = LegacyMediaPreview.From(media),
            BackendIdentityCount = 0,
            PlaylistLinkCount = document.Playlists.Count(item => item.Action == "import_playlist_link"),
            ScheduleCount = document.Playlists.Count(item =>
                item.Action is "import_playlist_link" or "attach_schedule"),
            PreviouslyImported = rerun.PreviouslyImported,
            NothingMissing = rerun.NothingMissing,
            Notices = PreviewNotices(document, rerun)
        };
    }

    private async Task<LegacyEnvDocument> KeepServiceKeyOnlyAsync(
        LegacyEnvDocument document,
        LegacyEnvMigrationActor actor,
        CancellationToken cancellationToken)
    {
        var key = document.Entries.FirstOrDefault(item => item.Key.Equals("JELLYFIN_API_KEY", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(item.Value));
        if (key == null) throw new LegacyEnvMigrationException("service_key_unavailable", "No legacy media-server key is available. Enter administrator credentials in Media-server access instead.");
        await using var accessDb = await _factory.CreateDbContextAsync(cancellationToken);
        var accessRevisions = await accessDb.RuntimeSettings.AsNoTracking()
            .Where(item => item.OwnerUserId == null && (item.Key.StartsWith("Backend:") || item.Key == "Identity:BackendInstanceId"))
            .OrderBy(item => item.Key).Select(item => new { item.Id, item.Revision }).ToArrayAsync(cancellationToken);
        var importCount = await accessDb.LegacyEnvImports.CountAsync(cancellationToken);
        return document with
        {
            Entries = [key],
            Playlists = [],
            SourceSha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("service-access:" + key.Value + ":" + actor.ActorUserId + ":" +
                JsonSerializer.Serialize(accessRevisions) + ":" + importCount)))
        };
    }

    // What Allstarr already has saved: the import keeps it and only adds what is missing.
    private sealed record SavedState(
        IReadOnlyDictionary<string, EffectiveRuntimeSetting> Settings,
        IReadOnlySet<string> SharedProviders,
        IReadOnlySet<string> OwnProviders,
        IReadOnlyList<UserRecord> Identities,
        IReadOnlyDictionary<string, bool> PlaylistTargets)
    {
        public static readonly SavedState None = new(
            new Dictionary<string, EffectiveRuntimeSetting>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            [],
            new Dictionary<string, bool>(StringComparer.Ordinal));
    }

    private async Task<SavedState> ReadSavedStateAsync(
        LegacyEnvDocument document,
        LegacyEnvMigrationActor actor,
        CancellationToken cancellationToken)
    {
        var durableEntries = document.Entries
            .Where(item => item.Disposition == LegacyEnvDisposition.DurableSetting && item.Value.Length > 0)
            .ToArray();
        var settings = await _settings.GetManyAsync(
            durableEntries.Select(item => item.DurableKey!).Concat(["Cors:AllowedOrigins", "Cors:AllowCredentials"]),
            cancellationToken);
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var sharedProviders = (await db.ProviderAccounts.AsNoTracking()
                .Where(item => item.OwnerUserId == null)
                .Select(item => item.ProviderId)
                .ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!actor.ActorUserId.HasValue)
            return SavedState.None with { Settings = settings, SharedProviders = sharedProviders };

        var ownProviders = (await db.ProviderAccounts.AsNoTracking()
                .Where(item => item.OwnerUserId != null &&
                               item.OwnerUserId == actor.ActorUserId.Value)
                .Select(item => item.ProviderId)
                .ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var identities = await db.Users.AsNoTracking()
            .Where(item => item.Id == actor.ActorUserId.Value && item.Enabled)
            .ToListAsync(cancellationToken);
        var playlistTargets = (await db.PlaylistLinks.AsNoTracking()
                .Where(item => item.OwnerUserId == actor.ActorUserId.Value &&
                               item.SourceProviderId == "spotify")
                .Select(item => new
                {
                    item.SourcePlaylistIdHash,
                    item.TargetProtocol,
                    item.TargetBackendInstanceId,
                    item.ScheduleId
                })
                .ToListAsync(cancellationToken))
            .GroupBy(
                item => PlaylistTargetKey(
                    item.SourcePlaylistIdHash,
                    item.TargetProtocol,
                    item.TargetBackendInstanceId),
                StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Any(item => item.ScheduleId.HasValue),
                StringComparer.Ordinal);
        return new(settings, sharedProviders, ownProviders, identities, playlistTargets);
    }

    private void CheckBrowserAccess(
        LegacyEnvDocument document,
        SavedState saved,
        List<LegacyEnvPreviewItem> previewItems,
        List<string> conflicts)
    {
        string EffectiveCors(string key) => saved.Settings.TryGetValue(key, out var setting) && setting.Origin == RuntimeSettingOrigin.Durable
            ? setting.NormalizedValue : document.Entries.LastOrDefault(item => item.DurableKey == key && item.Value.Length > 0)?.Value
                ?? _configuration?[key] ?? RuntimeSettingCatalog.Require(key).DefaultValue ?? "";
        try { OperatorSettingPolicy.ValidateCors(EffectiveCors("Cors:AllowedOrigins"), EffectiveCors("Cors:AllowCredentials")); }
        catch (ArgumentException error)
        {
            for (var index = 0; index < previewItems.Count; index++)
                if (previewItems[index].DurableKey is "Cors:AllowedOrigins" or "Cors:AllowCredentials")
                    previewItems[index] = previewItems[index] with { Action = "conflict_invalid_value", Reason = error.Message };
            conflicts.Add(error.Message);
        }
    }

    // Decides what the import does with each line of the old settings, and collects what blocks it.
    private sealed class EntryPlanner(
        LegacyEnvMigrationService service,
        LegacyEnvDocument document,
        LegacyEnvMigrationActor actor,
        SavedState saved,
        BackendSnapshot? backend,
        List<string> conflicts)
    {
        public LegacyEnvPreviewItem Plan(LegacyEnvEntry entry)
        {
            var (action, reason) = CompareWithActiveServer(entry);
            long? existingRevision = null;
            if (entry.Disposition == LegacyEnvDisposition.PlaylistHandoff)
                (action, reason) = PlanPlaylistEntry();
            if (entry.Disposition == LegacyEnvDisposition.DurableSetting)
                (action, reason, existingRevision) = PlanSetting(entry, action, reason);
            else if (entry.Disposition == LegacyEnvDisposition.PerUserManual &&
                     PersonalProviderId(entry.Key) is { } personalProviderId)
                (action, reason) = PlanPersonalAccount(entry, personalProviderId);
            else if (action == "conflict_invalid_value")
                conflicts.Add($"{entry.Key} has an invalid value and must be corrected before apply.");

            if (backend != null && action != "conflict_invalid_value" &&
                (entry.Key.Equals("BACKEND_TYPE", StringComparison.OrdinalIgnoreCase) ||
                 entry.Key.Equals("Backend__Type", StringComparison.OrdinalIgnoreCase) ||
                 entry.Key.Equals(backend.Type.ToUpperInvariant() + "_URL", StringComparison.OrdinalIgnoreCase)))
            {
                action = backend.SavesConnection ? "save_verified_connection" : "keep_verified_connection";
                reason = "The active verified connection is saved once. This input never switches the selected media server.";
            }
            if (backend != null && entry.Key.Equals("JELLYFIN_API_KEY", StringComparison.OrdinalIgnoreCase))
            {
                action = backend.ExistingServiceAccess ? "keep_existing_service_access" : "verify_backend_access";
                reason = "Verify administrator access before encryption. Existing encrypted access is preserved.";
            }
            return new(
                entry.Key,
                entry.LineNumber,
                ToWireName(entry.Disposition),
                action,
                reason,
                entry.Sensitive,
                entry.Sensitive ? null : entry.Value,
                entry.DurableKey,
                entry.ProviderId ?? PersonalProviderId(entry.Key),
                existingRevision,
                DuplicateScrobbleWarning(entry));
        }

        private (string Action, string Reason) CompareWithActiveServer(LegacyEnvEntry entry)
        {
            var action = entry.Action;
            var reason = entry.Reason;
            if ((entry.Key.Equals("BACKEND_TYPE", StringComparison.OrdinalIgnoreCase) ||
                 entry.Key.Equals("Backend__Type", StringComparison.OrdinalIgnoreCase)) &&
                !entry.Value.Equals(service._backendSelection.EffectiveValue, StringComparison.OrdinalIgnoreCase))
            {
                action = "conflict_invalid_value";
                reason = "The imported backend differs from the active media server. Select the matching deployment before importing.";
                conflicts.Add(reason);
            }
            if (entry.Key.Equals($"{service._backendSelection.EffectiveValue.ToUpperInvariant()}_URL", StringComparison.OrdinalIgnoreCase) &&
                service._configuration?[$"{service._backendSelection.EffectiveValue}:Url"] is { Length: > 0 } activeUrl &&
                !entry.Value.TrimEnd('/').Equals(activeUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            {
                action = "conflict_invalid_value";
                reason = "The imported media server address differs from the active connection. Use the matching deployment before importing.";
                conflicts.Add(reason);
            }
            return (action, reason);
        }

        private (string Action, string Reason) PlanPlaylistEntry()
        {
            var action = document.Playlists.All(item =>
                item.Action is "import_playlist_link" or "attach_schedule" or "conflict_existing")
                ? "import_playlist_links"
                : "requires_target_selection";
            var reason = action == "import_playlist_links"
                ? "Each playlist is linked with its schedule."
                : "At least one playlist could not be linked yet. Each one is listed with what it needs.";
            return (action, reason);
        }

        private (string Action, string Reason, long? ExistingRevision) PlanSetting(LegacyEnvEntry entry, string action, string reason)
        {
            long? existingRevision = null;
            if (entry.Key == "MUSIC_SERVICE" && document.Entries.Any(other => other.Key != entry.Key &&
                    other.DurableKey == entry.DurableKey && other.Value.Length > 0))
            {
                action = "skip_explicit_order";
                reason = "The explicit streaming order takes precedence over the old single-source setting.";
            }
            else if (entry.Value.Length == 0)
            {
                action = "ignore_empty";
                reason = entry.ExamplePlaceholder ? LegacyEnvParser.PlaceholderReason : "Empty values are not imported.";
            }
            else if (!actor.ActorUserId.HasValue && !actor.Household)
            {
                action = "conflict_missing_user";
            }
            else if (!IsValidRuntimeValue(entry.DurableKey!, entry.Value, out var validationError))
            {
                action = "conflict_invalid_value";
                reason = validationError;
                conflicts.Add($"{entry.Key} has an invalid value and must be corrected before apply.");
            }
            else if (saved.Settings.TryGetValue(entry.DurableKey!, out var current) &&
                     current.Origin == RuntimeSettingOrigin.Durable)
            {
                // Already saved in Allstarr, and that value is kept: nothing for anyone to do.
                action = KeptExistingAction;
                reason = SavedSettingKept;
                existingRevision = current.Revision;
            }
            return (action, reason, existingRevision);
        }

        private (string Action, string Reason) PlanPersonalAccount(LegacyEnvEntry entry, string personalProviderId)
        {
            string action, reason;
            if (entry.Value.Length == 0)
            {
                action = "ignore_empty";
                reason = entry.ExamplePlaceholder
                    ? LegacyEnvParser.PlaceholderReason + " Personal credentials are imported only when set."
                    : "Empty personal credentials are not imported.";
            }
            else if (actor.Household)
            {
                action = HouseholdWaitAction;
                reason = HouseholdAccountReason;
            }
            else if (!actor.ActorUserId.HasValue)
            {
                action = "conflict_missing_user";
                reason = "The administrator session is not linked to an Allstarr user.";
                conflicts.Add($"{entry.Key} cannot be imported without a linked administrator user.");
            }
            else if (saved.OwnProviders.Contains(personalProviderId))
            {
                action = KeptExistingAction;
                reason = SavedAccountKept(personalProviderId);
            }
            else
            {
                action = "import_for_current_user";
                reason = $"Import into your encrypted user-owned {personalProviderId} account.";
            }
            return (action, reason);
        }
    }
}
