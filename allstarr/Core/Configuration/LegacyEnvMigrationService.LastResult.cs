using System.Text.Json;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Configuration;

/// <summary>A playlist's outcome as the import status keeps it: no source id or other value from the old file.</summary>
public sealed record LegacyPlaylistSummary(string Name, string Outcome, bool Enabled, string? Reason);

/// <summary>
/// What an applied import did, kept with its receipt so the dashboard can show it again after a restart. It holds
/// counts, check results and plain reasons only; no setting value, credential or file content.
/// </summary>
public sealed record LegacyEnvMigrationLastResult(
    int SettingsImported,
    int ProviderAccountsCreated,
    int PlaylistLinksCreated,
    int PlaylistLinksPaused,
    int SchedulesCreated,
    int MediaFilesQueued,
    bool MediaMoreThanOnePass,
    IReadOnlyList<LegacyAccountCheck> AccountChecks,
    IReadOnlyList<LegacyPlaylistSummary> PlaylistResults,
    IReadOnlyList<string> MediaNotices,
    // "upload", "file" or "environment"; null when the import did not say where its settings came from.
    string? Source,
    DateTimeOffset AppliedAt)
{
    // The stored import this result belongs to; the dashboard passes it back to acknowledge the result.
    public Guid? ImportId { get; init; }
    // The import ran by itself on the first start of version 3, before anyone opened the dashboard.
    public bool Automatic { get; init; }
    // The media-server connection in use was saved with the import (counted apart from SettingsImported).
    public bool BackendConnectionSaved { get; init; }
    // What waits for an administrator's import in the dashboard; empty when nothing does.
    public IReadOnlyList<LegacyWaitingPart> WaitingForAdministrator { get; init; } = [];
    // When an administrator marked this result as read; null until then.
    public DateTimeOffset? AcknowledgedAt { get; init; }
}

/// <summary>
/// An import before the one the dashboard shows in full, in counts only: on Subsonic an administrator's later import of
/// personal accounts would otherwise hide what the first start brought over.
/// </summary>
public sealed record LegacyEarlierImport(
    DateTimeOffset AppliedAt,
    bool Automatic,
    int SettingsImported,
    int ProviderAccountsCreated,
    int PlaylistLinksCreated);

public sealed partial class LegacyEnvMigrationService
{
    public const string UploadSource = "upload";
    // Stored next to the receipt's own fields; reading a receipt back as an apply result skips it.
    private const string SummaryProperty = "summary";
    private const string SummaryMarker = "\"" + SummaryProperty + "\"";

    private sealed record StoredSummary(bool Changed, LegacyEnvMigrationLastResult? Result,
        DateTimeOffset? AcknowledgedAt = null, Guid? AcknowledgedByUserId = null);

    private static string? KnownSourceKind(string? sourceKind) =>
        sourceKind is UploadSource or MountedLegacyEnvironment.FileSource or MountedLegacyEnvironment.EnvironmentSource
            ? sourceKind : null;

    private static LegacyEnvMigrationLastResult Summarize(LegacyEnvMigrationApplyResult result, PreviewState state, bool rerun)
    {
        // The preview never shows the value of an entry marked sensitive. The summary carries no values at all; a
        // playlist name or reason that happens to contain one is cut out the same way.
        var hidden = state.Document.Entries
            .Where(item => item.Sensitive && item.Value.Trim().Length >= 4)
            .Select(item => item.Value.Trim())
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(item => item.Length)
            .ToArray();
        string? Scrub(string? text) => text == null ? null :
            hidden.Aggregate(text, (current, value) => current.Replace(value, "[hidden]", StringComparison.Ordinal));
        return new(
            result.SettingsImported,
            result.ProviderAccountsCreated,
            result.PlaylistLinksCreated,
            result.PlaylistLinksPaused,
            result.SchedulesCreated,
            result.MediaFilesQueued,
            result.MediaMoreThanOnePass,
            result.AccountChecks.Select(item => new LegacyAccountCheck(item.ProviderId, item.Enabled, item.Reason, item.Code)).ToArray(),
            result.PlaylistResults.Select(item => new LegacyPlaylistSummary(Scrub(item.Name)!, item.Outcome, item.Enabled, Scrub(item.Reason)))
                .ToArray(),
            // A later run of the same file adds no files, so the notes about the file scan belong to the first run.
            rerun ? [] : state.Media.Notices.Distinct(StringComparer.Ordinal).ToArray(),
            state.SourceKind,
            result.AppliedAt)
        {
            Automatic = result.Automatic,
            BackendConnectionSaved = result.BackendConnectionSaved,
            WaitingForAdministrator = result.WaitingForAdministrator
        };
    }

    private static string ReceiptJson(LegacyEnvMigrationApplyResult result, LegacyEnvMigrationLastResult summary, bool changed)
    {
        var receipt = JsonSerializer.SerializeToNode(result, JsonOptions)!.AsObject();
        receipt[SummaryProperty] = JsonSerializer.SerializeToNode(new StoredSummary(changed, summary), JsonOptions);
        return receipt.ToJsonString(JsonOptions);
    }

    // An import that changed nothing does not hide the one before it. Receipts saved before summaries were kept have
    // none and are passed over, so an install imported only before then shows no last result.
    // Account checks are gathered from every import, newest first, one per service: on Subsonic the household's accounts
    // (Deezer, Spotify) are checked by the import on the first start and one listener's (Last.fm, ListenBrainz) by an
    // administrator's later import, whose result alone would leave the household accounts without their reason.
    private const int MaximumEarlierImports = 5;

    private static async Task<(LegacyEnvMigrationLastResult? Last, IReadOnlyList<LegacyAccountCheck> AccountChecks,
        IReadOnlyList<LegacyEarlierImport> Earlier)> ReadResultsAsync(
        AllstarrDbContext db,
        CancellationToken cancellationToken)
    {
        LegacyEnvMigrationLastResult? newest = null;
        LegacyEnvMigrationLastResult? last = null;
        var checks = new List<LegacyAccountCheck>();
        var changed = new List<LegacyEnvMigrationLastResult>();
        var receipts = db.LegacyEnvImports.AsNoTracking()
            .Where(item => item.ResultJson.Contains(SummaryMarker))
            .OrderByDescending(item => item.AppliedAt)
            .ThenByDescending(item => item.Id)
            .Select(item => new { item.Id, item.ResultJson })
            .AsAsyncEnumerable();
        await foreach (var receipt in receipts.WithCancellation(cancellationToken))
        {
            if (ReadSummary(receipt.ResultJson) is not { Result: { } stored } summary) continue;
            checks.AddRange(stored.AccountChecks.Where(check =>
                !checks.Any(item => item.ProviderId.Equals(check.ProviderId, StringComparison.OrdinalIgnoreCase))));
            var result = stored with { ImportId = receipt.Id, AcknowledgedAt = summary.AcknowledgedAt };
            if (summary.Changed)
            {
                last ??= result;
                changed.Add(result);
            }
            newest ??= result;
        }
        var shown = last ?? newest;
        var earlier = changed.Where(item => item.ImportId != shown?.ImportId).Take(MaximumEarlierImports)
            .Select(item => new LegacyEarlierImport(item.AppliedAt, item.Automatic, item.SettingsImported,
                item.ProviderAccountsCreated, item.PlaylistLinksCreated))
            .ToArray();
        return (shown, checks, earlier);
    }

    /// <summary>
    /// Marks an import's result as read by an administrator, so the dashboard stops pointing at it. The mark is kept
    /// with the import's own receipt; marking it again keeps the first time. Returns false when the import is unknown.
    /// </summary>
    public async Task<bool> AcknowledgeAsync(Guid importId, Guid administratorUserId, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var receipt = await db.LegacyEnvImports.SingleOrDefaultAsync(item => item.Id == importId, cancellationToken);
        if (receipt == null || ReadSummary(receipt.ResultJson) is not { } summary) return false;
        if (summary.AcknowledgedAt.HasValue) return true;
        var node = System.Text.Json.Nodes.JsonNode.Parse(receipt.ResultJson)!.AsObject();
        node[SummaryProperty] = JsonSerializer.SerializeToNode(
            summary with { AcknowledgedAt = _clock.UtcNow, AcknowledgedByUserId = administratorUserId }, JsonOptions);
        receipt.ResultJson = node.ToJsonString(JsonOptions);
        // An import that ran by itself left the guide's review step open until now.
        await OnboardingStateService.MarkLegacyReviewedAsync(db, administratorUserId, _clock.UtcNow, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    private static StoredSummary? ReadSummary(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty(SummaryProperty, out var summary) &&
                   summary.ValueKind == JsonValueKind.Object
                ? summary.Deserialize<StoredSummary>(JsonOptions)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
