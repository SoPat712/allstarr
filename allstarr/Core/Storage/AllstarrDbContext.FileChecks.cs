using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Storage;

/// <summary>
/// What Allstarr found when it read one library song's file for damage. It is a fact about the media server's file, not
/// about a listener: one row per media-server item, shared by the household, replaced when the file changes.
/// </summary>
public sealed class LibraryFileCheckRecord
{
    public const string Ok = "ok", Damaged = "damaged", Unknown = "unknown";

    public Guid Id { get; set; }
    public string Protocol { get; set; } = "";
    public string BackendInstanceId { get; set; } = "";
    public string BackendItemId { get; set; } = "";
    // Names the bytes that were read: the file's size with its modification time, or with the media server's own version.
    public string FileVersion { get; set; } = "";
    public string State { get; set; } = Unknown;
    // The unreadable parts, as a JSON list of startMs and endMs; empty unless damaged.
    public string RangesJson { get; set; } = "[]";
    public DateTimeOffset CheckedAt { get; set; }
    // Set while an administrator has this file set aside in the damaged list; a changed file clears it.
    public DateTimeOffset? HiddenAt { get; set; }
    public long Revision { get; set; }
}

public sealed partial class AllstarrDbContext
{
    public DbSet<LibraryFileCheckRecord> LibraryFileChecks => Set<LibraryFileCheckRecord>();

    private static void ConfigureFileChecks(ModelBuilder modelBuilder) => modelBuilder.Entity<LibraryFileCheckRecord>(entity =>
    {
        entity.ToTable("library_file_checks");
        entity.HasKey(item => item.Id);
        entity.Property(item => item.Id).ValueGeneratedNever();
        entity.Property(item => item.Protocol).HasMaxLength(32).IsRequired();
        entity.Property(item => item.BackendInstanceId).HasMaxLength(200).IsRequired();
        entity.Property(item => item.BackendItemId).HasMaxLength(300).IsRequired();
        entity.Property(item => item.FileVersion).HasMaxLength(200).IsRequired();
        entity.Property(item => item.State).HasMaxLength(16).IsRequired();
        entity.Property(item => item.RangesJson).HasMaxLength(2000).IsRequired();
        entity.Property(item => item.Revision).IsConcurrencyToken();
        entity.HasIndex(item => new { item.Protocol, item.BackendInstanceId, item.BackendItemId }).IsUnique();
    });
}
