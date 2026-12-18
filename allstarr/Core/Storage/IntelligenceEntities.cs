namespace allstarr.Core.Intelligence;

public enum ListeningEventState { Playing, Completed, Skipped, Abandoned }

public sealed class IntelligencePolicyRecord
{
    public Guid Id { get; set; }
    public Guid OwnerUserId { get; set; }
    public string Protocol { get; set; } = ""; public string BackendInstanceId { get; set; } = "";
    public bool Enabled { get; set; }
    public Guid? TargetCredentialReferenceId { get; set; }
    public int RetentionDays { get; set; } = 0; public string AllowedSignalTypesJson { get; set; } = "[]";
    public string EnabledProvidersJson { get; set; } = "[]"; public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Revision { get; set; }
}
public sealed class ListeningIntakeTokenRecord
{
    public Guid Id { get; set; }
    public Guid OwnerUserId { get; set; }
    public string Protocol { get; set; } = "";
    public string BackendInstanceId { get; set; } = "";
    public Guid SecretReferenceId { get; set; }
    public bool RelayExternally { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}
public sealed class ListeningEventRecord
{
    public Guid Id { get; set; }
    public Guid OwnerUserId { get; set; }
    public string Protocol { get; set; } = "";
    public string BackendInstanceId { get; set; } = "";
    public string OccurrenceKey { get; set; } = "";
    public ListeningEventState State { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? ListenedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long? PositionTicks { get; set; }
    public long? ResumePositionTicks { get; set; }
    public long? DurationMilliseconds { get; set; }
    public string? ClientClass { get; set; }
    public string? DeviceClass { get; set; }
    public string SourceKind { get; set; } = "protocol";
    public string? ImportProvenance { get; set; }
    public string TrackReference { get; set; } = "";
    public string? Title { get; set; }
    public string? Artist { get; set; }
    public string? Album { get; set; }
    public string? AlbumArtist { get; set; }
    public string? RecordingMusicBrainzId { get; set; }
    public string? Isrc { get; set; }
    public MusicBrainzEnrichmentState MusicBrainzEnrichmentState { get; set; }
    public double? MusicBrainzEnrichmentConfidence { get; set; }
    public string? MusicBrainzSourceRevision { get; set; }
    public string? MusicBrainzFactsJson { get; set; }
    public DateTimeOffset? MusicBrainzEnrichedAt { get; set; }
    public int? TrackNumber { get; set; }
    public bool ChosenByUser { get; set; } = true;
    public Guid? CanonicalRecordingId { get; set; }
    public Guid? LibraryTrackId { get; set; }
    public string? ProviderId { get; set; }
    public Guid? ProviderAccountId { get; set; }
    public Guid? ProviderTrackIdentityId { get; set; }
    public string? ProviderTrackReference { get; set; }
    public long Revision { get; set; }
}

public enum MusicBrainzEnrichmentState
{
    NotRequested,
    Pending,
    Resolved,
    Unresolved,
    Failed
}
