using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Downloads;
using allstarr.Core.Enrichment;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

/// <summary>A song's sound as a file has it or a service offers it.</summary>
/// <param name="Format">The file's extension without the dot, or the service's codec.</param>
/// <param name="Label">What the dashboard shows, such as <c>MP3 320 kbps</c> or <c>FLAC 24-bit/96 kHz</c>.</param>
public sealed record LibraryBetterCopyQuality(string Format, string? Codec, int? BitDepth, int? SampleRate, int? Bitrate,
    bool Lossless, string Label);

/// <summary>One proposal, as the dashboard shows it.</summary>
/// <param name="State"><c>proposed</c>, <c>dismissed</c>, <c>approved</c>, <c>replacing</c>, <c>replaced</c>, <c>failed</c> or <c>restored</c>.</param>
/// <param name="Reason"><c>lossless</c>, <c>bit-depth</c> or <c>sample-rate</c>.</param>
/// <param name="Evidence">Why the copy is the same recording: <c>identity</c>, <c>isrc</c> and <c>duration</c>.</param>
/// <param name="NotReplaceableReason"><c>media-server-file</c>, <c>file-changed</c>, <c>imported-original</c> or <c>kept-file</c> when Allstarr may not swap the file.</param>
/// <param name="ApprovalFrom">Who may approve: <c>you</c>, <c>listener</c> (the person who added the song) or <c>administrator</c>.</param>
public sealed record LibraryBetterCopy(Guid Id, string State, Guid LibraryTrackId, string BackendItemId, Guid? RecordingId,
    Guid? OwnerUserId, string? OwnerName, string Title, string Artist, string? Album, string FilePath, long? DurationMilliseconds,
    LibraryBetterCopyQuality Current, LibraryBetterCopyQuality Proposed, string ProviderId, long? ProposedDurationMilliseconds,
    string Reason, string ReasonText, IReadOnlyList<string> Evidence, bool Replaceable, string? NotReplaceableReason,
    string? NotReplaceableText, string ApprovalFrom, bool CanApprove, bool CanDismiss, bool CanRestore, Guid? DecidedByUserId,
    DateTimeOffset? DecidedAt, string? Outcome, string? NewFilePath, Guid? QuarantineId, Guid? JobId, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>The person asking, on the media server they signed in with.</summary>
public sealed record LibraryBetterCopyViewer(Guid UserId, bool IsAdministrator, string Protocol, string BackendInstanceId);

/// <summary>What one approve, dismiss or restore did.</summary>
/// <param name="Code">Null when done; otherwise <c>not_found</c>, <c>not_yours</c>, <c>not_replaceable</c>, <c>state_changed</c> or <c>conflict</c>.</param>
public sealed record LibraryBetterCopyDecision(Guid Id, bool Done, string? Code, string? Error, LibraryBetterCopy? Copy);

public sealed record LibraryBetterCopyScanStatus(DateTimeOffset? LastScanAt, string? LastScanState, bool Running,
    DateTimeOffset? NextScanAt, Guid? JobId);

public sealed record LibraryBetterCopyScanResult(int Checked, int Proposed, int Reopened, int Removed);

/// <summary>
/// Better copies of the songs in the library: lossless where the file is lossy, or more bits or a higher sample rate
/// where it is lossless, from a service the song's listener (or, for the media server's own songs, the household) can
/// download from. The same recording is found through the recording's verified service identities, the matching the
/// rest of Allstarr uses; a live take, remix or edit never stands in for the original, and the length must agree within
/// a few seconds. Proposals change nothing. A song is swapped only after the listener who added it (an administrator
/// for the media server's own songs) approves it, and only where Allstarr placed the file itself: the original goes to
/// the library's holding folder, as Library → Duplicates moves copies, and can be put back.
/// </summary>
public sealed partial class LibraryBetterCopies
{
    /// <summary>
    /// Better copies are frozen for 3.0: the code stays, but the weekly scan is not scheduled, the admin routes answer
    /// 404 and the dashboard has no Library → Better copies tab. Proposals and held originals already stored stay as
    /// they are. To bring the feature back, set this to true together with <c>BETTER_COPIES_OFFERED</c> in
    /// <c>webui/src/lib/library-better-copies.ts</c>.
    /// </summary>
    public static readonly bool Offered = false;

    public const string ScanJobType = "library.better-copies.scan";
    public const string ReplaceJobType = "library.better-copies.replace";
    internal const string Category = "library-better-copies";
    internal const long DurationToleranceMilliseconds = 3000;

    internal const string Proposed = "proposed";
    internal const string Dismissed = "dismissed";
    internal const string Approved = "approved";
    internal const string Replacing = "replacing";
    internal const string Replaced = "replaced";
    internal const string Failed = "failed";
    internal const string Restored = "restored";

    private readonly IDbContextFactory<AllstarrDbContext> factory;
    private readonly DurableJobQueue jobs;
    private readonly LibraryDuplicates duplicates;
    private readonly PromotionRoots roots;
    private readonly ITrackIdentityService identities;
    private readonly ILibraryBetterCopyAudio audio;
    private readonly ILibraryBetterCopyDownloads downloads;
    private readonly ProviderDownloadWorkspaceOptions workspaces;
    private readonly IServiceScopeFactory scopes;
    private readonly IPlatformClock clock;
    private readonly IProviderRegistry? registry;
    private readonly allstarr.Core.Settings.IEffectiveProviderPolicyResolver? policies;
    private readonly ILogger<LibraryBetterCopies>? logger;
    // One scan, and one swap or restore, at a time.
    private readonly SemaphoreSlim scanning = new(1, 1);
    private readonly SemaphoreSlim swapping = new(1, 1);

    public LibraryBetterCopies(IDbContextFactory<AllstarrDbContext> factory, DurableJobQueue jobs, LibraryDuplicates duplicates,
        PromotionRoots roots, ITrackIdentityService identities, ILibraryBetterCopyAudio audio, ILibraryBetterCopyDownloads downloads,
        ProviderDownloadWorkspaceOptions workspaces, IServiceScopeFactory scopes, IPlatformClock clock, IProviderRegistry? registry = null,
        allstarr.Core.Settings.IEffectiveProviderPolicyResolver? policies = null, ILogger<LibraryBetterCopies>? logger = null)
    {
        this.factory = factory;
        this.jobs = jobs;
        this.duplicates = duplicates;
        this.roots = roots;
        this.identities = identities;
        this.audio = audio;
        this.downloads = downloads;
        this.workspaces = workspaces;
        this.scopes = scopes;
        this.clock = clock;
        this.registry = registry;
        this.policies = policies;
        this.logger = logger;
    }

    /// <summary>
    /// The proposals this person may see: their own songs', or every song's for an administrator. Open ones (proposed,
    /// approved, replacing, failed) unless <paramref name="includeClosed"/> asks for dismissed, replaced and restored too.
    /// </summary>
    public async Task<IReadOnlyList<LibraryBetterCopy>> ListAsync(LibraryBetterCopyViewer viewer, bool includeClosed, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var rows = await Visible(db, viewer).Where(item => includeClosed ||
                item.State == Proposed || item.State == Approved || item.State == Replacing || item.State == Failed)
            .ToArrayAsync(token);
        var names = await NamesAsync(db, rows, token);
        return rows.OrderBy(item => StateOrder(item.State)).ThenBy(item => item.Artist, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase).Select(item => View(item, viewer, names)).ToArray();
    }

    public async Task<LibraryBetterCopy?> GetAsync(LibraryBetterCopyViewer viewer, Guid id, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var row = await Visible(db, viewer).SingleOrDefaultAsync(item => item.Id == id, token);
        return row == null ? null : View(row, viewer, await NamesAsync(db, [row], token));
    }

    /// <summary>
    /// Approves each proposal: queues the job that downloads, checks and swaps in the better copy. Only the listener a
    /// song belongs to approves it; an administrator approves the media server's own songs. A proposal Allstarr may not
    /// swap, or one that is no longer open, is refused and says why.
    /// </summary>
    public async Task<IReadOnlyList<LibraryBetterCopyDecision>> ApproveAsync(LibraryBetterCopyViewer viewer, IReadOnlyCollection<Guid> ids,
        CancellationToken token)
    {
        var results = new List<LibraryBetterCopyDecision>();
        foreach (var id in ids.Distinct())
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var row = await Visible(db, viewer).SingleOrDefaultAsync(item => item.Id == id, token);
            if (Refuse(row, viewer, id, Proposed, Failed) is { } refused)
            {
                results.Add(refused);
                continue;
            }
            if (!row!.Replaceable)
            {
                results.Add(new(id, false, "not_replaceable", NotReplaceableText(row.NotReplaceableReason, row.FilePath), null));
                continue;
            }
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            var queued = await jobs.EnqueueInExistingTransactionAsync(db, new DurableJobEnqueueRequest<LibraryBetterCopyReplacePayload>(
                ReplaceJobType, $"better-copy:{row.Id:N}:{row.Revision}", new(row.Id), viewer.UserId, Priority: -50, MaxAttempts: 3,
                CorrelationId: Category), token);
            var now = clock.UtcNow;
            row.State = Approved;
            row.JobId = queued.JobId;
            row.DecidedByUserId = viewer.UserId;
            row.DecidedAt = now;
            row.Outcome = "Approved; waiting to download the better copy.";
            row.UpdatedAt = now;
            row.Revision++;
            db.AuditEvents.Add(Audit("better-copy.approved", viewer.UserId, row));
            try
            {
                await db.SaveChangesAsync(token);
                await transaction.CommitAsync(token);
            }
            catch (DbUpdateConcurrencyException)
            {
                results.Add(new(id, false, "state_changed", "This proposal changed while it was approved. Reload the list.", null));
                continue;
            }
            results.Add(new(id, true, null, null, View(row, viewer, await NamesAsync(db, [row], token))));
        }
        return results;
    }

    /// <summary>
    /// Turns proposals down. The song does not come back unless a service later offers a better quality than this one.
    /// </summary>
    public async Task<IReadOnlyList<LibraryBetterCopyDecision>> DismissAsync(LibraryBetterCopyViewer viewer, IReadOnlyCollection<Guid> ids,
        CancellationToken token)
    {
        var results = new List<LibraryBetterCopyDecision>();
        foreach (var id in ids.Distinct())
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var row = await Visible(db, viewer).SingleOrDefaultAsync(item => item.Id == id, token);
            if (Refuse(row, viewer, id, Proposed, Failed) is { } refused)
            {
                results.Add(refused);
                continue;
            }
            var now = clock.UtcNow;
            row!.State = Dismissed;
            row.DismissedRank = row.QualityRank;
            row.DecidedByUserId = viewer.UserId;
            row.DecidedAt = now;
            row.Outcome = "Dismissed; it comes back only if a better quality turns up.";
            row.UpdatedAt = now;
            row.Revision++;
            db.AuditEvents.Add(Audit("better-copy.dismissed", viewer.UserId, row));
            try { await db.SaveChangesAsync(token); }
            catch (DbUpdateConcurrencyException)
            {
                results.Add(new(id, false, "state_changed", "This proposal changed while it was dismissed. Reload the list.", null));
                continue;
            }
            results.Add(new(id, true, null, null, View(row, viewer, await NamesAsync(db, [row], token))));
        }
        return results;
    }

    // Why a decision cannot be made on this proposal now, or null when it can.
    private static LibraryBetterCopyDecision? Refuse(LibraryBetterCopyRecord? row, LibraryBetterCopyViewer viewer, Guid id,
        params string[] states)
    {
        if (row == null) return new(id, false, "not_found", "This proposal is not on your list.", null);
        if (!MayDecide(row, viewer))
            return new(id, false, "not_yours", row.OwnerUserId == null
                ? "Only an administrator decides on the media server's own songs."
                : "Only the listener who added this song can decide on it.", null);
        if (!states.Contains(row.State)) return new(id, false, "state_changed", StateText(row.State), null);
        return null;
    }

    // A listener's song is changed only with that listener's own word; the media server's songs belong to the household.
    internal static bool MayDecide(LibraryBetterCopyRecord row, LibraryBetterCopyViewer viewer) =>
        row.OwnerUserId is { } owner ? owner == viewer.UserId : viewer.IsAdministrator;

    private static IQueryable<LibraryBetterCopyRecord> Visible(AllstarrDbContext db, LibraryBetterCopyViewer viewer) =>
        db.LibraryBetterCopies.Where(item => item.Protocol == viewer.Protocol && item.BackendInstanceId == viewer.BackendInstanceId &&
            (viewer.IsAdministrator || item.OwnerUserId == viewer.UserId));

    private static async Task<Dictionary<Guid, string>> NamesAsync(AllstarrDbContext db, IReadOnlyCollection<LibraryBetterCopyRecord> rows,
        CancellationToken token)
    {
        var owners = rows.Select(item => item.OwnerUserId).OfType<Guid>().Distinct().ToArray();
        return owners.Length == 0 ? [] : await db.Users.AsNoTracking().Where(item => owners.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, item => item.DisplayName, token);
    }

    private static int StateOrder(string state) => state switch
    {
        Proposed => 0,
        Failed => 1,
        Approved or Replacing => 2,
        Replaced => 3,
        Restored => 4,
        _ => 5
    };

    internal static LibraryBetterCopy View(LibraryBetterCopyRecord row, LibraryBetterCopyViewer viewer, IReadOnlyDictionary<Guid, string> names)
    {
        var decide = MayDecide(row, viewer);
        var open = row.State is Proposed or Failed;
        return new(row.Id, row.State, row.LibraryTrackId, row.BackendItemId, row.CanonicalRecordingId, row.OwnerUserId,
            row.OwnerUserId is { } owner ? names.GetValueOrDefault(owner) : null, row.Title, row.Artist, row.Album, row.FilePath,
            row.DurationMilliseconds,
            Quality(row.CurrentFormat, row.CurrentCodec, row.CurrentBitDepth, row.CurrentSampleRate, row.CurrentBitrate),
            Quality(row.ProposedCodec, row.ProposedCodec, row.ProposedBitDepth, row.ProposedSampleRate, null),
            row.ProposedProviderId, row.ProposedDurationMilliseconds, row.Reason, ReasonText(row.Reason), Evidence(row.EvidenceJson),
            row.Replaceable, row.Replaceable ? null : row.NotReplaceableReason,
            row.Replaceable ? null : NotReplaceableText(row.NotReplaceableReason, row.FilePath),
            decide ? "you" : row.OwnerUserId == null ? "administrator" : "listener",
            decide && open && row.Replaceable, decide && open, decide && row.State == Replaced, row.DecidedByUserId, row.DecidedAt,
            row.Outcome, row.NewFilePath, row.QuarantineId, row.JobId, row.CreatedAt, row.UpdatedAt);
    }

    internal static LibraryBetterCopyQuality Quality(string format, string? codec, int? bitDepth, int? sampleRate, int? bitrate)
    {
        var lossless = IsLossless(codec, format);
        var name = (string.IsNullOrWhiteSpace(codec) ? format : codec).ToUpperInvariant();
        if (name.StartsWith("PCM", StringComparison.Ordinal)) name = "WAV";
        var rate = sampleRate is { } hertz ? $"{hertz / 1000d:0.#} kHz" : null;
        var label = lossless
            ? bitDepth is { } depth && rate != null ? $"{name} {depth}-bit/{rate}" : name
            : bitrate is >= 32_000 ? $"{name} {bitrate / 1000} kbps" : name;
        return new(format, codec, bitDepth, sampleRate, bitrate, lossless, label);
    }

    internal static string ReasonText(string reason) => reason switch
    {
        "lossless" => "A lossless copy of a lossy file.",
        "bit-depth" => "A copy with more bits per sample.",
        _ => "A copy with a higher sample rate."
    };

    internal static string? NotReplaceableText(string? reason, string path) => reason switch
    {
        "file-changed" => "This file changed after Allstarr placed it, so Allstarr leaves it alone. Replace it yourself if you want the better copy.",
        "imported-original" => "This file was imported from an earlier Allstarr media folder, and Allstarr keeps imported originals exactly as they are.",
        "kept-file" => "Allstarr also plays this file as a kept copy, so it does not swap it.",
        null => null,
        _ => $"This file belongs to the media server's library and Allstarr does not change it. To use the better copy, replace {path} yourself, then rescan the library."
    };

    private static string StateText(string state) => state switch
    {
        Approved or Replacing => "This better copy is already approved and on its way.",
        Replaced => "This song already has its better copy.",
        Dismissed => "This proposal was dismissed.",
        Restored => "The original was put back; this proposal is closed.",
        _ => "This proposal is no longer open."
    };

    private static IReadOnlyList<string> Evidence(string json)
    {
        try { return JsonSerializer.Deserialize<string[]>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    internal static bool IsLossless(string? codec, string format) => !string.IsNullOrWhiteSpace(codec)
        ? PromotionQuality.IsLossless(codec) || codec.Equals("wav", StringComparison.OrdinalIgnoreCase)
        : LocalCopyPreference.FormatRank("." + format) == 2;

    internal static bool IsLossy(string? codec, string format) => !string.IsNullOrWhiteSpace(codec)
        ? !IsLossless(codec, format)
        : LocalCopyPreference.FormatRank("." + format) == 0;

    /// <summary>
    /// Why the offered sound is strictly better than the file's, or null when it is not: lossless over lossy, or, both
    /// lossless, at least as many bits and as high a rate with one of them higher. Unknown facts never count as better.
    /// </summary>
    internal static string? Better(LibraryBetterCopyFacts current, string? codec, int? bitDepth, int? sampleRate)
    {
        if (string.IsNullOrWhiteSpace(codec) || !IsLossless(codec, codec)) return null;
        if (IsLossy(current.Codec, current.Format)) return "lossless";
        if (!IsLossless(current.Codec, current.Format)) return null;
        if (current.BitDepth is not { } bits || current.SampleRate is not { } rate || bitDepth is not { } offeredBits ||
            sampleRate is not { } offeredRate || offeredBits < bits || offeredRate < rate) return null;
        return offeredBits > bits ? "bit-depth" : offeredRate > rate ? "sample-rate" : null;
    }

    // Higher is better; lossless always above lossy.
    internal static int Rank(string? codec, string format, int? bitDepth, int? sampleRate, int? bitrate) => IsLossless(codec, format)
        ? 100_000 + Math.Clamp(bitDepth ?? 16, 0, 64) * 1000 + Math.Clamp(sampleRate ?? 44_100, 0, 768_000) / 100
        : Math.Clamp(bitrate ?? 0, 0, 10_000_000) / 1000;

    private AuditEventRecord Audit(string action, Guid? actor, LibraryBetterCopyRecord row, string outcome = "succeeded") => new()
    {
        Id = Guid.CreateVersion7(),
        ActorUserId = actor,
        Category = Category,
        Action = action,
        Outcome = outcome,
        CorrelationId = Category,
        SubjectType = "library-better-copy",
        SubjectId = row.Id.ToString("D"),
        DetailsJson = JsonSerializer.Serialize(new
        {
            libraryTrackId = row.LibraryTrackId,
            backendItemId = row.BackendItemId,
            providerId = row.ProposedProviderId,
            reason = row.Reason,
            quarantineId = row.QuarantineId
        }),
        CreatedAt = clock.UtcNow
    };

    private static string? Clip(string? value, int length) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Length <= length ? value : value[..length];
}

public sealed record LibraryBetterCopyReplacePayload(Guid ProposalId);
