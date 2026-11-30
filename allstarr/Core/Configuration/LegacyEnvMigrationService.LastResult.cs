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
    DateTimeOffset AppliedAt);

public sealed partial class LegacyEnvMigrationService
{
    public const string UploadSource = "upload";
    // Stored next to the receipt's own fields; reading a receipt back as an apply result skips it.
    private const string SummaryProperty = "summary";
    private const string SummaryMarker = "\"" + SummaryProperty + "\"";

    private sealed record StoredSummary(bool Changed, LegacyEnvMigrationLastResult? Result);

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
            result.AppliedAt);
    }

    private static string ReceiptJson(LegacyEnvMigrationApplyResult result, LegacyEnvMigrationLastResult summary, bool changed)
    {
        var receipt = JsonSerializer.SerializeToNode(result, JsonOptions)!.AsObject();
        receipt[SummaryProperty] = JsonSerializer.SerializeToNode(new StoredSummary(changed, summary), JsonOptions);
        return receipt.ToJsonString(JsonOptions);
    }

    // An import that changed nothing does not hide the one before it. Receipts saved before summaries were kept have
    // none and are passed over, so an install imported only before then shows no last result.
    private static async Task<LegacyEnvMigrationLastResult?> ReadLastResultAsync(
        AllstarrDbContext db,
        CancellationToken cancellationToken)
    {
        LegacyEnvMigrationLastResult? newest = null;
        var receipts = db.LegacyEnvImports.AsNoTracking()
            .Where(item => item.ResultJson.Contains(SummaryMarker))
            .OrderByDescending(item => item.AppliedAt)
            .ThenByDescending(item => item.Id)
            .Select(item => item.ResultJson)
            .AsAsyncEnumerable();
        await foreach (var json in receipts.WithCancellation(cancellationToken))
        {
            if (ReadSummary(json) is not { Result: { } result } stored) continue;
            if (stored.Changed) return result;
            newest ??= result;
        }
        return newest;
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
