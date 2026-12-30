namespace allstarr.Core.Enrichment;

public sealed record ManagedMetadataArtifact(string Path, string ContentSha256)
{
    public string TargetRootPath { get; init; } = string.Empty;
    public string? FileSystemDeviceId { get; init; }
    public string? FileSystemFileId { get; init; }
    public string OperationFingerprint { get; init; } = string.Empty;
}

public interface IManagedMetadataWriteLease : IAsyncDisposable
{
    Task CommitAsync(CancellationToken cancellationToken);
}

public sealed record ManagedMetadataWriteResult(string ContentSha256, long Length, bool Reused)
{
    public string? FileSystemDeviceId { get; init; }
    public string? FileSystemFileId { get; init; }
    public uint? FileSystemLinkCount { get; init; }
    public IManagedMetadataWriteLease? Lease { get; init; }
}

public interface IManagedMetadataWriter
{
    Task<ManagedMetadataWriteResult> WriteAsync(
        ManagedMetadataArtifact artifact,
        IReadOnlyDictionary<string, string> tags,
        CancellationToken cancellationToken);
}
