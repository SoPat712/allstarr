using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Storage;

/// <summary>
/// A better copy of a library song that a service the household uses can supply: lossless for a lossy file, or more
/// bits or a higher sample rate for a lossless one. It is only a proposal. Nothing in the library changes until the
/// person it belongs to approves it; the swap then keeps the original in the library's holding folder.
/// </summary>
public sealed class LibraryBetterCopyRecord
{
    public Guid Id { get; set; }
    public string Protocol { get; set; } = "";
    public string BackendInstanceId { get; set; } = "";
    public Guid LibraryTrackId { get; set; }
    public string BackendItemId { get; set; } = "";
    public string BackendLibraryId { get; set; } = "";
    public Guid? CanonicalRecordingId { get; set; }
    // The listener who added the song, when Allstarr placed it; null for a song the media server's library already had.
    public Guid? OwnerUserId { get; set; }
    // The library file Allstarr placed, when it did.
    public Guid? ManagedFileId { get; set; }
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string? Album { get; set; }
    public string FilePath { get; set; } = "";
    public long? DurationMilliseconds { get; set; }
    public string CurrentFormat { get; set; } = "";
    public string? CurrentCodec { get; set; }
    public int? CurrentBitDepth { get; set; }
    public int? CurrentSampleRate { get; set; }
    public int? CurrentBitrate { get; set; }
    public string ProposedProviderId { get; set; } = "";
    public string ProposedExternalId { get; set; } = "";
    public string ProposedCodec { get; set; } = "";
    public int? ProposedBitDepth { get; set; }
    public int? ProposedSampleRate { get; set; }
    public long? ProposedDurationMilliseconds { get; set; }
    public int QualityRank { get; set; }
    // lossless, bit-depth or sample-rate.
    public string Reason { get; set; } = "";
    public string EvidenceJson { get; set; } = "[]";
    public bool Replaceable { get; set; }
    // media-server-file, file-changed, imported-original or kept-file when Allstarr may not swap the file.
    public string? NotReplaceableReason { get; set; }
    // proposed, dismissed, approved, replacing, replaced, failed or restored.
    public string State { get; set; } = "";
    // The quality that was turned down; only a better one brings the song back.
    public int? DismissedRank { get; set; }
    public Guid? DecidedByUserId { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public Guid? JobId { get; set; }
    public string? Outcome { get; set; }
    // The original, once it is in the holding folder.
    public Guid? QuarantineId { get; set; }
    public Guid? NewManagedFileId { get; set; }
    public string? NewFilePath { get; set; }
    // The better copy, once a restore moved it to the holding folder.
    public Guid? NewQuarantineId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Revision { get; set; }
}

public sealed partial class AllstarrDbContext
{
    public DbSet<LibraryBetterCopyRecord> LibraryBetterCopies => Set<LibraryBetterCopyRecord>();

    private static void ConfigureBetterCopies(ModelBuilder modelBuilder) => modelBuilder.Entity<LibraryBetterCopyRecord>(entity =>
    {
        entity.ToTable("library_better_copies");
        entity.HasKey(item => item.Id);
        entity.Property(item => item.Id).ValueGeneratedNever();
        entity.Property(item => item.Protocol).HasMaxLength(32).IsRequired();
        entity.Property(item => item.BackendInstanceId).HasMaxLength(200).IsRequired();
        entity.Property(item => item.BackendItemId).HasMaxLength(300).IsRequired();
        entity.Property(item => item.BackendLibraryId).HasMaxLength(300).IsRequired();
        entity.Property(item => item.Title).HasMaxLength(500).IsRequired();
        entity.Property(item => item.Artist).HasMaxLength(500).IsRequired();
        entity.Property(item => item.Album).HasMaxLength(500);
        entity.Property(item => item.FilePath).HasMaxLength(4096).IsRequired();
        entity.Property(item => item.CurrentFormat).HasMaxLength(32).IsRequired();
        entity.Property(item => item.CurrentCodec).HasMaxLength(32);
        entity.Property(item => item.ProposedProviderId).HasMaxLength(100).IsRequired();
        entity.Property(item => item.ProposedExternalId).HasMaxLength(500).IsRequired();
        entity.Property(item => item.ProposedCodec).HasMaxLength(32).IsRequired();
        entity.Property(item => item.Reason).HasMaxLength(32).IsRequired();
        entity.Property(item => item.EvidenceJson).HasMaxLength(1000).IsRequired();
        entity.Property(item => item.NotReplaceableReason).HasMaxLength(32);
        entity.Property(item => item.State).HasMaxLength(32).IsRequired();
        entity.Property(item => item.Outcome).HasMaxLength(1000);
        entity.Property(item => item.NewFilePath).HasMaxLength(4096);
        entity.Property(item => item.Revision).IsConcurrencyToken();
        entity.HasIndex(item => item.LibraryTrackId).IsUnique();
        entity.HasIndex(item => new { item.Protocol, item.BackendInstanceId, item.State });
        entity.HasIndex(item => item.OwnerUserId);
    });
}
