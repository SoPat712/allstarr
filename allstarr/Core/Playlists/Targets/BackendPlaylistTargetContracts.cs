using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace allstarr.Core.Playlists.Targets;

public enum BackendPlaylistFamily
{
    Jellyfin,
    Subsonic
}

public enum BackendPlaylistWriteMode
{
    Reconcile,
    Recreate
}

public enum BackendPlaylistTargetStatus
{
    Success,
    NotFound,
    Conflict,
    Unsupported,
    Unauthorized,
    BackendFailure,
    Cancelled
}

public sealed record BackendPlaylistTargetCapabilities(
    bool CanCreate,
    bool CanReadMembership,
    bool CanReconcileMembership,
    bool PreservesRequestedOrder,
    bool CanWriteName,
    bool CanWriteDescription,
    bool CanWriteArtwork,
    bool HasNativeRevision,
    bool HasStagedReplacement);

public sealed record BackendPlaylistTargetContext
{
    public BackendPlaylistTargetContext(
        string backendInstanceId,
        string verifiedPrincipalId,
        string? credentialReference = null)
    {
        BackendInstanceId = Required(backendInstanceId, nameof(backendInstanceId));
        VerifiedPrincipalId = Required(verifiedPrincipalId, nameof(verifiedPrincipalId));
        CredentialReference = string.IsNullOrWhiteSpace(credentialReference) ? null : credentialReference.Trim();
    }

    public string BackendInstanceId { get; }
    public string VerifiedPrincipalId { get; }
    public string? CredentialReference { get; }
    internal bool UseConfiguredAuthentication { get; init; }
    internal BackendPlaylistAuthentication? AuthenticationOverride { get; init; }

    private static string Required(string value, string parameterName) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("A non-empty value is required.", parameterName)
            : value.Trim();
}

public sealed record BackendPlaylistMember
{
    public BackendPlaylistMember(
        string backendItemId,
        string? entryId = null,
        long? durationMilliseconds = null,
        string? nativeEntryJson = null)
    {
        BackendItemId = string.IsNullOrWhiteSpace(backendItemId)
            ? throw new ArgumentException("A backend item ID is required.", nameof(backendItemId))
            : backendItemId;
        if (durationMilliseconds is <= 0)
            throw new ArgumentOutOfRangeException(nameof(durationMilliseconds));
        EntryId = entryId;
        DurationMilliseconds = durationMilliseconds;
        NativeEntryJson = nativeEntryJson;
    }

    public string BackendItemId { get; }
    public string? EntryId { get; }
    public long? DurationMilliseconds { get; }
    public string? NativeEntryJson { get; }
}

/// <summary>
/// Resolves backend authentication just in time. Durable requests retain only a credential reference;
/// the returned values are ephemeral and must never be copied into job state or logs.
/// </summary>
public interface IBackendPlaylistAuthenticationResolver
{
    ValueTask<BackendPlaylistAuthentication> ResolveAsync(
        BackendPlaylistTargetContext context,
        CancellationToken cancellationToken);

    ValueTask<BackendPlaylistAuthentication> ResolveReadAsync(
        BackendPlaylistTargetContext context,
        CancellationToken cancellationToken) => ResolveAsync(context, cancellationToken);
}

public sealed record BackendPlaylistAuthentication(
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyList<KeyValuePair<string, string>> FormParameters)
{
    public static BackendPlaylistAuthentication None { get; } = new(
        new Dictionary<string, string>(), []);

    // A server credential without a user can add and read items, but cannot reorder or remove them.
    public bool ActsAsUser { get; init; } = true;
}

public sealed record BackendPlaylistSnapshot(
    string BackendPlaylistId,
    string Name,
    IReadOnlyList<BackendPlaylistMember> Members,
    string Fingerprint,
    string? NativeRevision = null,
    string? Description = null,
    string? ArtworkReference = null,
    int? ReportedTrackCount = null,
    long? DurationMilliseconds = null)
{
    public string? Owner { get; init; }
    public bool? IsPublic { get; init; }

    public static string ComputeFingerprint(
        string playlistId,
        string name,
        IEnumerable<BackendPlaylistMember> members,
        string? description = null,
        string? artworkReference = null)
    {
        var canonical = string.Join('\n', new[] { playlistId, name, description ?? "", artworkReference ?? "" }
            .Concat(members.Select(member => $"{member.BackendItemId}\u001f{member.EntryId}")));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }
}

public sealed record BackendPlaylistSummary(
    string BackendPlaylistId,
    string Name,
    int? TrackCount = null,
    string? Description = null,
    string? ArtworkReference = null,
    bool Writable = true,
    DateTimeOffset? CreatedAt = null);

public sealed record BackendPlaylistArtwork(byte[] Bytes, string ContentType);

public sealed record BackendPlaylistMetadata(
    string Name,
    string? Description = null,
    byte[]? Artwork = null,
    string? ArtworkContentType = null)
{
    public bool Private { get; init; }
}

public sealed record BackendPlaylistWriteRequest
{
    public BackendPlaylistWriteRequest(
        BackendPlaylistWriteMode mode,
        BackendPlaylistMetadata metadata,
        IEnumerable<string> orderedBackendItemIds,
        string idempotencyKey,
        string? backendPlaylistId = null,
        string? expectedRevision = null,
        string? expectedFingerprint = null,
        IEnumerable<string>? syncOwnedBackendItemIds = null,
        bool removeStaleSyncOwnedItems = false,
        string? recoveryPlaylistId = null,
        bool preserveDuplicateItems = false)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        Metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        if (string.IsNullOrWhiteSpace(metadata.Name)) throw new ArgumentException("A playlist name is required.", nameof(metadata));
        Mode = mode;
        var orderedIds = orderedBackendItemIds.Where(id => !string.IsNullOrWhiteSpace(id));
        OrderedBackendItemIds = (preserveDuplicateItems ? orderedIds : orderedIds.Distinct(StringComparer.Ordinal)).ToArray();
        IdempotencyKey = string.IsNullOrWhiteSpace(idempotencyKey)
            ? throw new ArgumentException("An idempotency key is required.", nameof(idempotencyKey))
            : idempotencyKey;
        BackendPlaylistId = backendPlaylistId;
        ExpectedRevision = expectedRevision;
        ExpectedFingerprint = expectedFingerprint;
        SyncOwnedBackendItemIds = (syncOwnedBackendItemIds ?? [])
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        RemoveStaleSyncOwnedItems = removeStaleSyncOwnedItems;
        RecoveryPlaylistId = string.IsNullOrWhiteSpace(recoveryPlaylistId) ? null : recoveryPlaylistId;
    }

    public bool PreserveExistingOrder { get; init; }
    public BackendPlaylistWriteMode Mode { get; }
    public BackendPlaylistMetadata Metadata { get; }
    public IReadOnlyList<string> OrderedBackendItemIds { get; }
    public string IdempotencyKey { get; }
    public string? BackendPlaylistId { get; }
    public string? ExpectedRevision { get; }
    public string? ExpectedFingerprint { get; }
    public IReadOnlyList<string> SyncOwnedBackendItemIds { get; }
    public bool RemoveStaleSyncOwnedItems { get; }
    public string? RecoveryPlaylistId { get; }

    /// <summary>
    /// The playlist this write asks for, given what it holds now: the requested songs in order, then everything else in
    /// its current order. A requested song uses its first entry; a sync-owned song being removed loses one entry. Any other
    /// copy of a song stays, since the sync only ever adds a song once and the rest were put there by the listener.
    /// </summary>
    public IReadOnlyList<string> FinalOrder(IEnumerable<string> currentItemIds)
    {
        var consumed = OrderedBackendItemIds.ToHashSet(StringComparer.Ordinal);
        if (RemoveStaleSyncOwnedItems) consumed.UnionWith(SyncOwnedBackendItemIds);
        return OrderedBackendItemIds.Concat(currentItemIds.Where(id => !consumed.Remove(id))).ToArray();
    }
}

public sealed record BackendPlaylistTargetResult<T>(
    BackendPlaylistTargetStatus Status,
    T? Value = default,
    HttpStatusCode? UpstreamStatus = null,
    string? ErrorCode = null,
    string? RecoveryPlaylistId = null)
{
    public bool IsSuccess => Status == BackendPlaylistTargetStatus.Success;
}

public sealed record BackendPlaylistWriteReceipt(
    BackendPlaylistSnapshot Snapshot,
    bool Changed,
    IReadOnlyList<string> UnsupportedMetadataFields,
    bool ReplacementRequiresCleanup = false,
    string? ReplacedPlaylistId = null);

public interface IBackendPlaylistTarget
{
    Task<BackendPlaylistTargetResult<bool>> DeleteAsync(BackendPlaylistTargetContext context,
        string backendPlaylistId, CancellationToken cancellationToken) =>
        Task.FromResult(new BackendPlaylistTargetResult<bool>(BackendPlaylistTargetStatus.Unsupported));
    Task<BackendPlaylistTargetResult<bool>> WriteArtworkOnlyAsync(BackendPlaylistTargetContext context,
        string backendPlaylistId, BackendPlaylistArtwork artwork, CancellationToken cancellationToken) =>
        Task.FromResult(new BackendPlaylistTargetResult<bool>(BackendPlaylistTargetStatus.Unsupported));
    BackendPlaylistFamily Family { get; }
    BackendPlaylistTargetCapabilities Capabilities { get; }

    Task<BackendPlaylistTargetResult<IReadOnlyList<BackendPlaylistSummary>>> ListAsync(
        BackendPlaylistTargetContext context,
        string? query,
        int limit,
        CancellationToken cancellationToken);

    async Task<BackendPlaylistTargetResult<IReadOnlyList<BackendPlaylistSummary>>> ListPageAsync(
        BackendPlaylistTargetContext context,
        string? query,
        int offset,
        int limit,
        CancellationToken cancellationToken)
    {
        offset = Math.Max(0, offset);
        limit = Math.Clamp(limit, 1, 200);
        var requested = Math.Min(10_000, checked(offset + limit));
        var result = await ListAsync(context, query, requested, cancellationToken);
        return !result.IsSuccess || result.Value == null
            ? result
            : result with { Value = result.Value.Skip(offset).Take(limit).ToArray() };
    }

    Task<BackendPlaylistTargetResult<BackendPlaylistArtwork>> ReadArtworkAsync(
        BackendPlaylistTargetContext context,
        string backendPlaylistId,
        string? artworkReference,
        CancellationToken cancellationToken);

    Task<BackendPlaylistTargetResult<BackendPlaylistSnapshot?>> FindByNameAsync(
        BackendPlaylistTargetContext context,
        string name,
        CancellationToken cancellationToken);

    Task<BackendPlaylistTargetResult<BackendPlaylistSnapshot>> ReadAsync(
        BackendPlaylistTargetContext context,
        string backendPlaylistId,
        CancellationToken cancellationToken);

    Task<bool> CanWriteAsync(BackendPlaylistTargetContext context, string backendPlaylistId,
        CancellationToken cancellationToken) => Task.FromResult(false);

    Task<BackendPlaylistTargetResult<IReadOnlyList<BackendPlaylistMember>>> ReadItemsAsync(
        BackendPlaylistTargetContext context,
        IReadOnlyList<string> backendItemIds,
        CancellationToken cancellationToken) =>
        Task.FromResult(new BackendPlaylistTargetResult<IReadOnlyList<BackendPlaylistMember>>(
            BackendPlaylistTargetStatus.Unsupported,
            ErrorCode: "native-item-read-unsupported"));

    Task<bool> FavoriteAsync(BackendPlaylistTargetContext context, string backendItemId, CancellationToken cancellationToken) => Task.FromResult(false);
    Task<bool> UnfavoriteAsync(BackendPlaylistTargetContext context, string backendItemId, CancellationToken cancellationToken) => Task.FromResult(false);

    Task<BackendPlaylistTargetResult<BackendPlaylistWriteReceipt>> WriteAsync(
        BackendPlaylistTargetContext context,
        BackendPlaylistWriteRequest request,
        CancellationToken cancellationToken);
}
