using System.Data;
using System.Text.Json;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Providers.Extensions;

/// <summary>
/// What became of a staged version that an extension wants to update itself to: either it's approved and
/// <paramref name="Running"/> is marked as trying it, or <paramref name="Asks"/> says what an administrator has to review.
/// </summary>
internal sealed record ExtensionUpdateStart(ExtensionPackageRecord Running, ExtensionPackageRecord Update, IReadOnlyList<string> Asks);

// Extensions that update themselves: the switches, the version being tried, and what became of it. The download, the
// checks and the activation are the ones every update takes; only the review is skipped, and only when there is nothing
// in it that isn't approved for the running version already.
public sealed partial class ExtensionControlPlaneService
{
    public const string UpdateNewExtensionsKey = "Extensions:UpdateNewExtensions";
    // What an extension's own update came to, as Activity shows it to every administrator: nobody was there when it happened.
    public const string UpdateActivityCategory = "extension-update";
    public const string UpdateInstalled = "installed";
    public const string UpdateNeedsReview = "needs-review";
    public const string UpdateFailed = "failed";
    private const string UpdateStartedEvent = "update.started";
    private const string UpdateCorrelation = "extension-own-update";

    /// <summary>Whether an extension that is installed from a catalog from now on updates itself.</summary>
    public async Task<bool> UpdatesNewExtensionsAsync(CancellationToken cancellationToken = default) =>
        _settings != null && (bool)(await _settings.GetAsync(UpdateNewExtensionsKey, cancellationToken)).Value;

    public async Task SetUpdatesNewExtensionsAsync(bool enabled, Guid? actorUserId, CancellationToken cancellationToken = default)
    {
        if (_settings == null) throw new InvalidOperationException("Settings are unavailable.");
        var current = await _settings.GetAsync(UpdateNewExtensionsKey, cancellationToken);
        if ((bool)current.Value == enabled) return;
        await _settings.ApplyBatchAsync([new(UpdateNewExtensionsKey, enabled ? "true" : "false", current.Revision)],
            "admin-ui", actorUserId, cancellationToken);
    }

    public async Task<ExtensionPackageRecord> SetUpdatesItselfAsync(
        Guid packageId, bool enabled, long expectedRevision, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var package = await db.ExtensionPackages.SingleOrDefaultAsync(item => item.Id == packageId, cancellationToken)
                      ?? throw new KeyNotFoundException("Extension package not found.");
        if (package.Revision != expectedRevision)
            throw new DbUpdateConcurrencyException("The extension package changed before this update.");
        if (package.State is not (ExtensionPackageState.Active or ExtensionPackageState.Disabled))
            throw new InvalidOperationException("Only an installed extension can update itself.");
        if (enabled && package.RegistryId == null)
            throw new InvalidOperationException($"{package.DisplayName} didn't come from a catalog, so there's nowhere to look for a newer version.");
        if (package.UpdatesItself == enabled) return package;
        package.UpdatesItself = enabled;
        package.Revision++;
        await AddLogAsync(db, package, "information", enabled ? "update.switched-on" : "update.switched-off",
            enabled ? "The extension updates itself from now on." : "The extension no longer updates itself.",
            UpdateCorrelation, _clock.UtcNow);
        await db.SaveChangesAsync(cancellationToken);
        return package;
    }

    /// <summary>The running extensions that update themselves and still have their catalog turned on.</summary>
    internal async Task<IReadOnlyList<(ExtensionPackageRecord Package, ExtensionRegistryRecord Catalog)>> SelfUpdatingAsync(
        string? extensionId, CancellationToken cancellationToken)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var rows = await (from package in db.ExtensionPackages.AsNoTracking()
                          join catalog in db.ExtensionRegistries.AsNoTracking() on package.RegistryId equals catalog.Id
                          where package.UpdatesItself && package.State == ExtensionPackageState.Active && catalog.Enabled &&
                                (extensionId == null || package.ExtensionId == extensionId)
                          orderby package.ExtensionId
                          select new { package, catalog }).ToListAsync(cancellationToken);
        return rows.Select(item => (item.package, item.catalog)).ToArray();
    }

    /// <summary>
    /// Whether a running extension may take this version now: it's newer, it isn't held, and neither that version nor a
    /// step back is already waiting for an administrator.
    /// </summary>
    internal async Task<bool> MayTakeAsync(ExtensionPackageRecord running, string version, CancellationToken cancellationToken)
    {
        if (!IsNewerVersion(version, running.Version) || IsHeld(version, running.HeldVersion)) return false;
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        return !await db.ExtensionPackages.AnyAsync(item => item.ExtensionId == running.ExtensionId && item.ActivatedAt == null &&
            (item.State == ExtensionPackageState.Staged || item.State == ExtensionPackageState.ReviewRequired ||
             item.State == ExtensionPackageState.Failed) &&
            (item.Version == version || item.HeldVersion != null), cancellationToken);
    }

    /// <summary>
    /// Marks the version as being tried, so it's never tried twice whatever happens next, and carries the approvals over.
    /// When it asks for anything the running version isn't approved for, nothing is marked and it waits for its review.
    /// </summary>
    internal async Task<ExtensionUpdateStart> StartUpdateAsync(Guid runningId, Guid updateId, Guid operationId, CancellationToken cancellationToken)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var running = await db.ExtensionPackages.SingleAsync(item => item.Id == runningId, cancellationToken);
        var update = await db.ExtensionPackages.SingleAsync(item => item.Id == updateId, cancellationToken);
        if (running is not { State: ExtensionPackageState.Active, UpdatesItself: true } || running.RegistryId != update.RegistryId ||
            update.State is not (ExtensionPackageState.Staged or ExtensionPackageState.ReviewRequired))
            throw new DbUpdateConcurrencyException("The extension changed before its update.");
        var now = _clock.UtcNow;
        // Earlier versions that were waiting for the same review give way to this one.
        var older = (await db.ExtensionPackages.Where(item => item.Id != update.Id && item.ExtensionId == update.ExtensionId &&
            item.RegistryId == update.RegistryId && item.ActivatedAt == null && item.HeldVersion == null &&
            (item.State == ExtensionPackageState.Staged || item.State == ExtensionPackageState.ReviewRequired)).ToListAsync(cancellationToken))
            .Where(item => !IsNewerVersion(item.Version, update.Version)).ToArray();
        foreach (var item in older) await RetireSupersededPackageAsync(db, item, now);

        var approvals = await db.ExtensionPermissionReviews.AsNoTracking()
            .Where(item => item.ExtensionPackageId == running.Id).ToListAsync(cancellationToken);
        var earlier = await db.ExtensionPackages.AsNoTracking().Where(item => item.ExtensionId == update.ExtensionId && item.Id != update.Id)
            .Select(item => item.ManifestJson).ToListAsync(cancellationToken);
        var asks = NewRequests(ExtensionSdkV1.ParseManifest(running.ManifestJson), ExtensionSdkV1.ParseManifest(update.ManifestJson), approvals, earlier);
        if (asks.Count > 0)
            AddUpdateActivity(db, operationId, update, UpdateNeedsReview, $"{update.DisplayName} {update.Version} needs your review before it can replace version {running.Version}. It asks for {Joined(asks)}.", now);
        else
        {
            await CopyDecisionsAsync(db, update, approvals, cancellationToken);
            running.HeldVersion = update.Version;
            running.HeldVersionFailed = true;
            running.Revision++;
            await AddLogAsync(db, update, "information", UpdateStartedEvent,
                $"Updating by itself from version {running.Version} to {update.Version}.", UpdateCorrelation, now);
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        foreach (var item in older) await CleanupSupersededPackageAsync(item, CancellationToken.None);
        return new(running, update, asks);
    }

    /// <summary>
    /// Takes a try back that never reached the new version, so the same version can be tried later. False when the new
    /// version had already taken over.
    /// </summary>
    internal async Task<bool> ForgetUpdateAsync(ExtensionPackageRecord before, Guid updateId)
    {
        await using var db = await _factory.CreateDbContextAsync(CancellationToken.None);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, CancellationToken.None);
        var update = await db.ExtensionPackages.SingleAsync(item => item.Id == updateId);
        if (update.ActivatedAt != null) return false;
        var running = await db.ExtensionPackages.SingleAsync(item => item.Id == before.Id);
        if (running.HeldVersion == update.Version && running.HeldVersionFailed)
        {
            running.HeldVersion = before.HeldVersion;
            running.HeldVersionFailed = before.HeldVersionFailed;
            running.Revision++;
        }
        if (update.State != ExtensionPackageState.Uninstalled) await RetireSupersededPackageAsync(db, update, _clock.UtcNow);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        await CleanupSupersededPackageAsync(update, CancellationToken.None);
        return true;
    }

    /// <summary>
    /// Holds a version that didn't work until a newer one appears, clears what was downloaded of it, and writes the one
    /// line administrators see. <paramref name="reason"/> finishes the sentence "Version 2.0.0 of Name …".
    /// </summary>
    internal async Task FailUpdateAsync(string extensionId, string version, string reason, Guid operationId)
    {
        await using var db = await _factory.CreateDbContextAsync(CancellationToken.None);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, CancellationToken.None);
        var running = await db.ExtensionPackages.Where(item => item.ExtensionId == extensionId &&
                (item.State == ExtensionPackageState.Active || item.State == ExtensionPackageState.Disabled))
            .OrderByDescending(item => item.ActivatedAt).FirstOrDefaultAsync();
        if (running == null) return;
        var now = _clock.UtcNow;
        var leftovers = await db.ExtensionPackages.Where(item => item.ExtensionId == extensionId && item.Version == version &&
            item.ActivatedAt == null && item.State != ExtensionPackageState.Uninstalled).ToListAsync();
        foreach (var item in leftovers) await RetireSupersededPackageAsync(db, item, now);
        // Only when putting the earlier version back didn't work either is the failing one still in place.
        var stays = running.Version != version;
        if (stays && (running.HeldVersion != version || !running.HeldVersionFailed))
        {
            running.HeldVersion = version;
            running.HeldVersionFailed = true;
            running.Revision++;
        }
        AddUpdateActivity(db, operationId, running, UpdateFailed, $"Version {version} of {running.DisplayName} {reason} " +
            (stays
                ? $"It stays on version {running.Version}, and Allstarr won't try version {version} again."
                : "The version before it couldn't be put back either. Open the extension to install it again."), now);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        foreach (var item in leftovers) await CleanupSupersededPackageAsync(item, CancellationToken.None);
    }

    /// <summary>The version whose own update stopped halfway, when the server went away in the middle of it.</summary>
    internal async Task<string?> UnfinishedUpdateAsync(ExtensionPackageRecord running, CancellationToken cancellationToken)
    {
        if (!running.HeldVersionFailed) return null;
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        return await db.ExtensionPackages.Where(item => item.ExtensionId == running.ExtensionId && item.Version == running.HeldVersion &&
                (item.State == ExtensionPackageState.Staged || item.State == ExtensionPackageState.Failed) && item.ActivatedAt == null &&
                db.ExtensionLogs.Any(log => log.ExtensionPackageId == item.Id && log.EventCode == UpdateStartedEvent))
            .Select(item => item.Version).FirstOrDefaultAsync(cancellationToken);
    }

    internal async Task RecordUpdateAsync(ExtensionPackageRecord update, string previousVersion, Guid operationId)
    {
        await using var db = await _factory.CreateDbContextAsync(CancellationToken.None);
        AddUpdateActivity(db, operationId, update, UpdateInstalled,
            $"{update.DisplayName} updated itself from version {previousVersion} to {update.Version}.", _clock.UtcNow);
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Stages the version that ran before a failed update, with the decisions it had, ready to be put back.
    /// </summary>
    internal async Task<ExtensionPackageRecord> StageComeBackAsync(ExtensionPackageRecord failing, CancellationToken cancellationToken)
    {
        var staged = await StageGoingBackAsync(failing.Id, failing.Revision, cancellationToken);
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var package = await db.ExtensionPackages.SingleAsync(item => item.Id == staged.Id, cancellationToken);
        var decisions = await (from review in db.ExtensionPermissionReviews.AsNoTracking()
                               join kept in db.ExtensionPackages on review.ExtensionPackageId equals kept.Id
                               where kept.ExtensionId == package.ExtensionId && kept.KeptAt != null
                               select review).ToListAsync(cancellationToken);
        await CopyDecisionsAsync(db, package, decisions, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return package;
    }

    /// <summary>
    /// The waiting versions, of those given, that ask for nothing the version they replace wasn't approved for. A list
    /// of updates says so, instead of calling every update that waits for its review "new access".
    /// </summary>
    public async Task<IReadOnlySet<Guid>> AskingNothingNewAsync(IReadOnlyCollection<ExtensionPackageRecord> packages,
        CancellationToken cancellationToken = default)
    {
        var waiting = packages.Where(item => item.State == ExtensionPackageState.ReviewRequired && item.PreviousPackageId.HasValue &&
            !IsGoingBack(item)).ToArray();
        var nothingNew = new HashSet<Guid>();
        if (waiting.Length == 0) return nothingNew;
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var replaced = waiting.Select(item => item.PreviousPackageId!.Value).Distinct().ToArray();
        var manifests = await db.ExtensionPackages.AsNoTracking().Where(item => replaced.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, item => item.ManifestJson, cancellationToken);
        var extensions = waiting.Select(item => item.ExtensionId).Distinct().ToArray();
        var versions = (await db.ExtensionPackages.AsNoTracking().Where(item => extensions.Contains(item.ExtensionId))
            .Select(item => new { item.Id, item.ExtensionId, item.ManifestJson }).ToListAsync(cancellationToken)).ToLookup(item => item.ExtensionId);
        var approvals = (await db.ExtensionPermissionReviews.AsNoTracking()
            .Where(item => replaced.Contains(item.ExtensionPackageId)).ToListAsync(cancellationToken))
            .ToLookup(item => item.ExtensionPackageId);
        foreach (var item in waiting)
        {
            if (!manifests.TryGetValue(item.PreviousPackageId!.Value, out var before)) continue;
            // A manifest that can't be read says nothing either way, so the update keeps its warning.
            try
            {
                if (NewRequests(ExtensionSdkV1.ParseManifest(before), ExtensionSdkV1.ParseManifest(item.ManifestJson),
                        approvals[item.PreviousPackageId.Value],
                        versions[item.ExtensionId].Where(version => version.Id != item.Id).Select(version => version.ManifestJson)).Count == 0)
                    nothingNew.Add(item.Id);
            }
            catch (ExtensionSdkValidationException) { }
        }
        return nothingNew;
    }

    /// <summary>
    /// What a version asks for that the running one isn't approved for, as an administrator would read it. An address has
    /// to be the very same one: a wildcard that happens to cover it was approved for something else. What an account saved
    /// stays when a version stops asking for it, so a secret setting counts as one whichever version declared it.
    /// </summary>
    internal static IReadOnlyList<string> NewRequests(ExtensionSdkManifest running, ExtensionSdkManifest update,
        IEnumerable<ExtensionPermissionReviewRecord> decisions, IEnumerable<string> earlierManifests)
    {
        var approved = decisions.Where(item => item.Decision == ExtensionPermissionDecision.Approved)
            .Select(item => (item.PermissionKind, item.PermissionValue)).ToHashSet();
        var asks = update.Permissions
            .Where(item => !approved.Contains((item.Kind.ToString().ToLowerInvariant(), item.Value)))
            .Select(item => item.Kind switch
            {
                ExtensionPermissionKind.Network => $"access to {item.Value.Replace("https://", "", StringComparison.OrdinalIgnoreCase).TrimEnd('/')}",
                ExtensionPermissionKind.Secret => $"the saved “{item.Value}” setting",
                _ => item.Value == "*" ? "its own cache" : $"its own cache for “{item.Value}”"
            }).ToList();
        // A setting that holds a credential reaches the extension without a permission of its own, and so does a sign-in.
        var credentials = (running.Settings ?? []).Where(item => item.Sensitive).Select(item => item.Key)
            .Concat(update.Permissions.Where(item => item.Kind == ExtensionPermissionKind.Secret).Select(item => item.Value)).ToHashSet(StringComparer.Ordinal);
        asks.AddRange((update.Settings ?? []).Where(item => item.Sensitive && !credentials.Contains(item.Key))
            .Select(item => $"the “{item.Label}” setting"));
        // Declared as ordinary text or with another way of running, a script could read the value it only had a stand-in for.
        var secrets = earlierManifests.SelectMany(SecretSettings).Concat((running.Settings ?? []).Where(item => item.Sensitive).Select(item => item.Key))
            .ToHashSet(StringComparer.Ordinal);
        asks.AddRange((update.Settings ?? []).Where(item => !item.Sensitive && secrets.Contains(item.Key))
            .Select(item => $"the “{item.Label}” setting in plain text"));
        if (update.Compatibility != running.Compatibility) asks.Add("a different way to run its script");
        if (update.SignedSession is { } session &&
            (running.SignedSession is not { } current || !session.IsSameSignIn(current)))
            asks.Add($"a sign-in at {session.BaseUrl.Host}");
        var uses = running.Capabilities.Select(item => item.Kind).ToHashSet();
        asks.AddRange(update.Capabilities.Where(item => !uses.Contains(item.Kind))
            .Select(item => $"a new use ({item.Kind.ToString().ToLowerInvariant()})"));
        return asks;
    }

    private static IEnumerable<string> SecretSettings(string manifest)
    {
        try { return (ExtensionSdkV1.ParseManifest(manifest).Settings ?? []).Where(item => item.Sensitive).Select(item => item.Key).ToArray(); }
        // A version this Allstarr can't read any more never ran on it either.
        catch (ExtensionSdkValidationException) { return []; }
    }

    private async Task CopyDecisionsAsync(AllstarrDbContext db, ExtensionPackageRecord package,
        IReadOnlyCollection<ExtensionPermissionReviewRecord> decisions, CancellationToken cancellationToken)
    {
        var reviews = await db.ExtensionPermissionReviews.Where(item => item.ExtensionPackageId == package.Id).ToListAsync(cancellationToken);
        foreach (var review in reviews)
        {
            var source = decisions.Single(item => item.PermissionKind == review.PermissionKind && item.PermissionValue == review.PermissionValue);
            review.Decision = source.Decision;
            review.ReviewedByUserId = source.ReviewedByUserId;
            review.ReviewedAt = source.ReviewedAt;
            review.Revision++;
        }
        package.State = ExtensionPackageState.Staged;
        package.ReviewedAt = reviews.Max(item => item.ReviewedAt);
        package.Revision++;
    }

    // One job writes one of these at most, however often it runs: its id is the event's.
    private static void AddUpdateActivity(AllstarrDbContext db, Guid operationId, ExtensionPackageRecord package, string outcome,
        string message, DateTimeOffset now)
    {
        if (db.AuditEvents.Any(item => item.Id == operationId)) return;
        db.AuditEvents.Add(new AuditEventRecord
        {
            Id = operationId,
            Category = UpdateActivityCategory,
            Action = outcome,
            Outcome = outcome,
            CorrelationId = operationId.ToString("N"),
            SubjectType = "extension",
            SubjectId = package.ExtensionId,
            DetailsJson = JsonSerializer.Serialize(new { providerId = package.ExtensionId, message = SanitizeExtensionDiagnostic(message) }),
            CreatedAt = now
        });
    }

    private static string Joined(IReadOnlyList<string> items) =>
        items.Count == 1 ? items[0] : $"{string.Join(", ", items.Take(items.Count - 1))} and {items[^1]}";
}
