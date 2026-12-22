using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Core.Secrets;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Configuration;

/// <summary>
/// Accounts the import on the first start left off only because their service could not be reached. They are checked
/// again and switched on once their sign-in is confirmed, together with the playlists that waited for them. An account
/// or playlist someone changed since is left as it is.
/// </summary>
public sealed partial class LegacyEnvMigrationService
{
    private static readonly HashSet<string> UnreachedCodes = new[]
    {
        LegacyAccountCheckOutcome.RateLimited, LegacyAccountCheckOutcome.TimedOut, LegacyAccountCheckOutcome.Unreachable,
        LegacyAccountCheckOutcome.NotConfirmed, LegacyAccountCheckOutcome.UnexpectedError
    }.Select(AccountCheckCode).ToHashSet(StringComparer.Ordinal);

    public async Task<bool> HasUnreachedAccountsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        return (await FindUnreachedAsync(db, cancellationToken)).Accounts.Count > 0;
    }

    public async Task RecheckUnreachedAccountsAsync(CancellationToken cancellationToken = default)
    {
        if (_accountVerifier == null) return;
        await using var reading = await _factory.CreateDbContextAsync(cancellationToken);
        var pending = (await FindUnreachedAsync(reading, cancellationToken)).Accounts;
        foreach (var account in pending)
        {
            var verification = await VerifySavedAccountAsync(account, cancellationToken);
            await SaveRecheckAsync(account, verification.Outcome, cancellationToken);
        }
    }

    // Only the first start's own import is looked at: whoever imports in the dashboard sees the result right there.
    private static async Task<(LegacyEnvImportRecord? Receipt, IReadOnlyList<ProviderAccountRecord> Accounts)> FindUnreachedAsync(
        AllstarrDbContext db, CancellationToken cancellationToken)
    {
        var receipts = await db.LegacyEnvImports.Where(item => item.ResultJson.Contains(SummaryMarker))
            .OrderBy(item => item.AppliedAt).ToListAsync(cancellationToken);
        var receipt = receipts.FirstOrDefault(item => ReadSummary(item.ResultJson)?.Result is { Automatic: true });
        if (receipt == null) return (null, []);
        var services = ReadSummary(receipt.ResultJson)!.Result!.AccountChecks
            .Where(item => !item.Enabled && item.Code != null && UnreachedCodes.Contains(item.Code))
            .Select(item => item.ProviderId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (services.Count == 0) return (receipt, []);
        var ids = ProvenanceIds(receipt, "providerAccounts");
        var accounts = await db.ProviderAccounts
            .Where(item => ids.Contains(item.Id) && !item.Enabled && item.Revision == 0 && item.SecretReferenceId != null)
            .ToListAsync(cancellationToken);
        return (receipt, accounts.Where(item => services.Contains(item.ProviderId)).ToArray());
    }

    private static Guid[] ProvenanceIds(LegacyEnvImportRecord receipt, string section)
    {
        using var provenance = JsonDocument.Parse(receipt.ProvenanceJson);
        return provenance.RootElement.TryGetProperty(section, out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().Select(item => item.GetProperty("recordId").GetGuid()).ToArray()
            : [];
    }

    private async Task<LegacyAccountVerification> VerifySavedAccountAsync(ProviderAccountRecord account, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        byte[]? credential = null;
        try
        {
            using (var lease = await _secrets.OpenAsync(account.SecretReferenceId!.Value, new SecretAccessContext(account.OwnerUserId,
                       $"provider-account:{account.ProviderId}:{account.Id:N}", AllowShared: account.OwnerUserId == null), deadline.Token))
                credential = lease.Value.ToArray();
            return await _accountVerifier!.VerifyAsync(account.ProviderId, account.Id, credential, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(LegacyAccountCheckOutcome.TimedOut, "import_deadline");
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested && error is not OutOfMemoryException)
        {
            return new(LegacyAccountCheckOutcome.UnexpectedError, error.GetType().Name);
        }
        finally
        {
            if (credential != null) CryptographicOperations.ZeroMemory(credential);
        }
    }

    private async Task SaveRecheckAsync(ProviderAccountRecord seen, LegacyAccountCheckOutcome outcome, CancellationToken cancellationToken)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var (receipt, accounts) = await FindUnreachedAsync(db, cancellationToken);
        if (receipt == null || accounts.FirstOrDefault(item => item.Id == seen.Id) is not { } account ||
            account.SecretReferenceId != seen.SecretReferenceId) return;
        var summary = ReadSummary(receipt.ResultJson)!;
        var result = summary.Result!;
        var verified = outcome == LegacyAccountCheckOutcome.Verified;
        var now = _clock.UtcNow;
        var checks = result.AccountChecks.Select(item => item.ProviderId.Equals(account.ProviderId, StringComparison.OrdinalIgnoreCase)
            ? new LegacyAccountCheck(item.ProviderId, verified, AccountCheckReason(item.ProviderId, outcome), AccountCheckCode(outcome))
            : item).ToArray();
        result = result with { AccountChecks = checks };
        if (verified)
        {
            account.Enabled = true;
            account.UpdatedAt = now;
            account.Revision++;
            var resumed = 0;
            // Playlists version 2 had switched off stay paused whatever the account's state.
            if (!result.PlaylistResults.Any(item => item.Reason?.Contains(SyncWasOff, StringComparison.Ordinal) == true))
                resumed = await ResumePlaylistsAsync(db, receipt, account.Id, now, cancellationToken);
            if (resumed > 0)
                result = result with
                {
                    PlaylistLinksPaused = Math.Max(0, result.PlaylistLinksPaused - resumed),
                    PlaylistResults = result.PlaylistResults.Select(item => item is { Outcome: "linked_paused", Reason: SpotifyNotConnected }
                        ? item with { Outcome = "linked", Enabled = true, Reason = null } : item).ToArray()
                };
            db.AuditEvents.Add(new AuditEventRecord
            {
                Id = Guid.CreateVersion7(),
                Category = "configuration-migration",
                Action = "legacy-env.account-recheck",
                Outcome = "succeeded",
                CorrelationId = "automatic-import-recheck",
                DetailsJson = JsonSerializer.Serialize(new { accountId = account.Id, account.ProviderId, playlistsResumed = resumed }, JsonOptions),
                CreatedAt = now
            });
            _logger?.LogInformation("The imported {ProviderId} account answered its connection check and is switched on; {Playlists} playlists sync again",
                account.ProviderId, resumed);
        }
        var receiptJson = JsonNode.Parse(receipt.ResultJson)!.AsObject();
        receiptJson[SummaryProperty] = JsonSerializer.SerializeToNode(summary with { Result = result }, JsonOptions);
        receipt.ResultJson = receiptJson.ToJsonString(JsonOptions);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<int> ResumePlaylistsAsync(AllstarrDbContext db, LegacyEnvImportRecord receipt, Guid accountId,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var ids = ProvenanceIds(receipt, "playlistLinks");
        var links = await db.PlaylistLinks.Where(item => ids.Contains(item.Id) && item.ProviderAccountId == accountId &&
            !item.Enabled && item.Revision == 1).OrderBy(item => item.Id).ToListAsync(cancellationToken);
        var scheduleIds = links.Where(item => item.ScheduleId.HasValue).Select(item => item.ScheduleId!.Value).ToArray();
        var schedules = await db.JobSchedules.Where(item => scheduleIds.Contains(item.Id)).ToDictionaryAsync(item => item.Id, cancellationToken);
        var position = 0;
        foreach (var link in links)
        {
            link.Enabled = true;
            link.UpdatedAt = now;
            link.Revision++;
            if (link.ScheduleId is not { } scheduleId || !schedules.TryGetValue(scheduleId, out var schedule)) continue;
            schedule.Enabled = true;
            schedule.NextRunAt = now + FirstSyncSpacing * position++;
            schedule.UpdatedAt = now;
            schedule.Revision++;
        }
        return links.Count;
    }
}
