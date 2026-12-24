using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Storage;

/// <summary>
/// The recording code (ISRC) in one library song's own file, for media servers that don't pass it on. It is a fact about
/// the media server's file: one row per media-server item, shared by the household, replaced when the file changes.
/// </summary>
public sealed class LibraryFileCodeRecord
{
    public Guid Id { get; set; }
    public string Protocol { get; set; } = "";
    public string BackendInstanceId { get; set; } = "";
    public string BackendItemId { get; set; } = "";
    // Names the bytes that were read: the file's size with its modification time.
    public string FileVersion { get; set; } = "";
    // Null when the file holds none, holds several different ones, or can't be read as audio.
    public string? Isrc { get; set; }
    public DateTimeOffset ReadAt { get; set; }
}

public sealed partial class AllstarrDbContext
{
    public DbSet<LibraryFileCodeRecord> LibraryFileCodes => Set<LibraryFileCodeRecord>();

    private static void ConfigureFileCodes(ModelBuilder modelBuilder) => modelBuilder.Entity<LibraryFileCodeRecord>(entity =>
    {
        entity.ToTable("library_file_codes");
        entity.HasKey(item => item.Id);
        entity.Property(item => item.Id).ValueGeneratedNever();
        entity.Property(item => item.Protocol).HasMaxLength(32).IsRequired();
        entity.Property(item => item.BackendInstanceId).HasMaxLength(200).IsRequired();
        entity.Property(item => item.BackendItemId).HasMaxLength(300).IsRequired();
        entity.Property(item => item.FileVersion).HasMaxLength(200).IsRequired();
        entity.Property(item => item.Isrc).HasMaxLength(32);
        entity.HasIndex(item => new { item.Protocol, item.BackendInstanceId, item.BackendItemId }).IsUnique();
    });
}
