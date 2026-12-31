using System.Security.Cryptography;
using System.Text;
using allstarr.Core.Identity;
using allstarr.Core.Playlists;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Configuration;

public sealed record LegacyPlaylistResult(
    string Name,
    string SourcePlaylistId,
    string Outcome,
    bool Enabled,
    string? Reason);

public sealed partial class LegacyEnvMigrationService
{
    private const string SyncWasOffPreview =
        "Spotify playlist sync was off in version 2, so this playlist will be added paused. Resume it in Playlists when you want it to sync.";
    private const string SyncWasOff =
        "Spotify playlist sync was off in version 2, so this playlist was added paused. Resume it in Playlists when you want it to sync.";
    private const string SpotifyNotConnected =
        "The Spotify account did not pass its connection check, so this playlist was added paused. Sign in to Spotify again under Sources → Accounts, then resume the playlist.";
    private const string PluginNotice =
        "If the Jellyfin \"Spotify Import\" plugin is still installed and scheduled, it and Allstarr would both write to the same playlists. Turn the plugin's schedule off in Jellyfin.";

    private readonly IBackendPlaylistTargetResolver? _playlistTargets;

    private sealed record RerunReview(bool PreviouslyImported, bool NothingMissing);

    // Entries without a media-server playlist id go into the importing administrator's playlist of exactly that name;
    // anything else would leave a second playlist next to the one the listener already has.
    private async Task<IReadOnlyList<LegacyPlaylistHandoff>> CompletePlaylistPlanAsync(
        LegacyEnvDocument document,
        LegacyBackendIdentityPlan identity,
        BackendSnapshot? backend,
        CancellationToken cancellationToken)
    {
        var syncWasOff = OldPlaylistSyncWasOff(document);
        var lookups = new Dictionary<string, IReadOnlyList<BackendPlaylistSummary>?>(StringComparer.Ordinal);
        var listingFailed = false;
        var result = new List<LegacyPlaylistHandoff>(document.Playlists.Count);
        foreach (var item in document.Playlists)
        {
            var planned = item;
            if (planned.Action == "import_playlist_link" && string.IsNullOrWhiteSpace(planned.JellyfinTargetPlaylistId))
            {
                if (!lookups.TryGetValue(planned.Name, out var found))
                {
                    found = listingFailed ? null
                        : await FindPlaylistsByNameAsync(planned.Name, identity, cancellationToken)
                          ?? await FindPlaylistsWithImportedKeyAsync(planned.Name, document, backend, cancellationToken);
                    listingFailed |= found == null;
                    lookups[planned.Name] = found;
                }
                planned = ChooseTargetByName(planned, found);
            }
            if (syncWasOff && planned.Action == "import_playlist_link")
                planned = planned with { Reason = $"{planned.Reason} {SyncWasOffPreview}" };
            result.Add(planned);
        }
        return result;
    }

    private async Task<IReadOnlyList<BackendPlaylistSummary>?> FindPlaylistsByNameAsync(
        string name,
        LegacyBackendIdentityPlan identity,
        CancellationToken cancellationToken)
    {
        if (_playlistTargets == null || identity.BackendType == null || string.IsNullOrWhiteSpace(identity.PrincipalId))
            return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var listed = await _playlistTargets.Resolve(identity.BackendType).ListPageAsync(
                new BackendPlaylistTargetContext(identity.BackendInstanceId, identity.PrincipalId),
                name, 0, 200, deadline.Token);
            return listed.IsSuccess ? listed.Value ?? Array.Empty<BackendPlaylistSummary>() : null;
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested && error is not OutOfMemoryException)
        {
            return null;
        }
    }

    // The first import is what gives Allstarr its access to the media server, so the saved access cannot list anything
    // yet. The media-server key in the old settings can; it is stored only later, after it is confirmed to belong to an
    // administrator, and here it only reads the importing administrator's own playlists.
    private async Task<IReadOnlyList<BackendPlaylistSummary>?> FindPlaylistsWithImportedKeyAsync(
        string name,
        LegacyEnvDocument document,
        BackendSnapshot? backend,
        CancellationToken cancellationToken)
    {
        var key = document.Entries.FirstOrDefault(item => item.Key.Equals("JELLYFIN_API_KEY", StringComparison.OrdinalIgnoreCase))?.Value;
        if (_backendVerifier == null || string.IsNullOrWhiteSpace(key) ||
            backend is not { Type: "Jellyfin", ExistingServiceAccess: false } || string.IsNullOrWhiteSpace(backend.PrincipalId))
            return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            return await _backendVerifier.FindPlaylistsAsync(backend.Endpoint, backend.PrincipalId, key, name, deadline.Token);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested && error is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static LegacyPlaylistHandoff ChooseTargetByName(
        LegacyPlaylistHandoff playlist,
        IReadOnlyList<BackendPlaylistSummary>? found)
    {
        if (found == null)
            return playlist with
            {
                Action = "requires_target_selection",
                Reason = $"This entry has no media-server playlist id, and the media server's playlists could not be read to find \"{playlist.Name}\". " +
                         "Import the file again once the media server answers, or add the playlist from Playlists and choose where it goes."
            };
        var matches = found
            .Where(item => string.Equals(item.Name.Trim(), playlist.Name, StringComparison.Ordinal))
            .ToArray();
        return matches.Length switch
        {
            1 when matches[0].Writable => playlist with
            {
                JellyfinTargetPlaylistId = matches[0].BackendPlaylistId,
                Reason = $"{playlist.Reason} It goes into your existing playlist \"{matches[0].Name}\", found by its name."
            },
            1 => playlist with
            {
                Action = "requires_target_selection",
                Reason = $"Your media-server playlist \"{playlist.Name}\" cannot be changed by your account. " +
                         "Add the playlist from Playlists and choose where it goes."
            },
            0 => playlist with
            {
                Action = "requires_target_selection",
                Reason = $"This entry has no media-server playlist id, and no playlist on your media server is named exactly \"{playlist.Name}\". " +
                         "Add the playlist from Playlists and choose where it goes."
            },
            _ => playlist with
            {
                Action = "requires_target_selection",
                Reason = $"{matches.Length} playlists on your media server are named exactly \"{playlist.Name}\". " +
                         "Add the playlist from Playlists and choose which one it goes into."
            }
        };
    }

    // An install can hold more than one shared Spotify account; the links go to a working one, and to the same one each time.
    private static Task<ProviderAccountRecord?> SharedSpotifyAccountAsync(
        AllstarrDbContext db,
        CancellationToken cancellationToken) =>
        db.ProviderAccounts
            .Where(item => item.OwnerUserId == null && item.ProviderId == "spotify")
            .OrderByDescending(item => item.Enabled)
            .ThenBy(item => item.CreatedAt)
            .ThenBy(item => item.Id)
            .FirstOrDefaultAsync(cancellationToken);

    // A Spotify account the importing administrator connected themselves serves when no shared one exists.
    private static Task<ProviderAccountRecord?> OwnSpotifyAccountAsync(
        AllstarrDbContext db,
        Guid userId,
        CancellationToken cancellationToken) =>
        db.ProviderAccounts
            .Where(item => item.OwnerUserId == userId && item.ProviderId == "spotify")
            .OrderByDescending(item => item.Enabled)
            .ThenBy(item => item.Id)
            .FirstOrDefaultAsync(cancellationToken);

    private static string? PausedPlaylistReason(LegacyEnvDocument document, ProviderAccountRecord? spotifyAccount)
    {
        var reasons = new List<string>();
        if (spotifyAccount is not { Enabled: true }) reasons.Add(SpotifyNotConnected);
        if (OldPlaylistSyncWasOff(document)) reasons.Add(SyncWasOff);
        return reasons.Count == 0 ? null : string.Join(' ', reasons);
    }

    // Only an explicit "false" counts: a file without the line keeps the playlists running.
    private static bool OldPlaylistSyncWasOff(LegacyEnvDocument document) =>
        document.Entries.FirstOrDefault(item =>
            item.Key.Equals("SPOTIFY_IMPORT_ENABLED", StringComparison.OrdinalIgnoreCase)) is { } entry &&
        bool.TryParse(entry.Value.Trim(), out var enabled) && !enabled;

    private static string SavedAccountKept(string providerId)
    {
        var name = ProviderAccountNames.DefaultName(providerId) ?? providerId;
        return $"Your saved {name} account is kept as it is, so the {name} values in this file are not used.";
    }

    private async Task<RerunReview> ReviewRerunAsync(
        LegacyEnvDocument document,
        IReadOnlyList<LegacyEnvPreviewItem> items,
        IReadOnlyList<LegacyProviderAccountPreview> accounts,
        BackendSnapshot? backend,
        CancellationToken cancellationToken)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        if (!await db.LegacyEnvImports.AsNoTracking().AnyAsync(item =>
                item.SourceSha256 == document.SourceSha256 && item.SchemaVersion == MigrationSchemaVersion, cancellationToken))
            return new(false, false);
        return new(true, !await HasMissingWorkAsync(db, document, items, accounts, backend, cancellationToken));
    }

    private static IReadOnlyList<string> PreviewNotices(LegacyEnvDocument document, RerunReview rerun)
    {
        var notices = new List<string>();
        if (rerun.NothingMissing)
            notices.Add("Everything in this file is already imported. Applying it again changes nothing.");
        else if (rerun.PreviouslyImported)
            notices.Add("This file was imported before. Applying it again adds only what is still missing.");
        if (document.Playlists.Any(item => item.Action is "import_playlist_link" or "attach_schedule"))
            notices.Add(PluginNotice);
        return notices;
    }

    // The first import of a file is recorded under the file's hash. A later preview of the same file that still finds
    // something missing is recorded under the file and the state it was planned against, so it applies once.
    private async Task<(string Key, LegacyEnvMigrationApplyResult? Replay)> FindReceiptAsync(
        AllstarrDbContext db,
        PreviewState state,
        CancellationToken cancellationToken)
    {
        // An import made for the household keeps its own receipt, so an administrator's import of the same file later
        // is that file's first import and brings over what was left for them, kept files included.
        if (state.Household)
        {
            var household = HouseholdReceiptKey(state.Document.SourceSha256);
            return (household, await FindPriorResultAsync(db, household, cancellationToken, state.Document.SourceSha256));
        }
        var first = await FindPriorResultAsync(db, state.Document.SourceSha256, cancellationToken);
        if (first == null || !state.PreviouslyImported ||
            !await HasMissingWorkAsync(db, state.Document, state.Items, state.ProviderAccounts, state.Backend, cancellationToken))
            return (state.Document.SourceSha256, first);
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"rerun:{state.Document.SourceSha256}:{state.Revision}")));
        return (key, await FindPriorResultAsync(db, key, cancellationToken, state.Document.SourceSha256));
    }

    private static string HouseholdReceiptKey(string sourceSha256) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"household:{sourceSha256}")));

    private static async Task<bool> HasMissingWorkAsync(
        AllstarrDbContext db,
        LegacyEnvDocument document,
        IReadOnlyList<LegacyEnvPreviewItem> items,
        IReadOnlyList<LegacyProviderAccountPreview> accounts,
        BackendSnapshot? backend,
        CancellationToken cancellationToken)
    {
        if (items.Any(item => item.Action is "import_if_absent" or "import_for_current_user") ||
            accounts.Any(item => item.Action == "create_disabled_if_missing") ||
            document.Playlists.Any(item => item.Action is "import_playlist_link" or "attach_schedule") ||
            backend is { SavesConnection: true })
            return true;
        foreach (var entry in document.Entries.Where(item => item.Action == "import_registry"))
            foreach (var url in LegacyEnvParser.RegistryUrls(entry.Value))
                if (!await db.ExtensionRegistries.AnyAsync(item => item.RegistryUrl == url, cancellationToken))
                    return true;
        return false;
    }
}
