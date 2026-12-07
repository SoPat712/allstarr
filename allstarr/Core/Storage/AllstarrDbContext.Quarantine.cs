using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Storage;

/// <summary>
/// A duplicate copy Allstarr placed in the library and has since moved to a hidden holding folder in the same library
/// folder. The file is kept, not deleted, and can be put back where it was.
/// </summary>
public sealed class LibraryQuarantineRecord
{
    public Guid Id { get; set; }
    public Guid ManagedFileId { get; set; }
    public string OriginalPath { get; set; } = "";
    public string QuarantinePath { get; set; } = "";
    public string Protocol { get; set; } = "";
    public string BackendInstanceId { get; set; } = "";
    public string BackendItemId { get; set; } = "";
    public string KeptBackendItemId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string? Album { get; set; }
    public Guid? ActorUserId { get; set; }
    public DateTimeOffset QuarantinedAt { get; set; }
    public DateTimeOffset? RestoredAt { get; set; }
    public long Revision { get; set; }
}

public sealed partial class AllstarrDbContext
{
    public DbSet<LibraryQuarantineRecord> LibraryQuarantine => Set<LibraryQuarantineRecord>();

    private static void ConfigureQuarantine(ModelBuilder modelBuilder) => modelBuilder.Entity<LibraryQuarantineRecord>(entity =>
    {
        entity.ToTable("library_quarantine");
        entity.HasKey(item => item.Id);
        entity.Property(item => item.Id).ValueGeneratedNever();
        entity.Property(item => item.OriginalPath).HasMaxLength(4096).IsRequired();
        entity.Property(item => item.QuarantinePath).HasMaxLength(4096).IsRequired();
        entity.Property(item => item.Protocol).HasMaxLength(32).IsRequired();
        entity.Property(item => item.BackendInstanceId).HasMaxLength(200).IsRequired();
        entity.Property(item => item.BackendItemId).HasMaxLength(300).IsRequired();
        entity.Property(item => item.KeptBackendItemId).HasMaxLength(300).IsRequired();
        entity.Property(item => item.Title).HasMaxLength(500).IsRequired();
        entity.Property(item => item.Artist).HasMaxLength(500).IsRequired();
        entity.Property(item => item.Album).HasMaxLength(500);
        entity.Property(item => item.Revision).IsConcurrencyToken();
        entity.HasIndex(item => item.ManagedFileId);
        entity.HasIndex(item => item.QuarantinedAt);
    });
}
