namespace allstarr.Core.Storage;

public enum ExtensionPackageState
{
    Staged,
    ReviewRequired,
    Active,
    Disabled,
    RolledBack, // Read compatibility for historical package rows; never assigned by lifecycle operations.
    Uninstalled,
    Failed
}

public enum ExtensionPermissionDecision
{
    Pending,
    Approved,
    Denied
}

public sealed class ExtensionRegistryRecord
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string RegistryUrl { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Revision { get; set; }
}

public sealed class ExtensionPackageRecord
{
    public Guid Id { get; set; }
    public Guid? RegistryId { get; set; }
    public Guid? PreviousPackageId { get; set; }
    public string ExtensionId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string SdkVersion { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public string ContentSha256 { get; set; } = string.Empty;
    public string PackagePath { get; set; } = string.Empty;
    public string ManifestJson { get; set; } = "{}";
    public ExtensionPackageState State { get; set; }
    public string? FailureCode { get; set; }
    public DateTimeOffset StagedAt { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? DisabledAt { get; set; }
    /// <summary>
    /// Set on the package an update replaced: its files stay, so an administrator can go back to it. Only the last one is kept.
    /// </summary>
    public DateTimeOffset? KeptAt { get; set; }
    /// <summary>
    /// The version that isn't offered again until a newer one appears: the one an administrator went back from, or one
    /// that didn't work when the extension updated itself to it.
    /// </summary>
    public string? HeldVersion { get; set; }
    /// <summary>Whether <see cref="HeldVersion"/> is held because it didn't work.</summary>
    public bool HeldVersionFailed { get; set; }
    /// <summary>Whether this extension takes newer versions from its own catalog without being asked.</summary>
    public bool UpdatesItself { get; set; }
    public long Revision { get; set; }
}

public sealed class ExtensionPermissionReviewRecord
{
    public Guid Id { get; set; }
    public Guid ExtensionPackageId { get; set; }
    public string PermissionKind { get; set; } = string.Empty;
    public string PermissionValue { get; set; } = string.Empty;
    public bool Required { get; set; }
    public ExtensionPermissionDecision Decision { get; set; }
    public Guid? ReviewedByUserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
    public long Revision { get; set; }
}

public sealed class ExtensionLogRecord
{
    public Guid Id { get; set; }
    public Guid ExtensionPackageId { get; set; }
    public string ExtensionId { get; set; } = string.Empty;
    public string Level { get; set; } = string.Empty;
    public string EventCode { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string CorrelationId { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
