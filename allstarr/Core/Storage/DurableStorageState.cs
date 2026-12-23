namespace allstarr.Core.Storage;

public enum DurableStorageReadiness
{
    Initializing,
    Ready,
    Unavailable,
    SchemaIncompatible
}

public sealed record DurableStorageSnapshot(
    DurableStorageProvider Provider,
    DurableStorageReadiness Readiness,
    string? SchemaVersion,
    string? ErrorCode,
    DateTimeOffset CheckedAt);

public sealed class DurableStorageState
{
    private readonly object _gate = new();
    private DurableStorageSnapshot _snapshot;

    public DurableStorageState(StorageOptions options)
    {
        _snapshot = new DurableStorageSnapshot(
            options.ParseProvider(),
            DurableStorageReadiness.Initializing,
            null,
            null,
            DateTimeOffset.UtcNow);
    }

    /// <summary>When the whole database was last read to look for damage; a clean stop passes it on to the next start.</summary>
    internal DateTimeOffset? IntegrityCheckedAt { get; set; }

    public DurableStorageSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return _snapshot;
        }
    }

    public void Set(
        DurableStorageReadiness readiness,
        string? schemaVersion = null,
        string? errorCode = null)
    {
        lock (_gate)
        {
            _snapshot = _snapshot with
            {
                Readiness = readiness,
                SchemaVersion = schemaVersion,
                ErrorCode = errorCode,
                CheckedAt = DateTimeOffset.UtcNow
            };
        }
    }
}
