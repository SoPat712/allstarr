using allstarr.Core.Capabilities;
using allstarr.Core.Providers;
using allstarr.Core.Operations;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Health;

public sealed record ProblemDiskSample(string Filesystem, string[] Roots, long? FreeBytes, long? TotalBytes);

public interface IProblemDiskSampler
{
    IReadOnlyList<ProblemDiskSample> Sample();
}

public sealed class ProblemDiskSampler(StorageOptions storage, IConfiguration configuration) : IProblemDiskSampler
{
    public IReadOnlyList<ProblemDiskSample> Sample()
    {
        var roots = new Dictionary<string, string?>
        {
            ["database"] = storage.DataDirectory,
            ["cache"] = configuration["Cache:MediaDirectory"],
            ["kept"] = configuration["Library:KeptPath"],
            ["downloads"] = configuration["Library:DownloadPath"],
            ["staging"] = configuration["Downloads:Workspace:RootPath"]
        };
        var samples = new List<ProblemDiskSample>();
        var drives = DriveInfo.GetDrives().OrderByDescending(drive => drive.Name.Length).ToArray();
        var mounts = OperatingSystem.IsLinux() && File.Exists("/proc/self/mountinfo")
            ? File.ReadAllLines("/proc/self/mountinfo").Select(line => line.Split(' ')).Where(parts => parts.Length > 5)
                .Select(parts => (Device: parts[2], Path: parts[4].Replace("\\040", " ").Replace("\\134", "\\")))
                .OrderByDescending(mount => mount.Path.Length).ToArray() : [];
        foreach (var (label, path) in roots)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            try
            {
                var full = Path.GetFullPath(path);
                if (!Directory.Exists(full)) { samples.Add(new(label, [label], null, null)); continue; }
                var drive = drives.FirstOrDefault(item => Contains(item.Name, full));
                var mount = mounts.FirstOrDefault(item => Contains(item.Path, full));
                var key = mount.Device ?? drive?.Name ?? label;
                if (drive == null || !drive.IsReady) { samples.Add(new(key, [label], null, null)); continue; }
                samples.Add(new(key, [label], drive.AvailableFreeSpace, drive.TotalSize));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                samples.Add(new(label, [label], null, null));
            }
        }
        return Group(samples);
    }

    internal static IReadOnlyList<ProblemDiskSample> Group(IEnumerable<ProblemDiskSample> samples) => samples
        .GroupBy(sample => sample.Filesystem, StringComparer.Ordinal).Select(group => new ProblemDiskSample(group.Key,
            group.SelectMany(item => item.Roots).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            group.Any(item => item.FreeBytes == null) ? null : group.Min(item => item.FreeBytes),
            group.Any(item => item.TotalBytes == null) ? null : group.Min(item => item.TotalBytes))).ToArray();

    private static bool Contains(string root, string path) => root == "/" || path == root.TrimEnd(Path.DirectorySeparatorChar) ||
        path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal);
}

public sealed class ProblemAlertMonitor(IDbContextFactory<AllstarrDbContext> factory, ProblemAlertService alerts,
    ProviderRuntimeHealth health, ProviderStatusManager statuses, IProblemDiskSampler disks, IPlatformClock clock,
    ILogger<ProblemAlertMonitor> logger, PlatformReadinessService? readiness = null) : BackgroundService
{
    private readonly DateTimeOffset _startedAt = clock.UtcNow;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        do
        {
            try { await SampleAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception) { logger.LogWarning("Problem alert observations are temporarily unavailable."); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task SampleAsync(CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var isNew = await alerts.NewEvidenceAsync(db, token);
        Task ObserveAsync(ProblemAlertEvidence evidence) => isNew(evidence) ? alerts.ObserveAsync(evidence, token) : Task.CompletedTask;
        if (readiness != null && clock.UtcNow >= _startedAt.AddMinutes(1) &&
            ReadinessEvidence(await readiness.CheckAsync(token), clock.UtcNow) is { } readinessEvidence)
            await ObserveAsync(readinessEvidence);
        var accounts = await db.ProviderAccounts.AsNoTracking().Where(item => item.Enabled).ToDictionaryAsync(item => item.Id, token);
        var observations = health.Snapshot().Where(item => statuses.IsAlertObservationEnabled(item.Key) &&
            (item.Key.ProviderAccountId is not { } id || accounts.TryGetValue(id, out var account) && account.Revision == item.Value.AccountRevision)).ToArray();
        var currentByKey = observations.ToDictionary(item => item.Key, item => item.Value);
        var recoveryBlocked = observations.Where(item => ProviderEvidence(Resource(item.Key), null,
                item.Value with { ReauthenticationRequired = false })?.Kind == "source-failure")
            .Select(item => Resource(item.Key)).ToHashSet(StringComparer.Ordinal);
        var samples = observations.SelectMany(item => health.AlertSamples(item.Key, item.Value.AccountRevision).Append(item.Value)
                .DistinctBy(sample => sample.ObservedAt).Select(sample => (Key: item.Key, Sample: sample)))
            .OrderBy(item => item.Sample.ObservedAt);
        foreach (var (key, sample) in samples)
        {
            var owner = key.ProviderAccountId is { } id ? accounts[id].OwnerUserId : null;
            var resource = Resource(key);
            var currentTime = ReferenceEquals(currentByKey[key], sample) ? clock.UtcNow : (DateTimeOffset?)null;
            if (ProviderEvidence(resource, owner, sample, currentTime) is { } evidence &&
                // A source used without an account has no sign-in to prove; its answers are all there is to go by.
                (evidence.Active || key.ProviderAccountId == null || statuses.CanProveAccountAuthentication(key)))
                await ObserveAsync(evidence);
            if (sample.ReauthenticationRequired && ProviderEvidence(resource, owner,
                    sample with { ReauthenticationRequired = false }, currentTime) is { Kind: "source-failure" } failure)
                await ObserveAsync(failure);
            if (sample.Health == ProviderHealthState.Healthy && !ProviderRuntimeStatus.IsNeutralReason(sample.ReasonCode) && !recoveryBlocked.Contains(resource))
                await ObserveAsync(new("source-failure", resource, owner, false, "warning", sample.ObservedAt, RecoverAfter: 2));
        }
        await RetireAsync(db, token);
        if (health.AppleDownloadSnapshot is { } apple && health.AppleDownloadObservedAt is { } appleAt &&
            apple.State is Services.AppleMusic.AppleDownloadEndpointState.Available or Services.AppleMusic.AppleDownloadEndpointState.NeedsAuthentication)
            await ObserveAsync(new("provider-login", ProviderIds.AppleDownload, null,
                apple.State == Services.AppleMusic.AppleDownloadEndpointState.NeedsAuthentication, "warning", appleAt));
        var thresholds = ProblemAlertService.ParseThresholds(await db.ProblemAlertConfigurations.AsNoTracking().SingleOrDefaultAsync(token));
        foreach (var sample in disks.Sample())
        {
            var open = await db.ProblemIncidents.AsNoTracking().AnyAsync(item => item.Kind == "disk-space" &&
                item.Resource == sample.Filesystem && item.State == "open", token);
            if (DiskEvidence(sample.Filesystem, sample.FreeBytes, sample.TotalBytes, thresholds, clock.UtcNow, open) is { } evidence)
                await ObserveAsync(evidence with { Detail = new(sample.Roots, sample.FreeBytes, sample.TotalBytes) });
        }
    }

    /// <summary>
    /// Closes the alerts of accounts and extensions nobody uses any more. Nothing asks them for anything again, so no
    /// answer of theirs could.
    /// </summary>
    private async Task RetireAsync(AllstarrDbContext db, CancellationToken token)
    {
        var open = await db.ProblemIncidents.AsNoTracking().Where(item => item.State == "open" &&
            (item.Kind == "provider-login" || item.Kind == "source-failure")).Select(item => item.Resource).Distinct().ToArrayAsync(token);
        if (open.Length == 0) return;
        var ids = open.Select(item => Guid.TryParseExact(item, "N", out var id) ? id : (Guid?)null).OfType<Guid>().ToArray();
        var kept = await db.ProviderAccounts.AsNoTracking().Where(item => ids.Contains(item.Id) && item.Enabled).ToArrayAsync(token);
        var leftovers = await Extensions.ExtensionAccountLeftovers.FindAsync(db, kept, token);
        var states = await db.ExtensionPackages.AsNoTracking().Where(item => open.Contains(item.ExtensionId))
            .Select(item => new { item.ExtensionId, item.State }).ToArrayAsync(token);
        var uninstalled = states.GroupBy(item => item.ExtensionId, StringComparer.Ordinal)
            .Where(group => group.All(item => item.State is ExtensionPackageState.Uninstalled or ExtensionPackageState.RolledBack))
            .Select(group => group.Key);
        var gone = ids.Where(id => leftovers.ContainsKey(id) || kept.All(item => item.Id != id)).Select(id => id.ToString("N"))
            .Concat(uninstalled).ToArray();
        if (gone.Length > 0) await alerts.RetireAsync(gone, token);
    }

    private static string Resource(ProviderRuntimeStatusKey key) => key.ProviderAccountId?.ToString("N") ?? key.Provider;

    public static ProblemAlertEvidence? ReadinessEvidence(PlatformReadinessSnapshot snapshot, DateTimeOffset observedAt)
    {
        if (snapshot.Ready) return new("health-check", "readiness", null, false, "warning", observedAt, RecoverAfter: 2);
        var failures = snapshot.Components.Where(component => component.Required && component.State != "ready").ToArray();
        if (failures.Length == 0 || failures.All(component => component.State is "initializing" or "unknown" ||
            component.ErrorCode is "required_directory_space_low" or "required_directory_space_unknown")) return null;
        return new("health-check", "readiness", null, true, "warning", observedAt, OpenAfter: 2, RecoverAfter: 2);
    }

    public static ProblemAlertEvidence? ProviderEvidence(string resource, Guid? owner, ProviderHealthObservation sample, DateTimeOffset? now = null)
    {
        if (ProviderRuntimeStatus.IsNeutralReason(sample.ReasonCode)) return null;
        if (sample.ReauthenticationRequired)
            return new("provider-login", resource, owner, true, "warning", sample.SignInCheckedAt ?? sample.ObservedAt);
        if (sample.Health == ProviderHealthState.Healthy)
            return new("provider-login", resource, owner, false, "warning", sample.ObservedAt);
        if (sample.Health != ProviderHealthState.Degraded) return null;
        if (sample.ReasonCode is "unauthorized" or "account-needs-reauthentication" or "authentication-required" or "apple-download-sign-in-required")
            return new("provider-login", resource, owner, true, "warning", sample.ObservedAt);
        if (sample.ReasonCode is not ("timeout" or "transient-failure" or "permanent-failure" or "probe_failed" or
            "service_unavailable" or "unreachable" or "sidecar_unreachable" or "sidecar_timeout")) return null;
        var sustainedPause = now.HasValue && sample.PausedAt?.AddMinutes(10) <= now && sample.RetryAfter > now;
        return new("source-failure", resource, owner, true, "warning", sustainedPause ? now!.Value : sample.ObservedAt,
            OpenAfter: sustainedPause ? 1 : 3, RecoverAfter: 2);
    }

    public static ProblemAlertEvidence? DiskEvidence(string filesystem, long? free, long? total,
        ProblemAlertThresholds thresholds, DateTimeOffset observedAt, bool open)
    {
        if (free == null || total is null or <= 0 || free < 0 || free > total) return null;
        var percent = 100d * free.Value / total.Value;
        var critical = free < thresholds.CriticalBytes || percent < thresholds.CriticalPercent;
        var warning = free < thresholds.WarningBytes + (open ? thresholds.HysteresisBytes : 0) ||
            percent < thresholds.WarningPercent + (open ? thresholds.HysteresisPercent : 0);
        return new("disk-space", filesystem, null, critical || warning, critical ? "critical" : "warning", observedAt,
            OpenAfter: critical ? 1 : 2, RecoverAfter: 2);
    }
}
