using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Storage;

/// <summary>
/// One library song an administrator replaces with a version from a service: the new file waits outside the library until it
/// was compared and approved, and the old one is held in its library folder afterwards, until it is put back or deleted.
/// </summary>
public sealed class SongReplacementRecord
{
    public Guid Id { get; set; }
    public string Protocol { get; set; } = "";
    public string BackendInstanceId { get; set; } = "";
    public string BackendLibraryId { get; set; } = "";
    public string BackendItemId { get; set; } = "";
    public Guid LibraryTrackId { get; set; }
    public Guid RequestedByUserId { get; set; }
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string? Album { get; set; }
    // clean, version or damaged: only another version counts as another song.
    public string Reason { get; set; } = "";
    // The service song chosen to take its place, with what the service said of it.
    public string ProviderId { get; set; } = "";
    public string ExternalId { get; set; } = "";
    public string SongJson { get; set; } = "";
    public string RootPath { get; set; } = "";
    // Where the library's own file is, or was before the swap.
    public string LibraryPath { get; set; } = "";
    public string OldSha256 { get; set; } = "";
    public string OldFactsJson { get; set; } = "";
    // The new file while it waits outside the library.
    public string? NewPath { get; set; }
    public string? NewSha256 { get; set; }
    public string? NewFactsJson { get; set; }
    // Where the new file goes in the library, and where the old one is held from then on.
    public string? PlacedPath { get; set; }
    public string? HeldPath { get; set; }
    // The media server's playlists that lost the song with the file that left, until the one in its place is in them.
    public string? PlaylistsJson { get; set; }
    public Guid? OldRecordingId { get; set; }
    public Guid? NewRecordingId { get; set; }
    // preparing, ready, replacing, replaced, restoring or failed.
    public string State { get; set; } = "";
    public string? Message { get; set; }
    public Guid? JobId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? ReplacedAt { get; set; }
    public DateTimeOffset? OldDeletedAt { get; set; }
    public long Revision { get; set; }
}

public sealed partial class AllstarrDbContext
{
    public DbSet<SongReplacementRecord> SongReplacements => Set<SongReplacementRecord>();

    private static void ConfigureSongReplacements(ModelBuilder modelBuilder) => modelBuilder.Entity<SongReplacementRecord>(entity =>
    {
        entity.ToTable("song_replacements");
        entity.HasKey(item => item.Id);
        entity.Property(item => item.Id).ValueGeneratedNever();
        entity.Property(item => item.Protocol).HasMaxLength(32).IsRequired();
        entity.Property(item => item.BackendInstanceId).HasMaxLength(200).IsRequired();
        entity.Property(item => item.BackendLibraryId).HasMaxLength(300).IsRequired();
        entity.Property(item => item.BackendItemId).HasMaxLength(300).IsRequired();
        entity.Property(item => item.Title).HasMaxLength(500).IsRequired();
        entity.Property(item => item.Artist).HasMaxLength(500).IsRequired();
        entity.Property(item => item.Album).HasMaxLength(500);
        entity.Property(item => item.Reason).HasMaxLength(32).IsRequired();
        entity.Property(item => item.ProviderId).HasMaxLength(100).IsRequired();
        entity.Property(item => item.ExternalId).HasMaxLength(500).IsRequired();
        entity.Property(item => item.SongJson).HasMaxLength(4000).IsRequired();
        entity.Property(item => item.RootPath).HasMaxLength(4096).IsRequired();
        entity.Property(item => item.LibraryPath).HasMaxLength(4096).IsRequired();
        entity.Property(item => item.OldSha256).HasMaxLength(64).IsRequired();
        entity.Property(item => item.OldFactsJson).HasMaxLength(2000).IsRequired();
        entity.Property(item => item.NewPath).HasMaxLength(4096);
        entity.Property(item => item.NewSha256).HasMaxLength(64);
        entity.Property(item => item.NewFactsJson).HasMaxLength(2000);
        entity.Property(item => item.PlacedPath).HasMaxLength(4096);
        entity.Property(item => item.HeldPath).HasMaxLength(4096);
        entity.Property(item => item.State).HasMaxLength(32).IsRequired();
        entity.Property(item => item.Message).HasMaxLength(1000);
        entity.Property(item => item.Revision).IsConcurrencyToken();
        entity.HasIndex(item => new { item.Protocol, item.BackendInstanceId, item.BackendItemId });
    });
}
