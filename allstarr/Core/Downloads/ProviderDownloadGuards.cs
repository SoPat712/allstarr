using allstarr.Core.Operations;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Downloads;

/// <summary>A service account whose downloads are stopped because it now delivers less than it did, and why.</summary>
public sealed class ProviderDownloadGuardRecord
{
    public string PacingKey { get; set; } = string.Empty;
    public string ProviderId { get; set; } = string.Empty;
    public Guid? ProviderAccountId { get; set; }
    public long? AccountRevision { get; set; }
    public string Reason { get; set; } = string.Empty;
    public DateTimeOffset StoppedAt { get; set; }
}

public static class ProviderDownloadGuardPersistence
{
    public static void ConfigureProviderDownloadGuards(this ModelBuilder modelBuilder) =>
        modelBuilder.Entity<ProviderDownloadGuardRecord>(entity =>
        {
            entity.ToTable("provider_download_guards");
            entity.HasKey(item => item.PacingKey);
            entity.Property(item => item.PacingKey).HasMaxLength(200);
            entity.Property(item => item.ProviderId).HasMaxLength(100).IsRequired();
            entity.Property(item => item.Reason).HasMaxLength(500).IsRequired();
        });
}

public interface IProviderDownloadGuards
{
    /// <summary>The stop on this account, unless the account was signed in again or changed since.</summary>
    Task<ProviderDownloadGuardRecord?> FindAsync(string providerId, Guid? accountId, long? revision, CancellationToken token);
    Task<ProviderDownloadGuardRecord> StopAsync(string providerId, Guid? accountId, long? revision, string reason, CancellationToken token);
}

/// <summary>
/// Stops downloads from an account that dropped to a free tier or lower quality, so worse files are not saved in
/// place of the ones the household expects. Playback is not affected. The stop ends when the account is signed in
/// again or changed (its revision moves), or when an administrator resumes it.
/// </summary>
public sealed class ProviderDownloadGuards(IDbContextFactory<AllstarrDbContext> factory, IPlatformClock clock) : IProviderDownloadGuards
{
    public async Task<ProviderDownloadGuardRecord?> FindAsync(string providerId, Guid? accountId, long? revision, CancellationToken token)
    {
        var key = DownloadPacing.Key(providerId, accountId);
        await using var db = await factory.CreateDbContextAsync(token);
        var guard = await db.Set<ProviderDownloadGuardRecord>().SingleOrDefaultAsync(item => item.PacingKey == key, token);
        if (guard == null) return null;
        if (guard.AccountRevision is { } stopped && revision is { } current && current > stopped)
        {
            db.Remove(guard);
            await db.SaveChangesAsync(token);
            return null;
        }
        return guard;
    }

    public async Task<ProviderDownloadGuardRecord> StopAsync(string providerId, Guid? accountId, long? revision, string reason,
        CancellationToken token)
    {
        var key = DownloadPacing.Key(providerId, accountId);
        await using var db = await factory.CreateDbContextAsync(token);
        var guard = await db.Set<ProviderDownloadGuardRecord>().SingleOrDefaultAsync(item => item.PacingKey == key, token);
        if (guard == null)
        {
            guard = new() { PacingKey = key, ProviderId = providerId, ProviderAccountId = accountId, StoppedAt = clock.UtcNow };
            db.Add(guard);
        }
        guard.AccountRevision = revision;
        guard.Reason = SafeOperationalText.Sanitize(reason, 500) ?? "Downloads from this account are stopped.";
        await db.SaveChangesAsync(token);
        return guard;
    }

    public async Task<bool> ResumeAsync(string providerId, Guid? accountId, CancellationToken token)
    {
        var key = DownloadPacing.Key(providerId, accountId);
        await using var db = await factory.CreateDbContextAsync(token);
        return await db.Set<ProviderDownloadGuardRecord>().Where(item => item.PacingKey == key).ExecuteDeleteAsync(token) > 0;
    }

    public async Task<IReadOnlyList<ProviderDownloadGuardRecord>> ListAsync(CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        return await db.Set<ProviderDownloadGuardRecord>().AsNoTracking().OrderBy(item => item.StoppedAt).ToListAsync(token);
    }
}
