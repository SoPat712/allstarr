using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using allstarr.Core.Intelligence;
using allstarr.Core.Favorites;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Downloads;
using allstarr.Core.Playback;

namespace allstarr.Core.Storage;

public sealed partial class AllstarrDbContext(DbContextOptions<AllstarrDbContext> options) : DbContext(options)
{
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        base.OnConfiguring(optionsBuilder);
        optionsBuilder.AddInterceptors(BackupMigrationCleanupInterceptor.Instance);
        optionsBuilder.AddInterceptors(FavoriteLinkMigrationInterceptor.Instance);
        optionsBuilder.AddInterceptors(FavoriteLinkMigrationInterceptor.ConnectionLifecycle);
        optionsBuilder.AddInterceptors(FeedReadTransactions.Instance);
    }

    public DbSet<UserRecord> Users => Set<UserRecord>();
    public DbSet<OnboardingStateRecord> OnboardingStates => Set<OnboardingStateRecord>();
    public DbSet<AdminAuthSessionRecord> AdminAuthSessions => Set<AdminAuthSessionRecord>();
    public DbSet<ProviderAccountRecord> ProviderAccounts => Set<ProviderAccountRecord>();
    public DbSet<SecretReferenceRecord> SecretReferences => Set<SecretReferenceRecord>();
    public DbSet<SecretVersionRecord> SecretVersions => Set<SecretVersionRecord>();
    public DbSet<DurableJobRecord> Jobs => Set<DurableJobRecord>();
    public DbSet<CanonicalRecordingRecord> CanonicalRecordings => Set<CanonicalRecordingRecord>();
    public DbSet<RecordingIdentifierRecord> RecordingIdentifiers => Set<RecordingIdentifierRecord>();
    public DbSet<ProviderTrackIdentityRecord> ProviderTrackIdentities => Set<ProviderTrackIdentityRecord>();
    public DbSet<LibraryTrackRecord> LibraryTracks => Set<LibraryTrackRecord>();
    public DbSet<ExternalMetadataSnapshotRecord> ExternalMetadataSnapshots => Set<ExternalMetadataSnapshotRecord>();
    public DbSet<TrackMatchRecord> TrackMatches => Set<TrackMatchRecord>();
    public DbSet<ManualTrackOverrideRecord> ManualTrackOverrides => Set<ManualTrackOverrideRecord>();
    public DbSet<JobScheduleRecord> JobSchedules => Set<JobScheduleRecord>();
    public DbSet<PlaylistLinkRecord> PlaylistLinks => Set<PlaylistLinkRecord>();
    public DbSet<PlaylistSourceSnapshotRecord> PlaylistSourceSnapshots => Set<PlaylistSourceSnapshotRecord>();
    public DbSet<PlaylistSourceEntryRecord> PlaylistSourceEntries => Set<PlaylistSourceEntryRecord>();
    public DbSet<PlaylistSyncRunRecord> PlaylistSyncRuns => Set<PlaylistSyncRunRecord>();
    public DbSet<PlaylistSyncEntryResultRecord> PlaylistSyncEntryResults => Set<PlaylistSyncEntryResultRecord>();
    public DbSet<PlaylistTargetMembershipRecord> PlaylistTargetMemberships => Set<PlaylistTargetMembershipRecord>();
    public DbSet<AuditEventRecord> AuditEvents => Set<AuditEventRecord>();
    public DbSet<LegacyEnvImportRecord> LegacyEnvImports => Set<LegacyEnvImportRecord>();
    public DbSet<ExtensionRegistryRecord> ExtensionRegistries => Set<ExtensionRegistryRecord>();
    public DbSet<ExtensionPackageRecord> ExtensionPackages => Set<ExtensionPackageRecord>();
    public DbSet<ExtensionPermissionReviewRecord> ExtensionPermissionReviews => Set<ExtensionPermissionReviewRecord>();
    public DbSet<ExtensionLogRecord> ExtensionLogs => Set<ExtensionLogRecord>();
    public DbSet<FavoriteEventRecord> FavoriteEvents => Set<FavoriteEventRecord>();
    public DbSet<FavoriteActionRecord> FavoriteActions => Set<FavoriteActionRecord>();
    public DbSet<FavoriteStateRecord> FavoriteStates => Set<FavoriteStateRecord>();
    public DbSet<ManagedFileOwnershipEntity> ManagedFiles => Set<ManagedFileOwnershipEntity>();
    public DbSet<ManagedFileReferenceEntity> ManagedFileReferences => Set<ManagedFileReferenceEntity>();
    public DbSet<ProviderDownloadWorkspaceEntity> ProviderDownloadWorkspaces => Set<ProviderDownloadWorkspaceEntity>();
    public DbSet<ProviderDownloadArtifactEntity> ProviderDownloadArtifacts => Set<ProviderDownloadArtifactEntity>();
    public DbSet<DownloadedSongMappingEntity> DownloadedSongMappings => Set<DownloadedSongMappingEntity>();
    public DbSet<PlaybackDeliveryCheckpointEntity> PlaybackDeliveryCheckpoints => Set<PlaybackDeliveryCheckpointEntity>();
    public DbSet<ManualLyricsMappingRecord> ManualLyricsMappings => Set<ManualLyricsMappingRecord>();

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        EnsureRecordingPublicIds();
        EnforceImmutableSnapshots();
        var changed = ChangesFeedReads();
        var libraryChanged = ChangesLibraryReads();
        var result = base.SaveChanges(acceptAllChangesOnSuccess);
        FeedReadsSaved(changed);
        LibraryReadsSaved(libraryChanged);
        return result;
    }

    public override async Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default)
    {
        EnsureRecordingPublicIds();
        EnforceImmutableSnapshots();
        var changed = ChangesFeedReads();
        var libraryChanged = ChangesLibraryReads();
        var result = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        FeedReadsSaved(changed);
        LibraryReadsSaved(libraryChanged);
        return result;
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        CollectionMigrationModel.Configure(modelBuilder);
        ConfigureUsers(modelBuilder);
        ConfigureOnboarding(modelBuilder);
        ConfigureAdminAuthSessions(modelBuilder);
        ConfigureAdminOidcLinks(modelBuilder);
        ConfigureProviderAccounts(modelBuilder);
        ConfigureSecrets(modelBuilder);
        ConfigureJobs(modelBuilder);
        ConfigureTrackIdentity(modelBuilder);
        ConfigureLibraryAndPlaylists(modelBuilder);
        ConfigureExtensions(modelBuilder);
        FavoriteModelConfiguration.Configure(modelBuilder);
        modelBuilder.ConfigureManagedFileOwnership();
        modelBuilder.ConfigureProviderDownloadArtifacts();
        modelBuilder.ConfigureDownloadedSongMappings();
        modelBuilder.ConfigureDownloadPacing();
        modelBuilder.ConfigureProviderDownloadGuards();
        ConfigureMetadataEnrichment(modelBuilder);
        ConfigurePromotions(modelBuilder);
        ConfigurePromotionRequests(modelBuilder);
        ConfigurePromotionProfiles(modelBuilder);
        ConfigureWanted(modelBuilder);
        ConfigureListenerMarks(modelBuilder);
        ConfigureQuarantine(modelBuilder);
        ConfigurePlaylistFiles(modelBuilder);
        ConfigureBetterCopies(modelBuilder);
        ConfigureFileChecks(modelBuilder);
        ConfigureFileCodes(modelBuilder);
        ConfigureSongReplacements(modelBuilder);
        ConfigureSharedTags(modelBuilder);
        ConfigureTaste(modelBuilder);
        IntelligenceModelConfiguration.Configure(modelBuilder);
        modelBuilder.ConfigurePlaybackDeliveryCheckpoints();
        ConfigureOperations(modelBuilder);
        ConfigureProblemReports(modelBuilder);
        ConfigureRuntimeSettings(modelBuilder);
        ConfigureSubsonicQueues(modelBuilder);
        ConfigureProviderUserData(modelBuilder);
        modelBuilder.ConfigureManualLyricsMappings();
        ConfigureLyricsChoices(modelBuilder);
        ConfigureLyricsRefresh(modelBuilder);
        ConfigureHealth(modelBuilder);
        ConfigureProblemAlerts(modelBuilder);
        ConfigureBackups(modelBuilder);
        ConfigurePortableDateTimeOffsets(modelBuilder);
        // Durable identifiers are assigned explicitly; omit provider-specific identifier limits.
        modelBuilder.Model.RemoveAnnotation("Relational:MaxIdentifierLength");
    }

    private static void ConfigureUsers(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<UserRecord>(entity =>
        {
            entity.ToTable("users");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).ValueGeneratedNever();
            entity.Property(item => item.BackendType).HasMaxLength(32).IsRequired();
            entity.Property(item => item.BackendInstanceId).HasMaxLength(200).IsRequired();
            entity.Property(item => item.BackendPrincipalId).HasMaxLength(300).IsRequired();
            entity.Property(item => item.DisplayName).HasMaxLength(200).IsRequired();
            entity.Property(item => item.IsSynthetic).HasDefaultValue(false);
            entity.HasIndex(item => new { item.BackendType, item.BackendInstanceId, item.BackendPrincipalId }).IsUnique();
        });
    }

    private static void ConfigureOnboarding(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<OnboardingStateRecord>(entity =>
        {
            entity.ToTable("onboarding_states");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).ValueGeneratedNever();
            entity.Property(item => item.SchemaVersion).HasMaxLength(100).IsRequired();
            entity.Property(item => item.CompletedStepsJson).IsRequired();
            entity.Property(item => item.CompletionSource).HasMaxLength(100).IsRequired();
            entity.Property(item => item.Revision).IsConcurrencyToken();
            entity.HasIndex(item => item.UserId).IsUnique();
            entity.HasOne<UserRecord>().WithMany()
                .HasForeignKey(item => item.UserId)
                .HasPrincipalKey(item => item.Id)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }

    private static void ConfigureAdminAuthSessions(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AdminAuthSessionRecord>(entity =>
        {
            entity.ToTable("admin_auth_sessions");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).HasMaxLength(64);
            entity.Property(item => item.ProtectedPayload).IsRequired();
            entity.HasIndex(item => item.ExpiresAt);
        });
    }

    private static void ConfigureProviderAccounts(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ProviderAccountRecord>(entity =>
        {
            entity.ToTable("provider_accounts");
            entity.HasKey(item => item.Id);
            entity.HasAlternateKey(item => new { item.Id, item.ProviderId });
            entity.Property(item => item.Id).ValueGeneratedNever();
            entity.Property(item => item.ProviderId).HasMaxLength(100).IsRequired();
            entity.Property(item => item.DisplayName).HasMaxLength(200).IsRequired();
            entity.Property(item => item.SettingsJson).HasMaxLength(8192).IsRequired().HasDefaultValue("{}");
            entity.Ignore(item => item.Scope);
            entity.Property(item => item.Revision).IsConcurrencyToken();
            entity.HasIndex(item => new { item.ProviderId, item.OwnerUserId });
            entity.HasIndex(item => item.CreatedByUserId);
            entity.HasOne<UserRecord>().WithMany()
                .HasForeignKey(item => item.OwnerUserId)
                .HasPrincipalKey(item => item.Id)
                .HasConstraintName("FK_provider_account_owner")
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<UserRecord>().WithMany()
                .HasForeignKey(item => item.CreatedByUserId)
                .HasConstraintName("FK_provider_account_creator")
                .OnDelete(DeleteBehavior.SetNull);
        });
    }

    private static void ConfigureSecrets(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SecretReferenceRecord>(entity =>
        {
            entity.ToTable("secret_references");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).ValueGeneratedNever();
            entity.Property(item => item.Purpose).HasMaxLength(200).IsRequired();
            entity.HasIndex(item => new { item.UserId, item.Purpose });
            entity.HasOne<UserRecord>().WithMany().HasForeignKey(item => item.UserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SecretVersionRecord>(entity =>
        {
            entity.ToTable("secret_versions");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).ValueGeneratedNever();
            entity.Property(item => item.KeyId).HasMaxLength(100).IsRequired();
            entity.Property(item => item.Nonce).IsRequired();
            entity.Property(item => item.Ciphertext).IsRequired();
            entity.Property(item => item.AuthenticationTag).IsRequired();
            entity.HasIndex(item => new { item.SecretReferenceId, item.Version }).IsUnique();
            entity.HasOne<SecretReferenceRecord>().WithMany()
                .HasForeignKey(item => item.SecretReferenceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ProviderAccountRecord>()
            .HasOne<SecretReferenceRecord>()
            .WithMany()
            .HasForeignKey(item => item.SecretReferenceId)
            .OnDelete(DeleteBehavior.Restrict);
    }

    private static void ConfigureJobs(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<DurableJobRecord>(entity =>
        {
            entity.ToTable("durable_jobs");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).ValueGeneratedNever();
            entity.Property(item => item.ScopeKey).HasMaxLength(100).IsRequired();
            entity.Property(item => item.Type).HasMaxLength(200).IsRequired();
            entity.Property(item => item.PayloadJson).IsRequired();
            entity.Property(item => item.PolicySnapshotJson).IsRequired();
            entity.Property(item => item.RequestFingerprint).HasMaxLength(64).IsRequired();
            entity.Property(item => item.ProviderCapability).HasMaxLength(100);
            entity.Property(item => item.CorrelationId).HasMaxLength(100).IsRequired();
            entity.Property(item => item.IdempotencyKey).HasMaxLength(300).IsRequired();
            entity.Property(item => item.State).HasConversion<string>().HasMaxLength(32);
            entity.Property(item => item.LastAttemptOutcome).HasMaxLength(50);
            entity.Property(item => item.LastErrorCode).HasMaxLength(100);
            entity.Property(item => item.LastErrorMessage).HasMaxLength(1000);
            entity.Property(item => item.Revision).IsConcurrencyToken();
            entity.HasIndex(item => new { item.ScopeKey, item.Type, item.IdempotencyKey }).IsUnique();
            // The owner index supports null-safe database lineage checks.
            entity.HasIndex(item => new { item.Id, item.OwnerUserId }).IsUnique()
                .HasDatabaseName("UX_durable_job_owner_lineage");
            entity.HasIndex(item => new { item.State, item.AvailableAt, item.Priority });
            entity.HasIndex(item => new { item.UpdatedAt, item.Id })
                .HasDatabaseName("IX_durable_job_updates");
            entity.HasIndex(item => item.OwnerUserId);
            entity.HasIndex(item => new { item.OwnerUserId, item.UpdatedAt, item.Id })
                .HasDatabaseName("IX_home_notable_jobs").HasFilter(Core.Operations.HomeActivityPolicy.Jobs);
            entity.HasOne<UserRecord>().WithMany()
                .HasForeignKey(item => item.OwnerUserId)
                .HasPrincipalKey(item => item.Id)
                .HasConstraintName("FK_durable_job_owner")
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ProviderAccountRecord>().WithMany().HasForeignKey(item => item.ProviderAccountId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static void ConfigureTrackIdentity(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CanonicalRecordingRecord>(entity =>
        {
            entity.ToTable("canonical_recordings");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).ValueGeneratedNever();
            entity.Property(item => item.Title).HasMaxLength(500).IsRequired();
            entity.Property(item => item.Disambiguation).HasMaxLength(500);
            entity.Property(item => item.PublicId).HasMaxLength(200).IsRequired();
            entity.Property(item => item.Revision).IsConcurrencyToken();
            entity.HasIndex(item => item.PublicId).IsUnique();
            entity.HasIndex(item => new { item.Title, item.Id });
            entity.HasOne<CanonicalRecordingRecord>().WithMany()
                .HasForeignKey(item => item.MergedIntoId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<UserRecord>().WithMany()
                .HasForeignKey(item => item.CreatedByUserId)
                .HasPrincipalKey(item => item.Id)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<RecordingIdentifierRecord>(entity =>
        {
            entity.ToTable("recording_identifiers");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).ValueGeneratedNever();
            entity.Property(item => item.Kind).HasMaxLength(32).IsRequired();
            entity.Property(item => item.Value).HasMaxLength(100).IsRequired();
            entity.Property(item => item.Source).HasMaxLength(100).IsRequired();
            entity.HasIndex(item => new { item.Kind, item.Value }).IsUnique();
            entity.HasIndex(item => new { item.RecordingId, item.Kind });
            entity.HasOne<CanonicalRecordingRecord>()
                .WithMany(item => item.Identifiers)
                .HasForeignKey(item => item.RecordingId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ProviderTrackIdentityRecord>(entity =>
        {
            entity.ToTable("provider_track_identities", table =>
            {
                table.HasCheckConstraint(
                    "CK_provider_track_identities_scope_shape",
                    "(\"Scope\" = 'Catalog' AND \"ProviderAccountId\" IS NULL) OR " +
                    "(\"Scope\" = 'Account' AND \"ProviderAccountId\" IS NOT NULL)");
                table.HasCheckConstraint(
                    "CK_provider_track_identities_track_only",
                    "\"ResourceKind\" = 'Track'");
                table.HasCheckConstraint(
                    "CK_provider_track_identities_verification",
                    "\"Verification\" IN ('Verified', 'Pinned')");
                table.HasCheckConstraint(
                    "CK_provider_track_identities_decision_version",
                    "\"DecisionVersion\" > 0");
                table.HasCheckConstraint(
                    "CK_provider_track_identities_external_hash",
                    "length(\"ExternalIdHash\") = 64");
            });
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).ValueGeneratedNever();
            entity.Property(item => item.ProviderId).HasMaxLength(100).IsRequired();
            entity.Property(item => item.ResourceKind).HasConversion<string>().HasMaxLength(50);
            entity.Property(item => item.CatalogNamespace).HasMaxLength(100).IsRequired();
            entity.Property(item => item.Scope).HasConversion<string>().HasMaxLength(32);
            entity.Property(item => item.ExternalId).HasMaxLength(500).IsRequired();
            entity.Property(item => item.ExternalIdHash).HasMaxLength(64).IsRequired();
            entity.Property(item => item.Verification).HasConversion<string>().HasMaxLength(32);
            entity.Property(item => item.VerificationMethod).HasMaxLength(50).IsRequired();
            entity.Property(item => item.Revision).IsConcurrencyToken();
            entity.HasIndex(item => item.CanonicalRecordingId);
            entity.HasIndex(item => new
            {
                item.ProviderId,
                item.ResourceKind,
                item.CatalogNamespace,
                item.ExternalIdHash
            }).IsUnique()
                .HasFilter("\"Scope\" = 'Catalog'")
                .HasDatabaseName("IX_provider_track_identity_catalog_exact");
            entity.HasIndex(item => new
            {
                item.ProviderId,
                item.ResourceKind,
                item.CatalogNamespace,
                item.ProviderAccountId,
                item.ExternalIdHash
            }).IsUnique()
                .HasFilter("\"Scope\" = 'Account'")
                .HasDatabaseName("IX_provider_track_identity_account_exact");
            entity.HasOne<CanonicalRecordingRecord>().WithMany()
                .HasForeignKey(item => item.CanonicalRecordingId)
                .HasPrincipalKey(item => item.Id)
                .HasConstraintName("FK_track_identity_canonical_recording")
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<ProviderAccountRecord>().WithMany()
                .HasForeignKey(item => new
                {
                    item.ProviderAccountId,
                    item.ProviderId
                })
                .HasPrincipalKey(item => new
                {
                    item.Id,
                    item.ProviderId
                })
                .HasConstraintName("FK_track_identity_provider_account")
                .OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static void ConfigureOperations(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AuditEventRecord>(entity =>
        {
            entity.ToTable("audit_events");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).ValueGeneratedNever();
            entity.Property(item => item.Category).HasMaxLength(100).IsRequired();
            entity.Property(item => item.Action).HasMaxLength(200).IsRequired();
            entity.Property(item => item.Outcome).HasMaxLength(100).IsRequired();
            entity.Property(item => item.CorrelationId).HasMaxLength(100).IsRequired();
            entity.Property(item => item.DetailsJson).IsRequired();
            entity.Property(item => item.SubjectType).HasMaxLength(100);
            entity.Property(item => item.SubjectId).HasMaxLength(300);
            entity.HasIndex(item => new { item.SubjectType, item.SubjectId, item.CreatedAt })
                .HasDatabaseName("IX_audit_subject_history");
            entity.HasIndex(item => new { item.CreatedAt, item.Id })
                .HasDatabaseName("IX_audit_event_updates");
            entity.HasIndex(item => item.ActorUserId);
            entity.HasIndex(item => new { item.ActorUserId, item.CreatedAt, item.Id })
                .HasDatabaseName("IX_home_notable_audits").HasFilter(Core.Operations.HomeActivityPolicy.Audits);
            entity.HasIndex(item => item.CorrelationId);
            entity.HasOne<UserRecord>().WithMany().HasForeignKey(item => item.ActorUserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<LegacyEnvImportRecord>(entity =>
        {
            entity.ToTable("legacy_env_imports");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).ValueGeneratedNever();
            entity.Property(item => item.SourceSha256).HasMaxLength(64).IsRequired();
            entity.Property(item => item.SchemaVersion).HasMaxLength(100).IsRequired();
            entity.Property(item => item.ResultJson).IsRequired();
            entity.Property(item => item.ProvenanceJson).IsRequired();
            entity.HasIndex(item => new { item.SourceSha256, item.SchemaVersion }).IsUnique();
            entity.HasIndex(item => item.AuditEventId).IsUnique();
            entity.HasOne<UserRecord>().WithMany()
                .HasForeignKey(item => item.ActorUserId)
                .HasPrincipalKey(item => item.Id)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<AuditEventRecord>().WithMany().HasForeignKey(item => item.AuditEventId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static void ConfigurePortableDateTimeOffsets(ModelBuilder modelBuilder)
    {
        // UTC ticks preserve lease comparisons and chronological ordering in SQLite.
        var required = new ValueConverter<DateTimeOffset, long>(
            value => value.UtcTicks,
            value => new DateTimeOffset(value, TimeSpan.Zero));
        var optional = new ValueConverter<DateTimeOffset?, long?>(
            value => value.HasValue ? value.Value.UtcTicks : null,
            value => value.HasValue ? new DateTimeOffset(value.Value, TimeSpan.Zero) : null);
        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
            {
                if (property.ClrType == typeof(DateTimeOffset))
                {
                    property.SetValueConverter(required);
                }
                else if (property.ClrType == typeof(DateTimeOffset?))
                {
                    property.SetValueConverter(optional);
                }
            }
        }
    }

    private void EnsureRecordingPublicIds()
    {
        foreach (var recording in ChangeTracker.Entries<CanonicalRecordingRecord>()
                     .Where(entry => entry.State == EntityState.Added)
                     .Select(entry => entry.Entity))
        {
            if (recording.Id == Guid.Empty) recording.Id = Guid.CreateVersion7();
            if (string.IsNullOrWhiteSpace(recording.PublicId))
                recording.PublicId = CanonicalRecordingRecord.DefaultPublicId(recording.Id);
        }
    }

    private void EnforceImmutableSnapshots()
    {
        foreach (var entry in ChangeTracker.Entries<FavoriteEventRecord>().Where(item => item.State == EntityState.Modified))
            if (entry.Property(item => item.IsRealProviderIntent).IsModified || entry.Property(item => item.SharedLinkId).IsModified ||
                entry.Property(item => item.SharedLifecycleVersion).IsModified)
                throw new InvalidOperationException("Accepted favorite scope is immutable.");
        if (ChangeTracker.Entries<ProviderFavoriteLinkMemberRecord>().Any(item => item.State == EntityState.Modified))
            throw new InvalidOperationException("Confirmed favorite membership is immutable.");
        foreach (var entry in ChangeTracker.Entries<ExternalMetadataSnapshotRecord>()
                     .Where(entry => entry.State == EntityState.Added))
        {
            Playlists.PersistenceGuard.ValidateSafeJson(entry.Entity.PayloadJson, nameof(ExternalMetadataSnapshotRecord.PayloadJson));
        }
        foreach (var entry in ChangeTracker.Entries<TrackMatchRecord>()
                     .Where(entry => entry.State is EntityState.Added or EntityState.Modified))
        {
            Playlists.PersistenceGuard.ValidateSafeJson(entry.Entity.CandidateResultsJson, nameof(TrackMatchRecord.CandidateResultsJson));
            Playlists.PersistenceGuard.ValidateSafeJson(entry.Entity.ReasonsJson, nameof(TrackMatchRecord.ReasonsJson));
            Playlists.PersistenceGuard.ValidateSafeJson(entry.Entity.WarningsJson, nameof(TrackMatchRecord.WarningsJson));
        }
        foreach (var entry in ChangeTracker.Entries<PlaylistSyncEntryResultRecord>()
                     .Where(entry => entry.State is EntityState.Added or EntityState.Modified))
        {
            Playlists.PersistenceGuard.ValidateSafeJson(entry.Entity.DetailsJson, nameof(PlaylistSyncEntryResultRecord.DetailsJson));
        }
        var changed = ChangeTracker.Entries()
            .FirstOrDefault(entry =>
                (entry.State is EntityState.Modified or EntityState.Deleted) &&
                (entry.Entity is ExternalMetadataSnapshotRecord or
                    PlaylistSourceSnapshotRecord or
                    PlaylistSourceEntryRecord) &&
                !(entry.State == EntityState.Modified &&
                  entry.Properties.Where(property => property.IsModified).All(property =>
                      entry.Entity is PlaylistSourceSnapshotRecord &&
                      property.Metadata.Name == nameof(PlaylistSourceSnapshotRecord.PublishedAt) ||
                      entry.Entity is PlaylistSourceEntryRecord &&
                      property.Metadata.Name == nameof(PlaylistSourceEntryRecord.PublishedTrackMatchId))));
        if (changed != null)
        {
            throw new InvalidOperationException(
                $"{changed.Metadata.ClrType.Name} is immutable; create a new snapshot version instead.");
        }
    }
}
