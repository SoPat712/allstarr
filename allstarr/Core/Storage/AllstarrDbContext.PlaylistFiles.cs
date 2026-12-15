using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Storage;

/// <summary>
/// A playlist file a listener uploaded: its text, kept so another column choice can read it again, and the songs read
/// from it. A preview nobody imports expires; an imported file stays, since its playlist reads its songs from here.
/// </summary>
public sealed class PlaylistFileUploadRecord
{
    public Guid Id { get; set; }
    public Guid OwnerUserId { get; set; }
    public string Name { get; set; } = "";
    public string Format { get; set; } = "";
    public string SourceText { get; set; } = "";
    public string RowsJson { get; set; } = "[]";
    public int RowCount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? ImportedAt { get; set; }
}

public sealed partial class AllstarrDbContext
{
    public DbSet<PlaylistFileUploadRecord> PlaylistFileUploads => Set<PlaylistFileUploadRecord>();

    private static void ConfigurePlaylistFiles(ModelBuilder modelBuilder) => modelBuilder.Entity<PlaylistFileUploadRecord>(entity =>
    {
        entity.ToTable("playlist_file_uploads");
        entity.HasKey(item => item.Id);
        entity.Property(item => item.Id).ValueGeneratedNever();
        entity.Property(item => item.Name).HasMaxLength(500).IsRequired();
        entity.Property(item => item.Format).HasMaxLength(50).IsRequired();
        entity.Property(item => item.SourceText).IsRequired();
        entity.Property(item => item.RowsJson).IsRequired();
        entity.HasIndex(item => new { item.OwnerUserId, item.CreatedAt });
        entity.HasIndex(item => item.ExpiresAt);
    });
}
