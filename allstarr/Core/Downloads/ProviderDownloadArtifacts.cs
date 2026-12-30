using allstarr.Providers.Contracts;
using System.Text.Json.Serialization;

namespace allstarr.Core.Downloads;

public enum ProviderDownloadArtifactState { Pending, Verified, Placed, Failed }

public sealed class ProviderDownloadWorkspaceEntity
{
    public Guid Id { get; set; }
    public string WorkspaceId { get; set; } = string.Empty;
    public Guid? OwnerUserId { get; set; }
    public Guid DurableJobId { get; set; }
    public string ProviderId { get; set; } = string.Empty;
    public Guid? ProviderAccountId { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public long Revision { get; set; }
}

public sealed class ProviderDownloadArtifactEntity
{
    public Guid Id { get; set; }
    public Guid WorkspaceRecordId { get; set; }
    public string WorkspaceId { get; set; } = string.Empty;
    public Guid? OwnerUserId { get; set; }
    public Guid DurableJobId { get; set; }
    public string ProviderId { get; set; } = string.Empty;
    public Guid? ProviderAccountId { get; set; }
    public string? SourceExternalTrackId { get; set; }
    public long? SourceAccountRevision { get; set; }
    public string ProviderArtifactId { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public string ContentSha256 { get; set; } = string.Empty;
    public long Length { get; set; }
    public string? QualityCheckJson { get; set; }
    public string? MimeType { get; set; }
    public string? Container { get; set; }
    public string? Codec { get; set; }
    public int? Bitrate { get; set; }
    public int? SampleRate { get; set; }
    public int? BitDepth { get; set; }
    public int? Channels { get; set; }
    public ProviderDownloadArtifactState State { get; set; }
    public Guid? ManagedFileId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset VerifiedAt { get; set; }
    public DateTimeOffset? PlacedAt { get; set; }
    public DateTimeOffset? SupersededAt { get; set; }
    public long Revision { get; set; }
}

public sealed record ProviderDownloadWorkspaceRequest(Guid? OwnerUserId, Guid DurableJobId,
    string ProviderId, Guid? ProviderAccountId, string IdempotencyKey)
{
    public long? MaximumBytes { get; init; }
}

public sealed record ProviderDownloadWorkspace(Guid RecordId, ProviderManagedWorkspaceReference Reference);

public sealed record ProviderTransientDownloadWorkspace(
    ProviderManagedWorkspaceReference Reference,
    Guid DurableJobId);

public sealed record ProviderTransientDownloadArtifact(
    string SourcePath,
    long Length,
    ProviderMediaFormat Media);

public sealed record ProviderDownloadArtifactWriteRequest(
    ProviderManagedWorkspaceReference Workspace,
    Guid DurableJobId,
    string ProviderId,
    string ArtifactId,
    Stream Content,
    long MaximumBytes)
{
    public long? ExpectedBytes { get; init; }
    public Action<long, long?>? Progress { get; init; }
}

public sealed record ProviderDownloadArtifactProduceRequest(
    ProviderManagedWorkspaceReference Workspace,
    Guid DurableJobId,
    string ProviderId,
    string ArtifactId,
    long MaximumBytes,
    Func<Stream, CancellationToken, Task> Produce)
{
    public long? ExpectedBytes { get; init; }
    public Action<long, long?>? Progress { get; init; }
}

public sealed record ProviderDownloadArtifactWriteResult(
    string ArtifactId,
    string Sha256,
    long SizeBytes);

public sealed record VerifiedProviderDownloadArtifact(Guid Id, Guid WorkspaceRecordId, [property: JsonIgnore] string SourcePath,
    string ContentSha256, long Length, Guid? OwnerUserId, Guid DurableJobId,
    string ProviderId, Guid? ProviderAccountId, ProviderDownloadArtifactState State, Guid? ManagedFileId)
{
    public string? SourceExternalTrackId { get; init; }
    public long? SourceAccountRevision { get; init; }
    public string? MimeType { get; init; }
    public string? Container { get; init; }
    public string? Codec { get; init; }
    public int? Bitrate { get; init; }
    public int? SampleRate { get; init; }
    public int? BitDepth { get; init; }
    public int? Channels { get; init; }
}

public sealed class ProviderDownloadWorkspaceOptions
{
    public const string SectionName = "Downloads:Workspace";
    public string RootPath { get; set; } = "./downloads/workspaces";
    public long MaximumArtifactBytes { get; set; } = 2L * 1024 * 1024 * 1024;
}

public interface IProviderDownloadArtifactStore
{
    Task<ProviderDownloadWorkspaceEntity> CreateWorkspaceAsync(ProviderDownloadWorkspaceEntity workspace, CancellationToken cancellationToken);
    Task<ProviderDownloadWorkspaceEntity?> GetWorkspaceAsync(string workspaceId, CancellationToken cancellationToken);
    Task<ProviderDownloadArtifactEntity> AddVerifiedAsync(ProviderDownloadArtifactEntity artifact, CancellationToken cancellationToken);
    Task<ProviderDownloadArtifactEntity?> FindByJobAsync(Guid durableJobId, string providerId, CancellationToken cancellationToken);
    Task<bool> SupersedeAsync(VerifiedProviderDownloadArtifact expected, long accountRevision, int attempt,
        DateTimeOffset now, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProviderDownloadWorkspaceEntity>> FindDiscardableWorkspacesAsync(Guid ownerUserId,
        Guid durableJobId, string? providerId, CancellationToken cancellationToken,
        ProviderDownloadWorkspaceRequest? legacyWorkspace = null);
    /// <summary>
    /// Lets go of the downloads whose job ended before <paramref name="endedBefore"/> and that nothing unfinished needs.
    /// From then on <see cref="FindByJobAsync"/> doesn't return them, and their files can go. A store that can't tell
    /// keeps every one.
    /// </summary>
    Task<ProviderDownloadWorkspaceRelease> ReleaseFinishedWorkspacesAsync(IReadOnlyCollection<string> workspaceIds,
        DateTimeOffset endedBefore, DateTimeOffset now, CancellationToken cancellationToken) =>
        Task.FromResult(new ProviderDownloadWorkspaceRelease(workspaceIds.ToHashSet(), new HashSet<string>()));
    Task MarkPlacedAsync(Guid artifactId, Guid managedFileId, CancellationToken cancellationToken);
}
