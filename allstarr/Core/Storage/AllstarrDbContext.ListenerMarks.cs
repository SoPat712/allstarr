using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Storage;

/// <summary>
/// What a listener had on one media-server song the last time Allstarr asked: their heart and, where the server keeps
/// them, their play count and last play. Hearts live in the media server, which forgets them when a moved or rescanned
/// file comes back under a new id; this copy lets them follow the song to its new id.
/// </summary>
public sealed class LibraryListenerMarkRecord
{
    public Guid Id { get; set; }
    public Guid OwnerUserId { get; set; }
    public string Protocol { get; set; } = "";
    public string BackendInstanceId { get; set; } = "";
    public string BackendItemId { get; set; } = "";
    public bool IsFavorite { get; set; }
    public int PlayCount { get; set; }
    public DateTimeOffset? LastPlayedAt { get; set; }
    public DateTimeOffset ObservedAt { get; set; }
    /// <summary>The id the media server now gives the same song, once the old one is gone.</summary>
    public string? MovedToItemId { get; set; }
    public DateTimeOffset? CarriedAt { get; set; }
    public int CarryAttempts { get; set; }
}

public sealed partial class AllstarrDbContext
{
    public DbSet<LibraryListenerMarkRecord> LibraryListenerMarks => Set<LibraryListenerMarkRecord>();

    private static void ConfigureListenerMarks(ModelBuilder modelBuilder) => modelBuilder.Entity<LibraryListenerMarkRecord>(entity =>
    {
        entity.ToTable("library_listener_marks");
        entity.HasKey(item => item.Id);
        entity.Property(item => item.Id).ValueGeneratedNever();
        entity.Property(item => item.Protocol).HasMaxLength(32).IsRequired();
        entity.Property(item => item.BackendInstanceId).HasMaxLength(200).IsRequired();
        entity.Property(item => item.BackendItemId).HasMaxLength(300).IsRequired();
        entity.Property(item => item.MovedToItemId).HasMaxLength(300);
        entity.HasIndex(item => new { item.OwnerUserId, item.Protocol, item.BackendInstanceId, item.BackendItemId }).IsUnique();
        entity.HasIndex(item => new { item.Protocol, item.BackendInstanceId, item.BackendItemId });
        entity.HasOne<UserRecord>().WithMany().HasForeignKey(item => item.OwnerUserId).OnDelete(DeleteBehavior.Cascade);
    });
}
