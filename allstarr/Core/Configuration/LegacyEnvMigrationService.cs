using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.Operations;
using allstarr.Core.Identity;
using allstarr.Core.Capabilities;
using allstarr.Core.Jobs;
using allstarr.Core.Secrets;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Playlists;
using allstarr.Models.Settings;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Configuration;

public sealed record LegacyEnvMigrationActor(
    string SessionId,
    Guid? ActorUserId,
    string CorrelationId)
{
    // The import ran by itself on the first start of version 3, not from the dashboard.
    public bool Automatic { get; init; }

    // No administrator is known (a Subsonic server cannot name one): the import brings over only what belongs to the
    // whole household, and leaves what belongs to one listener for an administrator's import in the dashboard.
    public bool Household { get; init; }
}

public sealed record LegacyEnvPreviewItem(
    string Key,
    int SourceLine,
    string Classification,
    string Action,
    string Reason,
    bool Sensitive,
    string? ValuePreview,
    string? DurableKey,
    string? ProviderId,
    long? ExistingRevision,
    string? Warning = null);

public sealed record LegacyProviderAccountPreview(
    string ProviderId,
    string Action,
    IReadOnlyList<string> Fields,
    bool EnabledAfterImport,
    string Reason);

public sealed record LegacyEnvMigrationPreview(
    string PreviewToken,
    string SourceSha256,
    string ParserVersion,
    string Revision,
    DateTimeOffset ExpiresAt,
    bool CanApply,
    int ImportedSettingCount,
    int ProviderAccountCount,
    int ManualCount,
    IReadOnlyList<LegacyEnvPreviewItem> Items,
    IReadOnlyList<LegacyProviderAccountPreview> ProviderAccounts,
    IReadOnlyList<LegacyPlaylistHandoff> PlaylistHandoffs,
    IReadOnlyList<string> Conflicts,
    IReadOnlyList<string> Warnings)
{
    public int BackendIdentityCount { get; init; }
    public int PlaylistLinkCount { get; init; }
    public int ScheduleCount { get; init; }
    public bool PreviouslyImported { get; init; }
    public bool NothingMissing { get; init; }
    public IReadOnlyList<string> Notices { get; init; } = [];
    public LegacyMediaPreview? Media { get; init; }
    public LegacyBackendPreview? Backend { get; init; }
    // "file" or "environment": where the previewed settings were read from.
    public string? Source { get; init; }
    // Plain-language limit of the chosen source, shown with the preview; null when there is none.
    public string? SourceNotice { get; init; }
}

public sealed record LegacyEnvMigrationApplyResult(
    bool Success,
    bool AlreadyApplied,
    int SettingsImported,
    int ProviderAccountsCreated,
    int SettingsSkipped,
    int ProviderAccountsSkipped,
    int ManualChecklistItems,
    int PlaylistHandoffsPending,
    IReadOnlyList<string> CreatedProviders,
    string SourceFingerprint,
    DateTimeOffset AppliedAt)
{
    public int BackendIdentitiesCreated { get; init; }
    public int PlaylistLinksCreated { get; init; }
    public int SchedulesCreated { get; init; }
    public int PlaylistLinksPaused { get; init; }
    public IReadOnlyList<LegacyPlaylistResult> PlaylistResults { get; init; } = [];
    public IReadOnlyList<LegacyAccountCheck> AccountChecks { get; init; } = [];
    public Guid? MediaJobId { get; init; }
    public int MediaFilesQueued { get; init; }
    public bool MediaMoreThanOnePass { get; init; }
    public bool MediaResumed { get; init; }
    public bool BackendConnectionSaved { get; init; }
    public string BackendServiceAccess { get; init; } = "not_provided";
    public bool RequiresRestart { get; init; }
    // The import ran by itself on the first start of version 3.
    public bool Automatic { get; init; }
    // What this import left for an administrator's import in the dashboard; empty when nothing waits.
    public IReadOnlyList<LegacyWaitingPart> WaitingForAdministrator { get; init; } = [];
}

/// <summary>
/// A part of the old settings an import made without an administrator could not bring over. <c>Part</c> is
/// "personal_accounts", "playlists" or "kept_files"; <c>Reason</c> is a stable code ("administrator_unknown"); Items
/// names the services (provider ids) or counts the playlists and files.
/// </summary>
public sealed record LegacyWaitingPart(string Part, string Reason, int Count, IReadOnlyList<string> Items);

public sealed record LegacyEnvMigrationStatus(
    bool Available,
    bool Completed,
    bool SourcePresent,
    bool FirstRun,
    DateTimeOffset? LastAppliedAt)
{
    public bool ServiceAccessAvailable { get; init; }
    // "file" or "environment" when SourcePresent; the mounted file wins over the container environment.
    public string? Source { get; init; }
    // What the most recent import that changed anything did (or the newest import, when none did), kept across restarts.
    public LegacyEnvMigrationLastResult? LastResult { get; init; }
    // Each imported service account's latest check across every import, newest first: why an account is still off when
    // a later import (an administrator's on Subsonic) checked other accounts only.
    public IReadOnlyList<LegacyAccountCheck> AccountChecks { get; init; } = [];
    // Earlier imports that changed something, newest first, in counts only (at most five).
    public IReadOnlyList<LegacyEarlierImport> EarlierImports { get; init; } = [];
    // An import ran by itself and no administrator has marked its result as read yet: the dashboard should show it.
    public bool NeedsReview => LastResult is { Automatic: true, AcknowledgedAt: null };
    // Parts of the old settings still waiting for an administrator's import in the dashboard.
    public IReadOnlyList<LegacyWaitingPart> WaitingForAdministrator => LastResult?.WaitingForAdministrator ?? [];
}

public sealed class LegacyEnvMigrationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed partial class LegacyEnvMigrationService
{
    private static readonly TimeSpan PreviewLifetime = TimeSpan.FromMinutes(15);
    private const int MaximumPreviewCount = 64;
    internal static readonly TimeSpan FirstSyncDelay = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan FirstSyncSpacing = TimeSpan.FromMinutes(2);
    internal const string MigrationSchemaVersion = "legacy-env-import-v5";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IDbContextFactory<AllstarrDbContext> _factory;
    private readonly DurableRuntimeSettingsService _settings;
    private readonly EncryptedSecretStore _secrets;
    private readonly IPlatformClock _clock;
    private readonly BackendSelectionAuthority _backendSelection;
    private readonly IProviderRegistry? _registry;
    private readonly ILegacyAccountVerifier? _accountVerifier;
    private readonly IConfiguration? _configuration;
    private readonly LegacyMediaInventory? _mediaInventory;
    private readonly LegacyMediaImport? _mediaImport;
    private readonly IBackendConnectionVerifier? _backendVerifier;
    private readonly ILogger<LegacyEnvMigrationService>? _logger;
    private readonly ConcurrentDictionary<string, PreviewState> _previews = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim ApplyGate = new(1, 1);

    public LegacyEnvMigrationService(
        IDbContextFactory<AllstarrDbContext> factory,
        DurableRuntimeSettingsService settings,
        EncryptedSecretStore secrets,
        IPlatformClock clock,
        BackendSelectionAuthority? backendSelection = null,
        IProviderRegistry? registry = null,
        ILegacyAccountVerifier? accountVerifier = null,
        IConfiguration? configuration = null,
        LegacyMediaInventory? mediaInventory = null,
        LegacyMediaImport? mediaImport = null,
        IBackendConnectionVerifier? backendVerifier = null,
        allstarr.Core.Playlists.IBackendPlaylistTargetResolver? playlistTargets = null,
        ILogger<LegacyEnvMigrationService>? logger = null) =>
        (_factory, _settings, _secrets, _clock, _backendSelection, _registry, _accountVerifier, _configuration, _mediaInventory, _mediaImport, _backendVerifier, _playlistTargets, _logger) = (
            factory,
            settings,
            secrets,
            clock,
            backendSelection ?? new(
                BackendType.Jellyfin,
                BackendType.Jellyfin.ToString(),
                "test-default",
                false,
                false,
                null), registry, accountVerifier, configuration, mediaInventory, mediaImport, backendVerifier, playlistTargets, logger);

    public async Task<LegacyEnvMigrationStatus> GetStatusAsync(
        CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var completedAt = await db.LegacyEnvImports.AsNoTracking()
            .OrderByDescending(item => item.AppliedAt)
            .Select(item => (DateTimeOffset?)item.AppliedAt)
            .FirstOrDefaultAsync(cancellationToken);
        var results = completedAt.HasValue ? await ReadResultsAsync(db, cancellationToken) : default;
        return new(
            true,
            completedAt.HasValue,
            SourcePresent: false,
            FirstRun: !completedAt.HasValue,
            completedAt)
        {
            LastResult = results.Last,
            AccountChecks = results.AccountChecks ?? [],
            EarlierImports = results.Earlier ?? []
        };
    }

    public async Task<LegacyEnvMigrationPreview> PreviewAsync(
        ReadOnlyMemory<byte> source,
        LegacyEnvMigrationActor actor,
        CancellationToken cancellationToken = default, bool serviceAccessOnly = false, string? sourceKind = null)
    {
        ValidateActor(actor);
        PurgeExpired();
        var document = LegacyEnvParser.Parse(source, tolerant: actor.Automatic);
        if (serviceAccessOnly)
        {
            var key = document.Entries.FirstOrDefault(item => item.Key.Equals("JELLYFIN_API_KEY", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(item.Value));
            if (key == null) throw new LegacyEnvMigrationException("service_key_unavailable", "No legacy media-server key is available. Enter administrator credentials in Media-server access instead.");
            await using var accessDb = await _factory.CreateDbContextAsync(cancellationToken);
            var accessRevisions = await accessDb.RuntimeSettings.AsNoTracking()
                .Where(item => item.OwnerUserId == null && (item.Key.StartsWith("Backend:") || item.Key == "Identity:BackendInstanceId"))
                .OrderBy(item => item.Key).Select(item => new { item.Id, item.Revision }).ToArrayAsync(cancellationToken);
            var importCount = await accessDb.LegacyEnvImports.CountAsync(cancellationToken);
            document = document with
            {
                Entries = [key],
                Playlists = [],
                SourceSha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("service-access:" + key.Value + ":" + actor.ActorUserId + ":" +
                    JsonSerializer.Serialize(accessRevisions) + ":" + importCount)))
            };
        }
        var media = _mediaInventory?.Preview(document, cancellationToken) ?? LegacyMediaPlan.Empty;
        if (media.Files.Count > 0)
            document = document with
            {
                SourceSha256 = Convert.ToHexStringLower(SHA256.HashData(
                Encoding.UTF8.GetBytes(document.SourceSha256 + JsonSerializer.Serialize(media.Files, JsonOptions))))
            };
        var durableEntries = document.Entries
            .Where(item => item.Disposition == LegacyEnvDisposition.DurableSetting && item.Value.Length > 0)
            .ToArray();

        IReadOnlyDictionary<string, EffectiveRuntimeSetting> existingSettings =
            new Dictionary<string, EffectiveRuntimeSetting>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> existingProviders = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> existingUserProviders = new(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<UserRecord> existingBackendIdentities = [];
        IReadOnlyDictionary<string, bool> existingPlaylistTargets =
            new Dictionary<string, bool>(StringComparer.Ordinal);
        var scoped = actor.ActorUserId.HasValue || actor.Household;
        if (scoped)
        {
            existingSettings = await _settings.GetManyAsync(
                durableEntries.Select(item => item.DurableKey!).Concat(["Cors:AllowedOrigins", "Cors:AllowCredentials"]),
                cancellationToken);
            await using var db = await _factory.CreateDbContextAsync(cancellationToken);
            existingProviders = (await db.ProviderAccounts.AsNoTracking()
                    .Where(item => item.OwnerUserId == null)
                    .Select(item => item.ProviderId)
                    .ToListAsync(cancellationToken))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (actor.ActorUserId.HasValue)
            {
                existingUserProviders = (await db.ProviderAccounts.AsNoTracking()
                        .Where(item => item.OwnerUserId != null &&
                                       item.OwnerUserId == actor.ActorUserId.Value)
                        .Select(item => item.ProviderId)
                        .ToListAsync(cancellationToken))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                existingBackendIdentities = await db.Users.AsNoTracking()
                    .Where(item => item.Id == actor.ActorUserId.Value && item.Enabled)
                    .ToListAsync(cancellationToken);
                existingPlaylistTargets = (await db.PlaylistLinks.AsNoTracking()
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
            }
        }

        var conflicts = new List<string>();
        if (!scoped)
        {
            conflicts.Add("The administrator session is not linked to an Allstarr user.");
        }

        var accountPreviews = BuildProviderPreviews(document, existingProviders, conflicts).ToList();
        var identityPlan = BuildBackendIdentityPlan(
            document, actor, existingBackendIdentities, _backendSelection.Type);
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
                existingProviders.Contains("spotify") || existingUserProviders.Contains("spotify") ||
                accountPreviews.Any(item =>
                    item.ProviderId == "spotify" && item.Action == "create_disabled_if_missing"),
                existingPlaylistTargets)
        };
        var backend = await BuildBackendSnapshotAsync(actor.ActorUserId, actor.Household, cancellationToken);
        document = document with
        {
            Playlists = await CompletePlaylistPlanAsync(document, identityPlan, backend, cancellationToken)
        };
        var previewItems = new List<LegacyEnvPreviewItem>(document.Entries.Count);
        foreach (var entry in document.Entries)
        {
            var action = entry.Action;
            var reason = entry.Reason;
            long? existingRevision = null;
            if ((entry.Key.Equals("BACKEND_TYPE", StringComparison.OrdinalIgnoreCase) ||
                 entry.Key.Equals("Backend__Type", StringComparison.OrdinalIgnoreCase)) &&
                !entry.Value.Equals(_backendSelection.EffectiveValue, StringComparison.OrdinalIgnoreCase))
            {
                action = "conflict_invalid_value";
                reason = "The imported backend differs from the active media server. Select the matching deployment before importing.";
                conflicts.Add(reason);
            }
            if (entry.Key.Equals($"{_backendSelection.EffectiveValue.ToUpperInvariant()}_URL", StringComparison.OrdinalIgnoreCase) &&
                _configuration?[$"{_backendSelection.EffectiveValue}:Url"] is { Length: > 0 } activeUrl &&
                !entry.Value.TrimEnd('/').Equals(activeUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            {
                action = "conflict_invalid_value";
                reason = "The imported media server address differs from the active connection. Use the matching deployment before importing.";
                conflicts.Add(reason);
            }
            if (entry.Disposition == LegacyEnvDisposition.PlaylistHandoff)
            {
                action = document.Playlists.All(item =>
                    item.Action is "import_playlist_link" or "attach_schedule" or "conflict_existing")
                    ? "import_playlist_links"
                    : "requires_target_selection";
                reason = action == "import_playlist_links"
                    ? "Each playlist is linked with its schedule."
                    : "At least one playlist could not be linked yet. Each one is listed with what it needs.";
            }
            if (entry.Disposition == LegacyEnvDisposition.DurableSetting)
            {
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
                else if (!scoped)
                {
                    action = "conflict_missing_user";
                }
                else if (!IsValidRuntimeValue(entry.DurableKey!, entry.Value, out var validationError))
                {
                    action = "conflict_invalid_value";
                    reason = validationError;
                    conflicts.Add($"{entry.Key} has an invalid value and must be corrected before apply.");
                }
                else if (existingSettings.TryGetValue(entry.DurableKey!, out var current) &&
                         current.Origin == RuntimeSettingOrigin.Durable)
                {
                    // Already saved in Allstarr, and that value is kept: nothing for anyone to do.
                    action = KeptExistingAction;
                    reason = SavedSettingKept;
                    existingRevision = current.Revision;
                }
            }
            else if (entry.Disposition == LegacyEnvDisposition.PerUserManual &&
                     PersonalProviderId(entry.Key) is { } personalProviderId)
            {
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
                else if (existingUserProviders.Contains(personalProviderId))
                {
                    action = KeptExistingAction;
                    reason = SavedAccountKept(personalProviderId);
                }
                else
                {
                    action = "import_for_current_user";
                    reason = $"Import into your encrypted user-owned {personalProviderId} account.";
                }
            }
            else if (action == "conflict_invalid_value")
            {
                conflicts.Add($"{entry.Key} has an invalid value and must be corrected before apply.");
            }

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
            previewItems.Add(new(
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
                DuplicateScrobbleWarning(entry)));
        }

        string EffectiveCors(string key) => existingSettings.TryGetValue(key, out var saved) && saved.Origin == RuntimeSettingOrigin.Durable
            ? saved.NormalizedValue : document.Entries.LastOrDefault(item => item.DurableKey == key && item.Value.Length > 0)?.Value
                ?? _configuration?[key] ?? RuntimeSettingCatalog.Require(key).DefaultValue ?? "";
        try { OperatorSettingPolicy.ValidateCors(EffectiveCors("Cors:AllowedOrigins"), EffectiveCors("Cors:AllowCredentials")); }
        catch (ArgumentException error)
        {
            for (var index = 0; index < previewItems.Count; index++)
                if (previewItems[index].DurableKey is "Cors:AllowedOrigins" or "Cors:AllowCredentials")
                    previewItems[index] = previewItems[index] with { Action = "conflict_invalid_value", Reason = error.Message };
            conflicts.Add(error.Message);
        }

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

    public async Task<LegacyEnvMigrationApplyResult> ApplyAsync(
        string previewToken,
        string revision,
        bool confirmed,
        LegacyEnvMigrationActor actor,
        CancellationToken cancellationToken = default)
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

                var backendWrites = await StageBackendAsync(db, state, checkedBackend, cancellationToken);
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
                IReadOnlyList<StagedRuntimeSetting> stagedSettings = [];
                if (settingWrites.Length > 0)
                {
                    stagedSettings = await _settings.StageBatchAsync(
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
                    state.Document, actor, existingIdentities, _backendSelection.Type);
                var createdProviders = new List<string>();
                var createdProviderRecords = new List<ProviderAccountRecord>();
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
                        DisplayName = ImportedAccountName(provider.ProviderId),
                        Enabled = checkedAccounts[provider.ProviderId].Check.Enabled,
                        CreatedAt = _clock.UtcNow,
                        UpdatedAt = _clock.UtcNow
                    };
                    var secretBytes = BuildProviderSecret(state.Document, provider.ProviderId);
                    try
                    {
                        var stored = await _secrets.StoreWithinTransactionAsync(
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
                    createdProviders.Add(provider.ProviderId);
                    createdProviderRecords.Add(account);
                }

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
                        DisplayName = ImportedAccountName(providerId),
                        Enabled = checkedAccounts[providerId].Check.Enabled,
                        CreatedAt = _clock.UtcNow,
                        UpdatedAt = _clock.UtcNow
                    };
                    var secretBytes = BuildPersonalProviderSecret(state.Document, providerId);
                    try
                    {
                        var stored = await _secrets.StoreWithinTransactionAsync(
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
                    createdProviders.Add(providerId);
                    createdProviderRecords.Add(account);
                }

                var spotifyAccount = createdProviderRecords.FirstOrDefault(item => item.ProviderId == "spotify") ??
                                     await SharedSpotifyAccountAsync(db, cancellationToken) ??
                                     (state.ActorUserId is { } importer ? await OwnSpotifyAccountAsync(db, importer, cancellationToken) : null);
                var pausedReason = PausedPlaylistReason(state.Document, spotifyAccount);
                var createdSchedules = new List<JobScheduleRecord>();
                var createdPlaylistLinks = new List<PlaylistLinkRecord>();
                var playlistResults = new List<LegacyPlaylistResult>();
                var firstSyncs = 0;
                foreach (var playlist in state.Document.Playlists)
                {
                    if (playlist.Action is not ("import_playlist_link" or "attach_schedule"))
                    {
                        playlistResults.Add(new(playlist.Name, playlist.SourcePlaylistId, playlist.Action, false, playlist.Reason));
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
                        playlistResults.Add(new(playlist.Name, playlist.SourcePlaylistId, "already_linked", existingLink!.Enabled,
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
                            ? _clock.UtcNow + FirstSyncDelay + FirstSyncSpacing * firstSyncs++
                            : DurableScheduleEngine.GetNextOccurrence(
                                playlist.SyncSchedule,
                                "UTC",
                                _clock.UtcNow),
                        CreatedAt = _clock.UtcNow,
                        UpdatedAt = _clock.UtcNow,
                        Revision = 1
                    };
                    PlaylistLinkRecord link;
                    if (existingLink != null)
                    {
                        link = existingLink;
                        link.ScheduleId = schedule.Id;
                        link.UpdatedAt = _clock.UtcNow;
                        link.Revision++;
                        playlistResults.Add(new(playlist.Name, playlist.SourcePlaylistId, "schedule_attached", link.Enabled, null));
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
                            CreatedAt = _clock.UtcNow,
                            UpdatedAt = _clock.UtcNow,
                            Revision = 1
                        };
                        db.PlaylistLinks.Add(link);
                        createdPlaylistLinks.Add(link);
                        playlistResults.Add(new(playlist.Name, playlist.SourcePlaylistId,
                            enabled ? "linked" : "linked_paused", enabled, pausedReason));
                        // The dashboard shows the version 2 name until the first sync reads the source.
                        if (PlaylistFirstSync.NameMarker(link, playlist.Name,
                                existingIdentities.FirstOrDefault()?.BackendPrincipalId ?? string.Empty,
                                state.CorrelationId, _clock.UtcNow) is { } pendingName)
                            db.ExternalMetadataSnapshots.Add(pendingName);
                    }
                    db.JobSchedules.Add(schedule);
                    createdSchedules.Add(schedule);
                }

                var registriesAdded = 0;
                foreach (var entry in state.Document.Entries.Where(item => item.Action == "import_registry"))
                    foreach (var url in LegacyEnvParser.RegistryUrls(entry.Value))
                    {
                        if (await db.ExtensionRegistries.AnyAsync(item => item.RegistryUrl == url, cancellationToken)) continue;
                        registriesAdded++;
                        db.ExtensionRegistries.Add(new ExtensionRegistryRecord
                        {
                            Id = Guid.CreateVersion7(),
                            Name = new Uri(url).Host,
                            RegistryUrl = url,
                            Enabled = false,
                            CreatedAt = _clock.UtcNow,
                            UpdatedAt = _clock.UtcNow,
                            Revision = 1
                        });
                    }

                var appliedAt = _clock.UtcNow;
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
                        createdProviders,
                        backendIdentitiesCreated = 0,
                        playlistLinksCreated = createdPlaylistLinks.Count,
                        playlistLinksPaused = createdPlaylistLinks.Count(item => !item.Enabled),
                        schedulesCreated = createdSchedules.Count,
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
                    if (_mediaImport == null) throw new LegacyEnvMigrationException("media_import_unavailable", "The file import worker is unavailable.");
                    mediaJobId = (await _mediaImport.StageAsync(db, importId, state.ActorUserId!.Value, state.CorrelationId, cancellationToken)).JobId;
                }
                var appliedResult = new LegacyEnvMigrationApplyResult(
                    true,
                    false,
                    importedSettings.Length,
                    createdProviders.Count,
                    state.Items.Count(item => item.Action is KeptExistingAction or "ignore_empty"),
                    state.ProviderAccounts.Count(item => item.Action == KeptExistingAction),
                    state.Items.Count(item => item.Action is "retain_in_deployment" or "per_user_manual" or
                        "manual_review" or "deprecated_manual_review" or "requires_target_selection" or "choose_source" or "setup_apple" or
                        HouseholdWaitAction),
                    state.Document.Playlists.Count(IsPlaylistHandoffPending),
                    createdProviders,
                    state.Document.SourceSha256,
                    appliedAt)
                {
                    BackendIdentitiesCreated = 0,
                    BackendConnectionSaved = backendWrites.Writes.Any(item => item.Key == "Backend:Type"),
                    BackendServiceAccess = backendWrites.ServiceAccess,
                    RequiresRestart = backendWrites.Writes.Count > 0 || settingWrites.Any(item => RuntimeSettingCatalog.Require(item.Key).RequiresRestart),
                    PlaylistLinksCreated = createdPlaylistLinks.Count,
                    SchedulesCreated = createdSchedules.Count,
                    PlaylistLinksPaused = createdPlaylistLinks.Count(item => !item.Enabled),
                    PlaylistResults = playlistResults,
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
                        changed: settingWrites.Length > 0 || createdProviders.Count > 0 || createdPlaylistLinks.Count > 0 ||
                                 createdSchedules.Count > 0 || mediaJobId != null || registriesAdded > 0),
                    ProvenanceJson = JsonSerializer.Serialize(new
                    {
                        media = state.Media,
                        settings = stagedSettings.Select(item => new
                        {
                            recordId = item.Record.Id,
                            item.Record.Key
                        }),
                        providerAccounts = createdProviderRecords.Select(item => new
                        {
                            recordId = item.Id,
                            item.ProviderId,
                            scope = item.Scope.ToString()
                        }),
                        playlistLinks = createdPlaylistLinks.Select(item => new
                        {
                            recordId = item.Id,
                            item.SourceProviderId,
                            item.SourcePlaylistIdHash
                        }),
                        schedules = createdSchedules.Select(item => new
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
                    }, JsonOptions),
                    AppliedAt = appliedAt
                });

                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                if (settingWrites.Length > 0)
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

    public async Task ResetPreviewAsync(
        string previewToken,
        LegacyEnvMigrationActor actor,
        CancellationToken cancellationToken = default)
    {
        ValidateActor(actor);
        PurgeExpired();
        if (string.IsNullOrWhiteSpace(previewToken) || previewToken.Length > 200 ||
            !_previews.TryGetValue(HashToken(previewToken), out var state))
        {
            throw new LegacyEnvMigrationException(
                "preview_invalid",
                "The migration preview is invalid or expired.");
        }
        if (!FixedEquals(state.SessionId, actor.SessionId) ||
            state.ActorUserId != actor.ActorUserId)
        {
            throw new LegacyEnvMigrationException(
                "preview_owner_mismatch",
                "The preview belongs to a different administrator session.");
        }

        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            if (state.Result != null)
            {
                throw new LegacyEnvMigrationException(
                    "preview_applied",
                    "An applied migration receipt cannot be reset.");
            }

            state.Reset = true;
            _previews.TryRemove(HashToken(previewToken), out _);
            state.ClearPlaintext();
        }
        finally
        {
            state.Gate.Release();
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

    private string ImportedAccountName(string providerId) =>
        ProviderAccountNames.DefaultName(providerId, _registry) ?? "Unknown source";

    private async Task<string> ComputeRevisionAsync(
        string sourceSha256,
        Guid? actorUserId,
        bool household,
        CancellationToken cancellationToken)
    {
        var builder = new StringBuilder(sourceSha256).Append('|').Append(actorUserId?.ToString("N") ?? (household ? "household" : "none"));
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        if (actorUserId.HasValue || household)
        {
            var settings = await db.RuntimeSettings.AsNoTracking()
                .Where(item => item.OwnerUserId == null)
                .OrderBy(item => item.Key)
                .Select(item => new { item.Key, item.Revision })
                .ToListAsync(cancellationToken);
            foreach (var setting in settings)
            {
                builder.Append('|').Append(setting.Key).Append(':').Append(setting.Revision);
            }
        }

        var accounts = await db.ProviderAccounts.AsNoTracking()
            .Where(item =>
                item.OwnerUserId == null &&
                (item.ProviderId == "deezer" || item.ProviderId == "qobuz" || item.ProviderId == "spotify") ||
                actorUserId.HasValue && item.OwnerUserId != null &&
                item.OwnerUserId == actorUserId.Value &&
                (item.ProviderId == "lastfm" || item.ProviderId == "listenbrainz" || item.ProviderId == "spotify"))
            .OrderBy(item => item.ProviderId).ThenBy(item => item.Id)
            .Select(item => new { item.ProviderId, item.Id, item.Revision })
            .ToListAsync(cancellationToken);
        foreach (var account in accounts)
        {
            builder.Append('|').Append(account.ProviderId).Append(':').Append(account.Id.ToString("N"))
                .Append(':').Append(account.Revision);
        }
        if (actorUserId.HasValue)
        {
            var identities = await db.Users.AsNoTracking()
                .Where(item => item.Id == actorUserId.Value && item.Enabled)
                .OrderBy(item => item.BackendType).ThenBy(item => item.BackendInstanceId)
                .Select(item => new { item.Id, item.BackendType, item.BackendInstanceId })
                .ToListAsync(cancellationToken);
            foreach (var identity in identities)
            {
                builder.Append("|identity:").Append(identity.Id.ToString("N")).Append(':')
                    .Append(identity.BackendType).Append(':').Append(identity.BackendInstanceId);
            }

            var links = await db.PlaylistLinks.AsNoTracking()
                .Where(item => item.OwnerUserId == actorUserId.Value)
                .OrderBy(item => item.Id)
                .Select(item => new { item.Id, item.Revision, item.ScheduleId })
                .ToListAsync(cancellationToken);
            foreach (var link in links)
            {
                builder.Append("|playlist:").Append(link.Id.ToString("N")).Append(':')
                    .Append(link.Revision).Append(':').Append(link.ScheduleId?.ToString("N") ?? "none");
            }

            var scheduleIds = links.Where(item => item.ScheduleId.HasValue)
                .Select(item => item.ScheduleId!.Value).ToArray();
            var schedules = await db.JobSchedules.AsNoTracking()
                .Where(item => scheduleIds.Contains(item.Id))
                .OrderBy(item => item.Id)
                .Select(item => new { item.Id, item.Revision })
                .ToListAsync(cancellationToken);
            foreach (var schedule in schedules)
            {
                builder.Append("|schedule:").Append(schedule.Id.ToString("N")).Append(':')
                    .Append(schedule.Revision);
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    private static IReadOnlyList<LegacyProviderAccountPreview> BuildProviderPreviews(
        LegacyEnvDocument document,
        IReadOnlySet<string> existingProviders,
        ICollection<string> conflicts)
    {
        var result = new List<LegacyProviderAccountPreview>();
        foreach (var group in document.Entries
                     .Where(item => item.Disposition == LegacyEnvDisposition.ProviderAccount)
                     .GroupBy(item => item.ProviderId!, StringComparer.OrdinalIgnoreCase))
        {
            var populated = group.Where(item => item.Value.Length > 0).ToArray();
            if (populated.Length == 0)
            {
                continue;
            }

            var invalid = populated.Any(item => item.Action == "conflict_invalid_value");
            var incomplete = populated.Any(item => item.Action == "conflict_incomplete");
            var action = invalid
                ? "conflict_invalid_value"
                : incomplete
                ? "conflict_incomplete"
                : existingProviders.Contains(group.Key)
                    ? KeptExistingAction
                    : "create_disabled_if_missing";
            var reason = action switch
            {
                KeptExistingAction => SavedAccountKept(group.Key),
                "conflict_invalid_value" => populated.First(item => item.Action == "conflict_invalid_value").Reason,
                "conflict_incomplete" => populated[0].Reason,
                _ => "Import encrypted credentials, test the connection and enable the account only when verification succeeds."
            };
            if (action.StartsWith("conflict_", StringComparison.Ordinal))
            {
                conflicts.Add($"{group.Key} provider credentials cannot be imported: {reason}");
            }

            result.Add(new(group.Key, action, populated.Select(item => item.Key).Order().ToArray(), false, reason));
        }

        return result;
    }

    private static LegacyBackendIdentityPlan BuildBackendIdentityPlan(
        LegacyEnvDocument document,
        LegacyEnvMigrationActor actor,
        IReadOnlyList<UserRecord> existing,
        BackendType deploymentBackend)
    {
        string? Value(params string[] keys) => document.Entries
            .Where(item => keys.Contains(item.Key, StringComparer.OrdinalIgnoreCase))
            .OrderByDescending(item => item.LineNumber)
            .Select(item => item.Value.Trim())
            .FirstOrDefault(item => item.Length > 0);

        var backendType = deploymentBackend.ToString().ToLowerInvariant();
        var instanceId = Value("ALLSTARR_BACKEND_INSTANCE_ID") ?? "primary";
        if (existing.Count == 1 &&
            existing[0].BackendType.Equals(backendType, StringComparison.OrdinalIgnoreCase))
        {
            instanceId = existing[0].BackendInstanceId;
        }

        var matching = existing.SingleOrDefault(item =>
            item.BackendType.Equals(backendType, StringComparison.OrdinalIgnoreCase) &&
            item.BackendInstanceId.Equals(instanceId, StringComparison.Ordinal));
        var principalId = matching?.BackendPrincipalId;
        return new(backendType, instanceId, principalId, matching != null);

    }

    private static IReadOnlyList<LegacyPlaylistHandoff> PlanPlaylists(
        IReadOnlyList<LegacyPlaylistHandoff> playlists,
        LegacyBackendIdentityPlan identity,
        bool spotifyAccountReady,
        IReadOnlyDictionary<string, bool> existingTargets) =>
        playlists.Select(item =>
        {
            if (!identity.Ready)
            {
                return item with
                {
                    Action = "requires_target_selection",
                    Reason = "This playlist cannot be linked until Allstarr knows which media-server account it belongs to. Sign in with your media-server account, then import again."
                };
            }
            if (existingTargets.TryGetValue(PlaylistTargetKey(
                    HashToken(item.SourcePlaylistId),
                    identity.BackendType!,
                    identity.BackendInstanceId), out var hasSchedule))
            {
                return item with
                {
                    Action = hasSchedule ? "conflict_existing" : "attach_schedule",
                    Reason = hasSchedule
                        ? "Already linked, with its schedule."
                        : "Already linked; its schedule is added.",
                    TargetProtocol = identity.BackendType,
                    TargetBackendInstanceId = identity.BackendInstanceId
                };
            }
            if (!spotifyAccountReady)
            {
                return item with
                {
                    Action = "requires_source_account",
                    Reason = "This playlist needs a Spotify account. Connect Spotify in Sources → Accounts, then import again."
                };
            }
            return item with
            {
                Action = "import_playlist_link",
                Reason = "Linked with its schedule, in the order Spotify has it. The old first or last placement of your own songs is no longer used.",
                TargetProtocol = identity.BackendType,
                TargetBackendInstanceId = identity.BackendInstanceId
            };
        }).ToArray();

    private static string PlaylistTargetKey(string sourceHash, string protocol, string backendInstanceId) =>
        $"{sourceHash}|{protocol.ToLowerInvariant()}|{backendInstanceId}";

    private static bool IsPlaylistHandoffPending(LegacyPlaylistHandoff playlist) =>
        playlist.Action.StartsWith("requires_", StringComparison.Ordinal);

    private static byte[] BuildProviderSecret(LegacyEnvDocument document, string providerId)
    {
        string? Value(string key) => document.Entries.SingleOrDefault(item =>
            item.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.Value;
        object payload = providerId switch
        {
            "deezer" => new { arl = Value("DEEZER_ARL"), arlFallback = Value("DEEZER_ARL_FALLBACK") },
            "qobuz" => new { userAuthToken = Value("QOBUZ_USER_AUTH_TOKEN"), userId = Value("QOBUZ_USER_ID") },
            "spotify" => new
            {
                sessionCookie = Value("SPOTIFY_API_SESSION_COOKIE"),
                sessionCookieSetDate = Value("SPOTIFY_API_SESSION_COOKIE_SET_DATE")
            },
            _ => throw new InvalidOperationException("Unsupported legacy provider account.")
        };
        return JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
    }

    private static string? PersonalProviderId(string key) => key.ToUpperInvariant() switch
    {
        "SCROBBLING_LASTFM_API_KEY" or
        "SCROBBLING_LASTFM_SHARED_SECRET" or
        "SCROBBLING_LASTFM_USERNAME" or
        "SCROBBLING_LASTFM_PASSWORD" or
        "SCROBBLING_LASTFM_SESSION_KEY" => "lastfm",
        "SCROBBLING_LISTENBRAINZ_USER_TOKEN" => "listenbrainz",
        _ => null
    };

    private static byte[] BuildPersonalProviderSecret(LegacyEnvDocument document, string providerId)
    {
        string? Value(string key) => document.Entries.SingleOrDefault(item =>
            item.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.Value;
        object payload = providerId switch
        {
            "lastfm" => new
            {
                apiKey = Value("SCROBBLING_LASTFM_API_KEY"),
                sharedSecret = Value("SCROBBLING_LASTFM_SHARED_SECRET"),
                username = Value("SCROBBLING_LASTFM_USERNAME"),
                password = Value("SCROBBLING_LASTFM_PASSWORD"),
                sessionKey = Value("SCROBBLING_LASTFM_SESSION_KEY")
            },
            "listenbrainz" => new { token = Value("SCROBBLING_LISTENBRAINZ_USER_TOKEN") },
            _ => throw new InvalidOperationException("Unsupported personal legacy provider account.")
        };
        return JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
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

    private void PurgeExpired()
    {
        var now = _clock.UtcNow;
        foreach (var item in _previews.Where(item => item.Value.ExpiresAt < now).ToArray())
        {
            item.Value.ClearPlaintext();
            _previews.TryRemove(item.Key, out _);
        }
    }

    private void StorePreview(string tokenHash, PreviewState state)
    {
        _previews[tokenHash] = state;
        var overflow = _previews.Count - MaximumPreviewCount;
        if (overflow <= 0)
        {
            return;
        }

        foreach (var item in _previews
                     .OrderBy(item => item.Value.ExpiresAt)
                     .Take(overflow)
                     .ToArray())
        {
            if (_previews.TryRemove(item.Key, out var removed))
            {
                removed.ClearPlaintext();
            }
        }
    }

    // A setting or account already saved in Allstarr keeps its saved value; the file's value is not used. Not a conflict:
    // nobody has to do anything about it.
    internal const string KeptExistingAction = "kept_existing";
    private const string SavedSettingKept = "Already saved in Allstarr. The saved value is kept, so this one is not used.";

    // A value the import nobody is watching passes over, so one bad line never keeps the rest of version 2's settings
    // out. The dashboard import still stops at it and says what to correct.
    internal const string SkippedAction = "skipped_invalid";

    private void SkipWhatCannotBeRead(LegacyEnvDocument document, List<LegacyEnvPreviewItem> items,
        List<LegacyProviderAccountPreview> accounts)
    {
        for (var index = 0; index < accounts.Count; index++)
            if (accounts[index].Action is "conflict_incomplete" or "conflict_invalid_value")
                accounts[index] = accounts[index] with { Action = SkippedAction };
        for (var index = 0; index < items.Count; index++)
            if (items[index].Action is "conflict_incomplete" or "conflict_invalid_value")
                items[index] = items[index] with { Action = SkippedAction };
        // Two old names of one setting: the later line decides, as it did in version 2.
        foreach (var group in items.Where(item => item.Action == "import_if_absent" && item.DurableKey != null)
                     .GroupBy(item => item.DurableKey!, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1).ToArray())
            foreach (var item in group.OrderByDescending(item => item.SourceLine).Skip(1))
                items[items.IndexOf(item)] = item with { Action = SkippedAction, Reason = "A later line sets the same setting." };
        // Names and line numbers only: a value could be a credential.
        foreach (var item in items.Where(item => item.Action == SkippedAction))
            _logger?.LogWarning("Version 2's {Setting} (line {Line}) was not imported: {Reason}", item.Key, item.SourceLine, item.Reason);
        foreach (var problem in document.Skipped)
            _logger?.LogWarning("Part of version 2's settings was passed over: {Problem}", problem);
    }

    // Marks what an import made for the household leaves for an administrator.
    internal const string HouseholdWaitAction = "requires_administrator";
    internal const string AdministratorUnknown = "administrator_unknown";
    private const string HouseholdAccountReason =
        "This account belonged to one listener in version 2. It is imported for the administrator who imports these settings in the dashboard.";
    private const string HouseholdPlaylistReason =
        "Playlists are linked for the listener they belong to. This one is linked when an administrator imports these settings in the dashboard.";

    private static IReadOnlyList<LegacyWaitingPart> WaitingForAdministrator(PreviewState state)
    {
        if (!state.Household) return [];
        var parts = new List<LegacyWaitingPart>();
        var accounts = state.Items.Where(item => item.Action == HouseholdWaitAction)
            .Select(item => PersonalProviderId(item.Key)).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        if (accounts.Length > 0) parts.Add(new("personal_accounts", AdministratorUnknown, accounts.Length, accounts));
        var playlists = state.Document.Playlists.Count(item => item.Action == HouseholdWaitAction);
        if (playlists > 0) parts.Add(new("playlists", AdministratorUnknown, playlists, []));
        var files = Math.Max(0, state.Media.Files.Count - state.Media.AlreadyRecorded);
        if (files > 0 || state.Media.MoreThanOnePass) parts.Add(new("kept_files", AdministratorUnknown, files, []));
        return parts;
    }

    private static void ValidateActor(LegacyEnvMigrationActor actor)
    {
        if (string.IsNullOrWhiteSpace(actor.SessionId))
        {
            throw new LegacyEnvMigrationException("admin_session_required", "An administrator session is required.");
        }
    }

    private static string ToWireName(LegacyEnvDisposition disposition) => disposition switch
    {
        LegacyEnvDisposition.DurableSetting => "durable_setting",
        LegacyEnvDisposition.ProviderAccount => "provider_account",
        LegacyEnvDisposition.DeploymentChecklist => "deployment_checklist",
        LegacyEnvDisposition.PerUserManual => "per_user_manual",
        LegacyEnvDisposition.PlaylistHandoff => "playlist_handoff",
        LegacyEnvDisposition.IgnoredDeprecated => "ignored_deprecated",
        LegacyEnvDisposition.ExtensionRegistry => "extension_registry",
        _ => "unknown"
    };

    private static string? DuplicateScrobbleWarning(LegacyEnvEntry entry) =>
        entry.Key.Equals("SCROBBLING_LOCAL_TRACKS_ENABLED", StringComparison.OrdinalIgnoreCase) &&
        bool.TryParse(entry.Value, out var enabled) && enabled
            ? "Local scrobbling can duplicate plays if the backend or another client also scrobbles them. Review per-user scrobbling targets before enabling it."
            : null;

    private static IReadOnlyList<string> DuplicateAssignmentWarnings(LegacyEnvDocument document) =>
        document.Entries
            .Where(entry => entry.OverriddenLineNumbers is { Count: > 0 })
            .Select(entry =>
                $"{entry.Key} is assigned more than once. The last active assignment on line {entry.LineNumber} is used; " +
                $"earlier active assignment{(entry.OverriddenLineNumbers!.Count == 1 ? string.Empty : "s")} on " +
                $"line{(entry.OverriddenLineNumbers.Count == 1 ? string.Empty : "s")} " +
                $"{string.Join(", ", entry.OverriddenLineNumbers)} {(entry.OverriddenLineNumbers.Count == 1 ? "is" : "are")} ignored.")
            .ToArray();

    private static bool IsValidRuntimeValue(string key, string raw, out string error)
    {
        try
        {
            DurableRuntimeSettingsService.ValidateRawValue(key, raw);
            error = string.Empty;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or JsonException)
        {
            error = $"The value is not valid for {key}.";
            return false;
        }
    }


    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    private static bool FixedEquals(string? left, string? right)
    {
        if (left == null || right == null)
        {
            return false;
        }

        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);
        return leftBytes.Length == rightBytes.Length &&
               CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private sealed record LegacyBackendIdentityPlan(
        string? BackendType,
        string BackendInstanceId,
        string? PrincipalId,
        bool Ready);

    private sealed class PreviewState(
        LegacyEnvDocument document,
        string sessionId,
        Guid? actorUserId,
        string correlationId,
        string revision,
        DateTimeOffset expiresAt,
        bool canApply,
        IReadOnlyList<LegacyEnvPreviewItem> items,
        IReadOnlyList<LegacyProviderAccountPreview> providerAccounts,
        LegacyMediaPlan media,
        BackendSnapshot? backend)
    {
        public LegacyEnvDocument Document { get; private set; } = document;
        public LegacyMediaPlan Media { get; } = media;
        public BackendSnapshot? Backend { get; } = backend;
        public string SessionId { get; } = sessionId;
        public Guid? ActorUserId { get; } = actorUserId;
        public string CorrelationId { get; } = correlationId;
        public string Revision { get; } = revision;
        public DateTimeOffset ExpiresAt { get; } = expiresAt;
        public bool CanApply { get; } = canApply;
        public IReadOnlyList<LegacyEnvPreviewItem> Items { get; } = items;
        public IReadOnlyList<LegacyProviderAccountPreview> ProviderAccounts { get; } = providerAccounts;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public LegacyEnvMigrationApplyResult? Result { get; set; }
        public bool Reset { get; set; }
        public bool PreviouslyImported { get; init; }
        public string? SourceKind { get; init; }
        public bool Household { get; init; }
        public bool Automatic { get; init; }

        public void ClearPlaintext() =>
            Document = new LegacyEnvDocument(Document.SourceSha256, [], []);
    }
}
