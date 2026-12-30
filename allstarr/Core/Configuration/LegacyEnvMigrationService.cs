using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.Operations;
using allstarr.Core.Identity;
using allstarr.Core.Capabilities;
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
        IBackendPlaylistTargetResolver? playlistTargets = null,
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
