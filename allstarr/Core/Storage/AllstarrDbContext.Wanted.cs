using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Storage;

/// <summary>A song Allstarr could not play or add for a listener, with where it stands on the retry ladder.</summary>
public sealed class WantedSongRecord
{
    public Guid Id { get; set; }
    public Guid OwnerUserId { get; set; }
    /// <summary><c>playlist</c> for a synced playlist's song no service can play; <c>addition</c> for a stopped library addition.</summary>
    public string Kind { get; set; } = "";
    public string SubjectKey { get; set; } = "";
    public Guid? PlaylistLinkId { get; set; }
    public Guid? ExternalSnapshotId { get; set; }
    public Guid? PromotionRunId { get; set; }
    public string? ItemId { get; set; }
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string? Album { get; set; }
    public string? PlaylistName { get; set; }
    public string Reason { get; set; } = "";
    public int Attempts { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset? LastTriedAt { get; set; }
    public DateTimeOffset NextTryAt { get; set; }
    /// <summary>The service outage the last due try waited out, if any.</summary>
    public string? WaitingOn { get; set; }
    public long Revision { get; set; }
}

public sealed partial class AllstarrDbContext
{
    public DbSet<WantedSongRecord> WantedSongs => Set<WantedSongRecord>();

    private static void ConfigureWanted(ModelBuilder modelBuilder) => modelBuilder.Entity<WantedSongRecord>(entity =>
    {
        entity.ToTable("wanted_songs");
        entity.HasKey(item => item.Id);
        entity.Property(item => item.Id).ValueGeneratedNever();
        entity.Property(item => item.Kind).HasMaxLength(20).IsRequired();
        entity.Property(item => item.SubjectKey).HasMaxLength(200).IsRequired();
        entity.Property(item => item.ItemId).HasMaxLength(500);
        entity.Property(item => item.Title).HasMaxLength(500).IsRequired();
        entity.Property(item => item.Artist).HasMaxLength(500).IsRequired();
        entity.Property(item => item.Album).HasMaxLength(500);
        entity.Property(item => item.PlaylistName).HasMaxLength(500);
        entity.Property(item => item.Reason).HasMaxLength(40).IsRequired();
        entity.Property(item => item.WaitingOn).HasMaxLength(100);
        entity.Property(item => item.Revision).IsConcurrencyToken();
        entity.HasIndex(item => new { item.OwnerUserId, item.Kind, item.SubjectKey }).IsUnique();
        entity.HasIndex(item => item.NextTryAt);
        entity.HasOne<UserRecord>().WithMany().HasForeignKey(item => item.OwnerUserId).OnDelete(DeleteBehavior.Cascade);
    });
}
