using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using allstarr.Core.Jobs;
using allstarr.Core.Playlists;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Configuration;

public sealed partial class LegacyEnvMigrationService
{
    public async Task<LegacyEnvMigrationApplyResult> ApplyAsync(
        string previewToken,
        string revision,
        bool confirmed,
        LegacyEnvMigrationActor actor,
        CancellationToken cancellationToken = default)
    {
        var state = RequirePreview(previewToken, revision, confirmed, actor);
        if (!state.Household)
        {
            await using var authorityDb = await _factory.CreateDbContextAsync(cancellationToken);
            if (!await authorityDb.Users.AsNoTracking().AnyAsync(user =>
                    user.Id == state.ActorUserId && user.Enabled && user.IsAdmin, cancellationToken))
                throw new LegacyEnvMigrationException("user_unavailable", "An active administrator is required.");
        }

        if (!state.CanApply)
        {
            throw new LegacyEnvMigrationException(
                "preview_not_applicable",
                "Resolve the blocking preview conflicts before applying this migration.");
        }

        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            if (state.Reset)
            {
                throw new LegacyEnvMigrationException(
                    "preview_invalid",
                    "The migration preview was reset. Create a new preview.");
            }
            if (state.Result != null)
            {
                state.Result = await ResumeMediaAsync(state, state.Result, false, cancellationToken);
                return state.Result with { AlreadyApplied = true, RequiresRestart = false };
            }

            await ApplyGate.WaitAsync(cancellationToken);
            var receiptKey = state.Document.SourceSha256;
            try
            {
                await using (var replayDb = await _factory.CreateDbContextAsync(cancellationToken))
                {
                    (receiptKey, var replay) = await FindReceiptAsync(replayDb, state, cancellationToken);
                    if (replay != null)
                    {
                        state.Result = await ResumeMediaAsync(state, replay with { AlreadyApplied = true, RequiresRestart = false },
                            true, cancellationToken);
                        state.ClearPlaintext();
                        return state.Result;
                    }
                }

                var checkedAccounts = await CheckAccountsAsync(state, cancellationToken);
                var checkedBackend = await CheckBackendServiceAsync(state, cancellationToken);
                var currentRevision = await ComputeRevisionAsync(
                    state.Document.SourceSha256,
                    state.ActorUserId,
                    state.Household,
                    cancellationToken);
                if (!FixedEquals(currentRevision, state.Revision))
                {
                    throw new LegacyEnvMigrationException(
                        "state_changed",
                        "Runtime settings or provider accounts changed after preview. Create a new preview.");
                }

                await using var db = await _factory.CreateDbContextAsync(cancellationToken);
                await using var transaction = await db.Database.BeginTransactionAsync(
                    IsolationLevel.Serializable,
                    cancellationToken);

                (receiptKey, var prior) = await FindReceiptAsync(db, state, cancellationToken);
                if (prior != null)
                {
                    state.Result = prior with { AlreadyApplied = true, RequiresRestart = false };
                    state.ClearPlaintext();
                    return state.Result;
                }

                if (!state.Household &&
                    !await db.Users.AnyAsync(item => item.Id == state.ActorUserId && item.Enabled && item.IsAdmin, cancellationToken))
                    throw new LegacyEnvMigrationException("user_unavailable", "An active administrator is required.");

                var writer = new ImportWriter(this, db, state, checkedAccounts, cancellationToken);
                var (appliedResult, settingsChanged) = await writer.WriteAsync(actor, checkedBackend, receiptKey);
                await transaction.CommitAsync(cancellationToken);
                if (settingsChanged)
                {
                    _settings.PublishExternalCommit();
                }

                state.Result = appliedResult;
                state.ClearPlaintext();
                return state.Result;
            }
            catch (Exception ex) when (IsPotentialIdempotencyRace(ex, cancellationToken))
            {
                var replay = await WaitForPriorResultAsync(
                    receiptKey,
                    state.Document.SourceSha256,
                    cancellationToken);
                if (replay != null)
                {
                    state.Result = replay with { AlreadyApplied = true, RequiresRestart = false };
                    state.ClearPlaintext();
                    return state.Result;
                }

                throw;
            }
            finally
            {
                ApplyGate.Release();
            }
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private PreviewState RequirePreview(string previewToken, string revision, bool confirmed, LegacyEnvMigrationActor actor)
    {
        ValidateActor(actor);
        PurgeExpired();
        if (!confirmed)
        {
            throw new LegacyEnvMigrationException("confirmation_required", "Set confirmed=true after reviewing the preview.");
        }

        if (string.IsNullOrWhiteSpace(previewToken) || previewToken.Length > 200 ||
            revision.Length != 64 || revision.Any(character => !char.IsAsciiHexDigit(character)) ||
            !_previews.TryGetValue(HashToken(previewToken), out var state))
        {
            throw new LegacyEnvMigrationException("preview_invalid", "The migration preview token is invalid or expired.");
        }

        if (_clock.UtcNow > state.ExpiresAt)
        {
            state.ClearPlaintext();
            _previews.TryRemove(HashToken(previewToken), out _);
            throw new LegacyEnvMigrationException("preview_expired", "The migration preview has expired.");
        }

        if (!FixedEquals(state.SessionId, actor.SessionId) || state.ActorUserId != actor.ActorUserId)
        {
            throw new LegacyEnvMigrationException("preview_owner_mismatch", "The preview belongs to a different administrator session.");
        }

        if (!FixedEquals(state.Revision, revision))
        {
            throw new LegacyEnvMigrationException("revision_mismatch", "The submitted preview revision does not match.");
        }

        if (!state.ActorUserId.HasValue && !state.Household)
        {
            throw new LegacyEnvMigrationException("user_required", "The administrator session is not linked to an Allstarr user.");
        }

        return state;
    }

    // Writes one import inside the caller's transaction and remembers what it created, for the receipt and the result.
    private sealed class ImportWriter(
        LegacyEnvMigrationService service,
        AllstarrDbContext db,
        PreviewState state,
        IReadOnlyDictionary<string, CheckedAccount> checkedAccounts,
        CancellationToken cancellationToken)
    {
        private readonly List<string> _createdProviders = [];
        private readonly List<ProviderAccountRecord> _createdAccounts = [];
        private readonly List<JobScheduleRecord> _createdSchedules = [];
        private readonly List<PlaylistLinkRecord> _createdPlaylistLinks = [];
        private readonly List<LegacyPlaylistResult> _playlistResults = [];
        private IReadOnlyList<StagedRuntimeSetting> _stagedSettings = [];
        private int _registriesAdded;

        public async Task<(LegacyEnvMigrationApplyResult Result, bool SettingsChanged)> WriteAsync(
            LegacyEnvMigrationActor actor,
            bool checkedBackend,
            string receiptKey)
        {
            var backendWrites = await service.StageBackendAsync(db, state, checkedBackend, cancellationToken);
            var importedSettings = state.Items
                .Where(item => item.Action == "import_if_absent" && item.DurableKey != null)
                .Select(item =>
                {
                    var sourceEntry = state.Document.Entries.Single(entry => entry.Key == item.Key);
                    return new RuntimeSettingWrite(item.DurableKey!, sourceEntry.Value, ExpectedRevision: null);
                })
                .ToArray();
            // The media-server connection is saved with the settings but counted on its own, as the preview shows it.
            var settingWrites = importedSettings.Concat(backendWrites.Writes).ToArray();
            if (settingWrites.Length > 0)
            {
                _stagedSettings = await service._settings.StageBatchAsync(
                    db,
                    settingWrites,
                    "legacy-env-import",
                    state.ActorUserId,
                    cancellationToken);
            }

            var existingIdentities = state.ActorUserId.HasValue
                ? await db.Users.Where(item =>
                        item.Id == state.ActorUserId.Value && item.Enabled)
                    .ToListAsync(cancellationToken)
                : [];
            var identityPlan = BuildBackendIdentityPlan(
                state.Document, actor, existingIdentities, service._backendSelection.Type);
            await AddSharedAccountsAsync();
            await AddPersonalAccountsAsync();
            await LinkPlaylistsAsync(existingIdentities);
            await AddRegistriesAsync();

            var appliedAt = service._clock.UtcNow;
            OnboardingStateRecord? onboardingState = null;
            if (state.ActorUserId.HasValue)
            {
                onboardingState = await OnboardingStateService.MarkLegacyImportAsync(
                    db,
                    state.ActorUserId.Value,
                    identityPlan.Ready,
                    appliedAt,
                    cancellationToken,
                    reviewed: !state.Automatic);
            }
            var importId = Guid.CreateVersion7();
            var waiting = WaitingForAdministrator(state);
            var accountChecks = checkedAccounts.Values.Select(item => item.Check).ToArray();
            var audit = new AuditEventRecord
            {
                Id = Guid.CreateVersion7(),

                ActorUserId = state.ActorUserId,
                Category = "configuration-migration",
                Action = "legacy-env.apply",
                Outcome = "succeeded",
                CorrelationId = state.CorrelationId,
                DetailsJson = JsonSerializer.Serialize(new
                {
                    sourceSha256 = state.Document.SourceSha256,
                    schemaVersion = MigrationSchemaVersion,
                    settingsImported = importedSettings.Length,
                    mediaServerConnectionSaved = backendWrites.Writes.Any(item => item.Key == "Backend:Type"),
                    createdProviders = _createdProviders,
                    backendIdentitiesCreated = 0,
                    playlistLinksCreated = _createdPlaylistLinks.Count,
                    playlistLinksPaused = _createdPlaylistLinks.Count(item => !item.Enabled),
                    schedulesCreated = _createdSchedules.Count,
                    playlistHandoffsPending = state.Document.Playlists.Count(IsPlaylistHandoffPending),
                    accountsSwitchedOn = accountChecks.Count(item => item.Enabled),
                    accountsLeftOff = accountChecks.Count(item => !item.Enabled),
                    automatic = state.Automatic,
                    waitingForAdministrator = waiting.Count,
                    importId = importId.ToString("N")
                }, JsonOptions),
                CreatedAt = appliedAt
            };
            Guid? mediaJobId = null;
            // Files are adopted by the first import of this file; a later run only adds what is missing.
            var rerun = receiptKey != state.Document.SourceSha256;
            // The file import belongs to an administrator; an import made for the household leaves it to theirs.
            if ((state.Media.Files.Count > 0 || state.Media.MoreThanOnePass) && !rerun && !state.Household)
            {
                if (service._mediaImport == null) throw new LegacyEnvMigrationException("media_import_unavailable", "The file import worker is unavailable.");
                mediaJobId = (await service._mediaImport.StageAsync(db, importId, state.ActorUserId!.Value, state.CorrelationId, cancellationToken)).JobId;
            }
            var appliedResult = new LegacyEnvMigrationApplyResult(
                true,
                false,
                importedSettings.Length,
                _createdProviders.Count,
                state.Items.Count(item => item.Action is KeptExistingAction or "ignore_empty"),
                state.ProviderAccounts.Count(item => item.Action == KeptExistingAction),
                state.Items.Count(item => item.Action is "retain_in_deployment" or "per_user_manual" or
                    "manual_review" or "deprecated_manual_review" or "requires_target_selection" or "choose_source" or "setup_apple" or
                    HouseholdWaitAction),
                state.Document.Playlists.Count(IsPlaylistHandoffPending),
                _createdProviders,
                state.Document.SourceSha256,
                appliedAt)
            {
                BackendIdentitiesCreated = 0,
                BackendConnectionSaved = backendWrites.Writes.Any(item => item.Key == "Backend:Type"),
                BackendServiceAccess = backendWrites.ServiceAccess,
                RequiresRestart = backendWrites.Writes.Count > 0 || settingWrites.Any(item => RuntimeSettingCatalog.Require(item.Key).RequiresRestart),
                PlaylistLinksCreated = _createdPlaylistLinks.Count,
                SchedulesCreated = _createdSchedules.Count,
                PlaylistLinksPaused = _createdPlaylistLinks.Count(item => !item.Enabled),
                PlaylistResults = _playlistResults,
                AccountChecks = accountChecks,
                MediaJobId = mediaJobId,
                MediaFilesQueued = rerun || state.Household ? 0 : state.Media.Files.Count,
                MediaMoreThanOnePass = !rerun && !state.Household && state.Media.MoreThanOnePass,
                Automatic = state.Automatic,
                WaitingForAdministrator = waiting
            };
            db.AuditEvents.Add(audit);
            db.LegacyEnvImports.Add(new LegacyEnvImportRecord
            {
                Id = importId,

                SourceSha256 = receiptKey,
                SchemaVersion = MigrationSchemaVersion,
                ActorUserId = state.ActorUserId,
                AuditEventId = audit.Id,
                ResultJson = ReceiptJson(appliedResult, Summarize(appliedResult, state, rerun),
                    changed: settingWrites.Length > 0 || _createdProviders.Count > 0 || _createdPlaylistLinks.Count > 0 ||
                             _createdSchedules.Count > 0 || mediaJobId != null || _registriesAdded > 0),
                ProvenanceJson = ProvenanceJson(onboardingState),
                AppliedAt = appliedAt
            });

            await db.SaveChangesAsync(cancellationToken);
            return (appliedResult, settingWrites.Length > 0);
        }

        // The records this import created or changed, by id.
        private string ProvenanceJson(OnboardingStateRecord? onboardingState) =>
            JsonSerializer.Serialize(new
            {
                media = state.Media,
                settings = _stagedSettings.Select(item => new
                {
                    recordId = item.Record.Id,
                    item.Record.Key
                }),
                providerAccounts = _createdAccounts.Select(item => new
                {
                    recordId = item.Id,
                    item.ProviderId,
                    scope = item.Scope.ToString()
                }),
                playlistLinks = _createdPlaylistLinks.Select(item => new
                {
                    recordId = item.Id,
                    item.SourceProviderId,
                    item.SourcePlaylistIdHash
                }),
                schedules = _createdSchedules.Select(item => new
                {
                    recordId = item.Id,
                    item.JobType
                }),
                onboardingState = onboardingState == null
                    ? null
                    : new
                    {
                        recordId = onboardingState.Id,
                        onboardingState.SchemaVersion
                    }
            }, JsonOptions);

        private async Task AddSharedAccountsAsync()
        {
            foreach (var provider in state.ProviderAccounts.Where(item =>
                         item.Action == "create_disabled_if_missing"))
            {
                if (await db.ProviderAccounts.AnyAsync(item =>
                        item.OwnerUserId == null &&
                        item.ProviderId == provider.ProviderId, cancellationToken))
                {
                    throw new LegacyEnvMigrationException(
                        "provider_account_conflict",
                        $"A global {provider.ProviderId} account was created after preview.");
                }

                var account = new ProviderAccountRecord
                {
                    Id = checkedAccounts[provider.ProviderId].Id,
                    CreatedByUserId = state.ActorUserId,
                    ProviderId = provider.ProviderId,
                    DisplayName = service.ImportedAccountName(provider.ProviderId),
                    Enabled = checkedAccounts[provider.ProviderId].Check.Enabled,
                    CreatedAt = service._clock.UtcNow,
                    UpdatedAt = service._clock.UtcNow
                };
                var secretBytes = BuildProviderSecret(state.Document, provider.ProviderId);
                try
                {
                    var stored = await service._secrets.StoreWithinTransactionAsync(
                        db,
                        userId: null,
                        $"provider-account:{provider.ProviderId}:{account.Id:N}",
                        secretBytes,
                        cancellationToken: cancellationToken);
                    account.SecretReferenceId = stored.Id;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(secretBytes);
                }

                db.ProviderAccounts.Add(account);
                _createdProviders.Add(provider.ProviderId);
                _createdAccounts.Add(account);
            }
        }

        private async Task AddPersonalAccountsAsync()
        {
            var personalProviders = state.Items
                .Where(item => item.Action == "import_for_current_user")
                .Select(item => PersonalProviderId(item.Key))
                .Where(item => item != null)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Cast<string>()
                .ToArray();
            foreach (var providerId in personalProviders)
            {
                if (!state.ActorUserId.HasValue)
                {
                    throw new LegacyEnvMigrationException(
                        "user_required",
                        "The administrator session is not linked to an Allstarr user.");
                }
                if (await db.ProviderAccounts.AnyAsync(item =>
                        item.OwnerUserId != null &&
                        item.OwnerUserId == state.ActorUserId.Value &&
                        item.ProviderId == providerId, cancellationToken))
                {
                    throw new LegacyEnvMigrationException(
                        "provider_account_conflict",
                        $"Your {providerId} account was created after preview.");
                }

                var account = new ProviderAccountRecord
                {
                    Id = checkedAccounts[providerId].Id,
                    CreatedByUserId = state.ActorUserId,
                    OwnerUserId = state.ActorUserId.Value,
                    ProviderId = providerId,
                    DisplayName = service.ImportedAccountName(providerId),
                    Enabled = checkedAccounts[providerId].Check.Enabled,
                    CreatedAt = service._clock.UtcNow,
                    UpdatedAt = service._clock.UtcNow
                };
                var secretBytes = BuildPersonalProviderSecret(state.Document, providerId);
                try
                {
                    var stored = await service._secrets.StoreWithinTransactionAsync(
                        db,
                        state.ActorUserId.Value,
                        $"provider-account:{providerId}:{account.Id:N}",
                        secretBytes,
                        cancellationToken: cancellationToken);
                    account.SecretReferenceId = stored.Id;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(secretBytes);
                }

                db.ProviderAccounts.Add(account);
                _createdProviders.Add(providerId);
                _createdAccounts.Add(account);
            }
        }

        private async Task LinkPlaylistsAsync(IReadOnlyList<UserRecord> existingIdentities)
        {
            var spotifyAccount = _createdAccounts.FirstOrDefault(item => item.ProviderId == "spotify") ??
                                 await SharedSpotifyAccountAsync(db, cancellationToken) ??
                                 (state.ActorUserId is { } importer ? await OwnSpotifyAccountAsync(db, importer, cancellationToken) : null);
            var pausedReason = PausedPlaylistReason(state.Document, spotifyAccount);
            var firstSyncs = 0;
            foreach (var playlist in state.Document.Playlists)
            {
                if (playlist.Action is not ("import_playlist_link" or "attach_schedule"))
                {
                    _playlistResults.Add(new(playlist.Name, playlist.SourcePlaylistId, playlist.Action, false, playlist.Reason));
                    continue;
                }
                if (!state.ActorUserId.HasValue ||
                    (playlist.Action == "import_playlist_link" && spotifyAccount == null))
                {
                    throw new LegacyEnvMigrationException(
                        "playlist_prerequisite_changed",
                        "The Spotify account or playlist owner changed after preview.");
                }

                var sourceHash = HashToken(playlist.SourcePlaylistId);
                var existingLink = await db.PlaylistLinks.SingleOrDefaultAsync(item =>
                    item.OwnerUserId == state.ActorUserId.Value &&
                    item.SourceProviderId == "spotify" &&
                    item.SourcePlaylistIdHash == sourceHash &&
                    item.TargetProtocol == playlist.TargetProtocol &&
                    item.TargetBackendInstanceId == playlist.TargetBackendInstanceId,
                    cancellationToken);
                if (playlist.Action == "attach_schedule" && existingLink == null)
                {
                    throw new LegacyEnvMigrationException(
                        "playlist_prerequisite_changed",
                        "A matching playlist link was removed after preview.");
                }
                if ((playlist.Action == "import_playlist_link" && existingLink != null) ||
                    (playlist.Action == "attach_schedule" && existingLink?.ScheduleId != null))
                {
                    _playlistResults.Add(new(playlist.Name, playlist.SourcePlaylistId, "already_linked", existingLink!.Enabled,
                        "The playlist link and schedule already exist."));
                    continue;
                }

                // A link the import creates starts only when Spotify answered and the old playlist sync was on;
                // otherwise it waits, paused, for the listener to resume it.
                var enabled = existingLink != null || pausedReason == null;
                var schedule = new JobScheduleRecord
                {
                    Id = Guid.CreateVersion7(),
                    OwnerUserId = state.ActorUserId.Value,

                    JobType = DurableScheduleEngine.PlaylistSyncJobType,
                    CronExpression = playlist.SyncSchedule,
                    TimeZoneId = "UTC",
                    OverlapPolicy = ScheduleOverlapPolicy.Skip,
                    MisfirePolicy = ScheduleMisfirePolicy.RunOnce,
                    RetryPolicyJson = """{"policy":"standard"}""",
                    PayloadTemplateJson = "{}",
                    Enabled = enabled,
                    // A newly imported playlist syncs shortly after the import, one after another, so it does not
                    // stay without its streamed songs until the old schedule next comes round.
                    NextRunAt = !enabled
                        ? null
                        : playlist.Action == "import_playlist_link"
                        ? service._clock.UtcNow + FirstSyncDelay + FirstSyncSpacing * firstSyncs++
                        : DurableScheduleEngine.GetNextOccurrence(
                            playlist.SyncSchedule,
                            "UTC",
                            service._clock.UtcNow),
                    CreatedAt = service._clock.UtcNow,
                    UpdatedAt = service._clock.UtcNow,
                    Revision = 1
                };
                PlaylistLinkRecord link;
                if (existingLink != null)
                {
                    link = existingLink;
                    link.ScheduleId = schedule.Id;
                    link.UpdatedAt = service._clock.UtcNow;
                    link.Revision++;
                    _playlistResults.Add(new(playlist.Name, playlist.SourcePlaylistId, "schedule_attached", link.Enabled, null));
                }
                else
                {
                    link = new PlaylistLinkRecord
                    {
                        Id = Guid.CreateVersion7(),
                        OwnerUserId = state.ActorUserId.Value,
                        ProviderAccountId = spotifyAccount!.Id,
                        ScheduleId = schedule.Id,
                        Enabled = enabled,

                        SourceProviderId = "spotify",
                        SourcePlaylistId = playlist.SourcePlaylistId,
                        SourcePlaylistIdHash = sourceHash,
                        TargetProtocol = playlist.TargetProtocol!,
                        TargetBackendInstanceId = playlist.TargetBackendInstanceId!,
                        TargetPlaylistId = string.IsNullOrWhiteSpace(playlist.JellyfinTargetPlaylistId)
                            ? null
                            : playlist.JellyfinTargetPlaylistId,
                        DestinationMode = PlaylistDestinationMode.Existing,
                        Mode = PlaylistLinkMode.Materialized,
                        MaterializationMode = PlaylistMaterializationMode.Reconcile,
                        PreserveManualEntries = true,
                        // As for any new link: without it every song a changing list such as On Repeat ever had stays.
                        MirrorStaleEntries = true,
                        // Version 2 only added songs to the listener's own playlist; its name, description and
                        // cover stay theirs, as for any link into an existing playlist.
                        SyncName = false,
                        SyncDescription = false,
                        SyncArtwork = false,
                        RuleVersion = MigrationSchemaVersion,
                        PolicyVersion = MigrationSchemaVersion,
                        CreatedAt = service._clock.UtcNow,
                        UpdatedAt = service._clock.UtcNow,
                        Revision = 1
                    };
                    db.PlaylistLinks.Add(link);
                    _createdPlaylistLinks.Add(link);
                    _playlistResults.Add(new(playlist.Name, playlist.SourcePlaylistId,
                        enabled ? "linked" : "linked_paused", enabled, pausedReason));
                    // The dashboard shows the version 2 name until the first sync reads the source.
                    if (PlaylistFirstSync.NameMarker(link, playlist.Name,
                            existingIdentities.FirstOrDefault()?.BackendPrincipalId ?? string.Empty,
                            state.CorrelationId, service._clock.UtcNow) is { } pendingName)
                        db.ExternalMetadataSnapshots.Add(pendingName);
                }
                db.JobSchedules.Add(schedule);
                _createdSchedules.Add(schedule);
            }
        }

        private async Task AddRegistriesAsync()
        {
            foreach (var entry in state.Document.Entries.Where(item => item.Action == "import_registry"))
                foreach (var url in LegacyEnvParser.RegistryUrls(entry.Value))
                {
                    if (await db.ExtensionRegistries.AnyAsync(item => item.RegistryUrl == url, cancellationToken)) continue;
                    _registriesAdded++;
                    db.ExtensionRegistries.Add(new ExtensionRegistryRecord
                    {
                        Id = Guid.CreateVersion7(),
                        Name = new Uri(url).Host,
                        RegistryUrl = url,
                        Enabled = false,
                        CreatedAt = service._clock.UtcNow,
                        UpdatedAt = service._clock.UtcNow,
                        Revision = 1
                    });
                }
        }
    }

    // Running the import again queues the version 2 files an earlier run could not record; recorded ones stay as they are.
    private async Task<LegacyEnvMigrationApplyResult> ResumeMediaAsync(PreviewState state,
        LegacyEnvMigrationApplyResult result, bool freshPreview, CancellationToken cancellationToken)
    {
        if (_mediaImport == null || (state.Media.Files.Count == 0 && !state.Media.MoreThanOnePass)) return result;
        var unrecorded = state.Media.MoreThanOnePass || state.Media.Files.Count > state.Media.AlreadyRecorded;
        if (await _mediaImport.ResumeAsync(result.SourceFingerprint, freshPreview && unrecorded, state.CorrelationId,
                cancellationToken) is not { } run) return result;
        return !run.Queued ? result with { MediaJobId = run.JobId } : result with
        {
            MediaJobId = run.JobId,
            MediaFilesQueued = Math.Max(0, state.Media.Files.Count - state.Media.AlreadyRecorded),
            MediaMoreThanOnePass = state.Media.MoreThanOnePass,
            MediaResumed = true
        };
    }

    private static async Task<LegacyEnvMigrationApplyResult?> FindPriorResultAsync(
        AllstarrDbContext db,
        string sourceSha256,
        CancellationToken cancellationToken,
        string? sourceFingerprint = null)
    {
        var receipt = await db.LegacyEnvImports.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.SourceSha256 == sourceSha256 &&
                        item.SchemaVersion == MigrationSchemaVersion,
                cancellationToken);
        if (receipt == null)
        {
            return null;
        }

        try
        {
            using var provenance = JsonDocument.Parse(receipt.ProvenanceJson);
            if (provenance.RootElement.ValueKind != JsonValueKind.Object ||
                !provenance.RootElement.TryGetProperty("settings", out var settings) ||
                settings.ValueKind != JsonValueKind.Array ||
                !provenance.RootElement.TryGetProperty("providerAccounts", out var accounts) ||
                accounts.ValueKind != JsonValueKind.Array)
            {
                throw new JsonException();
            }
            var result = JsonSerializer.Deserialize<LegacyEnvMigrationApplyResult>(receipt.ResultJson, JsonOptions)
                         ?? throw new JsonException();
            if (!result.Success || !FixedEquals(result.SourceFingerprint, sourceFingerprint ?? sourceSha256))
            {
                throw new JsonException();
            }

            return result with { AlreadyApplied = true, RequiresRestart = false };
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("The durable legacy import receipt is invalid.", ex);
        }
    }

    private async Task<LegacyEnvMigrationApplyResult?> WaitForPriorResultAsync(
        string sourceSha256,
        string sourceFingerprint,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            await using var db = await _factory.CreateDbContextAsync(cancellationToken);
            var prior = await FindPriorResultAsync(db, sourceSha256, cancellationToken, sourceFingerprint);
            if (prior != null)
            {
                return prior;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
        }

        return null;
    }

    private static bool IsPotentialIdempotencyRace(Exception exception, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested &&
        (exception is DbUpdateException or DbException or RuntimeSettingConflictException ||
         exception is LegacyEnvMigrationException migration &&
         migration.Code is "provider_account_conflict" or "state_changed");
}
