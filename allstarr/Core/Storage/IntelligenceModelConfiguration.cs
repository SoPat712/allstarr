using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Intelligence;

public static class IntelligenceModelConfiguration
{
    public static void Configure(ModelBuilder modelBuilder)
    {
        ConfigureOwned<IntelligencePolicyRecord>(modelBuilder, "intelligence_policies", e => e.Id,
            (entity) =>
            {
                entity.Property(x => x.AllowedSignalTypesJson).IsRequired(); entity.Property(x => x.EnabledProvidersJson).IsRequired(); entity.Property(x => x.Revision).IsConcurrencyToken();
                entity.HasIndex(x => x.TargetCredentialReferenceId).HasDatabaseName("IX_intelligence_policy_credential_reference");
                entity.HasIndex(x => new { x.OwnerUserId, x.Protocol, x.BackendInstanceId }).IsUnique().HasDatabaseName("IX_intelligence_policy_scope");
            });
        ConfigureOwned<ListeningIntakeTokenRecord>(modelBuilder, "listening_intake_tokens", e => e.Id,
            entity =>
            {
                entity.HasIndex(x => x.SecretReferenceId).IsUnique().HasDatabaseName("IX_listening_intake_token_secret");
                entity.HasIndex(x => new { x.OwnerUserId, x.Protocol, x.BackendInstanceId, x.CreatedAt })
                    .HasDatabaseName("IX_listening_intake_token_scope");
                entity.HasOne<SecretReferenceRecord>().WithMany().HasForeignKey(x => x.SecretReferenceId)
                    .HasConstraintName("FK_listening_intake_token_secret").OnDelete(DeleteBehavior.Restrict);
            });
        ConfigureOwned<ListeningEventRecord>(modelBuilder, "listening_events", e => e.Id,
            entity =>
            {
                entity.ToTable("listening_events", table =>
                {
                    table.HasCheckConstraint("CK_listening_event_position", "\"PositionTicks\" IS NULL OR \"PositionTicks\" >= 0");
                    table.HasCheckConstraint("CK_listening_event_duration", "\"DurationMilliseconds\" IS NULL OR \"DurationMilliseconds\" > 0");
                    table.HasCheckConstraint("CK_listening_event_track_number", "\"TrackNumber\" IS NULL OR \"TrackNumber\" > 0");
                    table.HasCheckConstraint("CK_listening_event_musicbrainz_confidence", "\"MusicBrainzEnrichmentConfidence\" IS NULL OR (\"MusicBrainzEnrichmentConfidence\" >= 0 AND \"MusicBrainzEnrichmentConfidence\" <= 1)");
                    table.HasCheckConstraint("CK_listening_event_musicbrainz_state", "\"MusicBrainzEnrichmentState\" IN ('NotRequested', 'Pending', 'Resolved', 'Unresolved', 'Failed')");
                });
                entity.Property(x => x.OccurrenceKey).HasMaxLength(64).IsRequired();
                entity.Property(x => x.State).HasConversion<string>().HasMaxLength(32);
                entity.Property(x => x.ClientClass).HasMaxLength(200);
                entity.Property(x => x.DeviceClass).HasMaxLength(200);
                entity.Property(x => x.SourceKind).HasMaxLength(32).IsRequired();
                entity.Property(x => x.ImportProvenance).HasMaxLength(500);
                entity.Property(x => x.TrackReference).HasMaxLength(500).IsRequired();
                entity.Property(x => x.Title).HasMaxLength(500);
                entity.Property(x => x.Artist).HasMaxLength(500);
                entity.Property(x => x.Album).HasMaxLength(500);
                entity.Property(x => x.AlbumArtist).HasMaxLength(500);
                entity.Property(x => x.RecordingMusicBrainzId).HasMaxLength(100);
                entity.Property(x => x.Isrc).HasMaxLength(20);
                entity.Property(x => x.MusicBrainzEnrichmentState).HasConversion<string>().HasMaxLength(32);
                entity.Property(x => x.MusicBrainzSourceRevision).HasMaxLength(100);
                entity.Property(x => x.ProviderId).HasMaxLength(100);
                entity.Property(x => x.ProviderTrackReference).HasMaxLength(500);
                entity.Property(x => x.Revision).IsConcurrencyToken();
                entity.HasIndex(x => new { x.OwnerUserId, x.OccurrenceKey }).IsUnique().HasDatabaseName("IX_listening_event_occurrence");
                entity.HasIndex(x => new { x.OwnerUserId, x.Protocol, x.BackendInstanceId, x.State, x.ListenedAt, x.Id }).HasDatabaseName("IX_listening_event_scope_history");
                entity.HasOne<LibraryTrackRecord>().WithMany().HasForeignKey(x => new { x.LibraryTrackId }).HasPrincipalKey(x => new { x.Id }).HasConstraintName("FK_listening_event_library_track").OnDelete(DeleteBehavior.Restrict);
                entity.HasOne<CanonicalRecordingRecord>().WithMany().HasForeignKey(x => new { x.CanonicalRecordingId }).HasPrincipalKey(x => new { x.Id }).HasConstraintName("FK_listening_event_canonical_recording").OnDelete(DeleteBehavior.Restrict);
                entity.HasOne<ProviderAccountRecord>().WithMany().HasForeignKey(x => x.ProviderAccountId).HasConstraintName("FK_listening_event_provider_account").OnDelete(DeleteBehavior.Restrict);
                entity.HasOne<ProviderTrackIdentityRecord>().WithMany().HasForeignKey(x => x.ProviderTrackIdentityId).HasConstraintName("FK_listening_event_provider_identity").OnDelete(DeleteBehavior.Restrict);
            });
        ConfigureOwned<ListeningHistoryImportRecord>(modelBuilder, "listening_history_imports", e => e.Id,
            entity =>
            {
                entity.ToTable("listening_history_imports", table =>
                {
                    table.HasCheckConstraint("CK_listening_history_import_size", "\"SizeBytes\" > 0");
                    table.HasCheckConstraint("CK_listening_history_import_counts", "\"NextSequence\" >= 0 AND \"ImportedRows\" >= 0 AND \"DuplicateRows\" >= 0 AND \"ResolvedRows\" >= 0 AND \"UnresolvedRows\" >= 0");
                    table.HasCheckConstraint("CK_listening_history_import_state", "\"State\" IN ('Previewed', 'Pending', 'Running', 'Completed', 'Cancelled', 'Failed', 'Expired')");
                });
                entity.Property(x => x.DisplayFileName).HasMaxLength(255).IsRequired();
                entity.Property(x => x.Format).HasMaxLength(100).IsRequired();
                entity.Property(x => x.ContentSha256).HasMaxLength(64).IsRequired();
                entity.Property(x => x.PreviewJson).IsRequired();
                entity.Property(x => x.PreviewRevision).HasMaxLength(64).IsRequired();
                entity.Property(x => x.State).HasConversion<string>().HasMaxLength(32);
                entity.Property(x => x.Revision).IsConcurrencyToken();
                entity.HasIndex(x => new { x.OwnerUserId, x.Protocol, x.BackendInstanceId, x.CreatedAt }).HasDatabaseName("IX_listening_history_import_scope");
                entity.HasIndex(x => new { x.OwnerUserId, x.ContentSha256 }).HasDatabaseName("IX_listening_history_import_content");
                entity.HasIndex(x => x.JobId).HasDatabaseName("IX_listening_history_import_job");
            });
    }

    private static void ConfigureOwned<T>(ModelBuilder modelBuilder, string table,
        System.Linq.Expressions.Expression<Func<T, Guid>> key, Action<Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<T>> extra) where T : class
    {
        var entity = modelBuilder.Entity<T>(); entity.ToTable(table); entity.HasKey("Id"); entity.Property<Guid>("Id").ValueGeneratedNever();
        entity.Property("Protocol").HasMaxLength(32).IsRequired(); entity.Property("BackendInstanceId").HasMaxLength(200).IsRequired();
        entity.HasOne<UserRecord>().WithMany().HasForeignKey("OwnerUserId").OnDelete(DeleteBehavior.Restrict); extra(entity);
    }
}
