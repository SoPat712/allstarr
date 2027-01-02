using System.Text.Json;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Services.Local;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Playlists;

public sealed record WritablePlaylistMember(string OccurrenceId, string ItemId, Song? Song = null,
    string? NativeEntryId = null)
{
    public bool IsProvider => Song != null;
    [System.Text.Json.Serialization.JsonIgnore]
    public int? NativePosition { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PromotionSourceId { get; init; }
}

public sealed record WritablePlaylistState(IReadOnlyList<WritablePlaylistMember> Members)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTimeOffset? StoredAt { get; init; }
}

/// <summary>
/// The streamed songs a playlist holds beside the media server's own rows. <see cref="Seconds"/> leaves out songs whose
/// length isn't known; <see cref="LengthsKnown"/> says whether there are any.
/// </summary>
public sealed record StreamedPlaylistTotals(int Songs, long Seconds, bool LengthsKnown);

public sealed partial class WritablePlaylistMembership(
    IDbContextFactory<AllstarrDbContext> factory,
    IProtocolProviderGateway providers,
    ILibraryIndexService library)
{
    private const string ResourceKind = "playlist-membership";
    public const int MaximumSongsPerChange = 10_000;
    public const string TooManySongs = "A playlist change can name 10000 songs at most.";
    private const int KeptVersions = 2;
    private readonly SemaphoreSlim _writer = new(1, 1);

    public async Task<IDisposable> LockAsync(CancellationToken cancellationToken)
    {
        await _writer.WaitAsync(cancellationToken);
        return new WriterLease(_writer);
    }

    public async Task<WritablePlaylistState?> ReadAsync(ProtocolExecutionContext context, string playlistId,
        CancellationToken cancellationToken)
    {
        if (context.Actor == null) return null;
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var hash = Key(context, playlistId);
        var row = await db.ExternalMetadataSnapshots.AsNoTracking().Where(item =>
                item.ResourceKind == ResourceKind && item.ProviderId == "allstarr" && item.ExternalIdHash == hash &&
                item.Protocol == context.Protocol.ToString().ToLowerInvariant() && item.BackendInstanceId == context.BackendInstanceId)
            .OrderByDescending(item => item.SnapshotVersion).FirstOrDefaultAsync(cancellationToken);
        return row == null ? null : JsonSerializer.Deserialize<WritablePlaylistState>(row.PayloadJson)! with { StoredAt = row.RetrievedAt };
    }

    /// <summary>
    /// What streamed songs add to the media server's own count and length of each listed playlist. A streamed song the
    /// library has since gained still counts once: opening the playlist swaps the streamed row for the copy.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, StreamedPlaylistTotals>> ReadStreamedTotalsAsync(
        ProtocolExecutionContext context, IReadOnlyCollection<string> playlistIds, CancellationToken cancellationToken)
    {
        var totals = new Dictionary<string, StreamedPlaylistTotals>(StringComparer.Ordinal);
        if (context.Actor == null || playlistIds.Count == 0) return totals;
        var idsByHash = playlistIds.Distinct(StringComparer.Ordinal).ToLookup(id => Key(context, id), StringComparer.Ordinal);
        var hashes = idsByHash.Select(group => group.Key).ToArray();
        var protocol = context.Protocol.ToString().ToLowerInvariant();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        // Every edit adds a version, so the newest are picked before any member list is read.
        var saved = db.ExternalMetadataSnapshots.AsNoTracking().Where(item =>
            item.ResourceKind == ResourceKind && item.ProviderId == "allstarr" && item.Protocol == protocol &&
            item.BackendInstanceId == context.BackendInstanceId && EF.Parameter(hashes).Contains(item.ExternalIdHash));
        var newest = saved.GroupBy(item => item.ExternalIdHash)
            .Select(group => new { Hash = group.Key, Version = group.Max(item => item.SnapshotVersion) });
        var rows = await saved.Join(newest, item => new { Hash = item.ExternalIdHash, Version = item.SnapshotVersion },
            latest => latest, (item, _) => new { item.ExternalIdHash, item.PayloadJson }).ToArrayAsync(cancellationToken);
        foreach (var row in rows)
        {
            var streamed = JsonSerializer.Deserialize<StoredMembers>(row.PayloadJson)!.Members
                .Select(member => member.Song).OfType<StoredSong>().ToArray();
            if (streamed.Length == 0) continue;
            var total = new StreamedPlaylistTotals(streamed.Length, streamed.Sum(song => (long)Math.Max(0, song.Duration ?? 0)),
                streamed.All(song => song.Duration is > 0));
            foreach (var id in idsByHash[row.ExternalIdHash]) totals[id] = total;
        }
        return totals;
    }

    public async Task<WritablePlaylistState> PreferLibraryCopiesAsync(ProtocolExecutionContext context,
        WritablePlaylistState saved, CancellationToken token)
    {
        var streamed = saved.Members.Where(item => item.IsProvider).Select(item => item.ItemId).Distinct(StringComparer.Ordinal)
            .Select(id => new LibraryRecordingLookup(id, null, null, null, null)).ToArray();
        if (streamed.Length == 0) return saved;
        var copies = await library.ResolveKnownTracksAsync(context, streamed, token);
        return saved with
        {
            Members = saved.Members.Select(item => copies.GetValueOrDefault(item.ItemId) is { } native
            ? item with { ItemId = native, Song = null, NativeEntryId = null, PromotionSourceId = item.ItemId } : item).ToArray()
        };
    }

    public async Task SaveAsync(ProtocolExecutionContext context, string playlistId,
        IReadOnlyList<WritablePlaylistMember> members, CancellationToken cancellationToken)
    {
        var owner = context.RequireActor().EffectiveUserId ?? throw new UnauthorizedAccessException();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var hash = Key(context, playlistId);
        var versions = db.ExternalMetadataSnapshots.Where(item => item.ResourceKind == ResourceKind &&
            item.ProviderId == "allstarr" && item.ExternalIdHash == hash);
        var version = await versions.Select(item => (int?)item.SnapshotVersion).MaxAsync(cancellationToken) ?? 0;
        var payload = JsonSerializer.Serialize(new WritablePlaylistState(members));
        db.ExternalMetadataSnapshots.Add(new()
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = owner,
            BackendInstanceId = context.BackendInstanceId,
            BackendPrincipalId = context.VerifiedBackendPrincipalId,
            Protocol = context.Protocol.ToString().ToLowerInvariant(),
            ProviderId = "allstarr",
            ResourceKind = ResourceKind,
            ExternalIdHash = hash,
            SnapshotVersion = version + 1,
            ProviderRevision = (version + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
            PayloadJson = payload,
            PayloadSha256 = CanonicalCatalogKeys.Hash(payload),
            CorrelationId = context.CorrelationId,
            RetrievedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(cancellationToken);
        await PlaylistSnapshotRetention.PruneDocumentsAsync(versions.Where(item => item.SnapshotVersion <= version + 1 - KeptVersions), cancellationToken);
    }

    public async Task ForgetSyntheticDeletedPlaylistAsync(ProtocolExecutionContext context, string playlistId,
        CancellationToken cancellationToken)
    {
        if (context.IsReadOnly) throw new UnauthorizedAccessException("Temporary playlist cleanup requires a writable listener context.");
        var owner = context.RequireActor().EffectiveUserId ?? throw new UnauthorizedAccessException();
        var protocol = context.Protocol.ToString().ToLowerInvariant();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        if (!await db.Users.AnyAsync(user => user.Id == owner && user.IsSynthetic && user.BackendType == protocol &&
                user.BackendInstanceId == context.BackendInstanceId && user.BackendPrincipalId == context.VerifiedBackendPrincipalId, cancellationToken))
            throw new UnauthorizedAccessException("Temporary playlist cleanup requires the dedicated test listener.");
        var hash = Key(context, playlistId);
        await db.ExternalMetadataSnapshots.Where(item => item.OwnerUserId == owner && item.ProviderId == "allstarr" &&
                item.ResourceKind == ResourceKind && item.ExternalIdHash == hash && item.Protocol == protocol &&
                item.BackendInstanceId == context.BackendInstanceId && item.BackendPrincipalId == context.VerifiedBackendPrincipalId)
            .ExecuteDeleteAsync(cancellationToken);
        db.InvalidateFeedReads(owner);
    }

    /// <summary>The songs a change names. Services are asked for them, so this comes before <see cref="LockAsync"/>.</summary>
    public async Task<IReadOnlyList<WritablePlaylistMember>> ResolveAsync(ProtocolExecutionContext context,
        IReadOnlyList<string> itemIds, CancellationToken cancellationToken)
    {
        if (itemIds.Count > MaximumSongsPerChange) throw new ArgumentException(TooManySongs);
        var result = new List<WritablePlaylistMember>();
        var resolved = new Dictionary<string, (string Id, Song? Song)>(StringComparer.Ordinal);
        foreach (var id in itemIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!resolved.TryGetValue(id, out var value))
            {
                var parsed = LocalLibraryService.ParseExternalResource(id);
                if (!parsed.isExternal)
                {
                    if (id.StartsWith("ext-", StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("Invalid playlist song identifier.");
                    value = (id, null);
                }
                else
                {
                    _ = context.RequireActor();
                    if (parsed.type != "song") throw new ArgumentException("Playlists require song identifiers.");
                    var nativeId = await library.ResolveKnownTrackAsync(context, id, cancellationToken);
                    if (nativeId != null) value = (nativeId, null);
                    else
                    {
                        var song = await providers.GetSongAsync(context, parsed.provider!, parsed.externalId!)
                            ?? throw new ArgumentException("A playlist song is unavailable.");
                        // Membership retains metadata and stable identities, never expiring media URLs.
                        song = JsonSerializer.Deserialize<Song>(JsonSerializer.Serialize(song))!;
                        song.Id = id;
                        song.CoverArtUrl = null;
                        song.CoverArtUrlLarge = null;
                        song.LocalPath = null;
                        song.JellyfinMetadata = null;
                        value = (id, song);
                    }
                }
                resolved.Add(id, value);
            }
            result.Add(new(Guid.CreateVersion7().ToString("N"), value.Id, value.Song));
        }
        return result;
    }

    public static IReadOnlyList<WritablePlaylistMember> PreserveOccurrences(IReadOnlyList<WritablePlaylistMember> current,
        IReadOnlyList<WritablePlaylistMember> requested)
    {
        var previous = current.GroupBy(member => (member.ItemId, member.IsProvider))
            .ToDictionary(group => group.Key, group => new Queue<WritablePlaylistMember>(group));
        return requested.Select(member => previous.TryGetValue((member.ItemId, member.IsProvider), out var copies) &&
            copies.TryDequeue(out var existing)
            ? member with { OccurrenceId = existing.OccurrenceId, NativeEntryId = existing.NativeEntryId }
            : member).ToArray();
    }

    public static IReadOnlyList<WritablePlaylistMember> Reconcile(WritablePlaylistState? saved,
        IReadOnlyList<WritablePlaylistMember> native)
    {
        if (saved == null) return native;
        var remaining = native.ToList();
        var reserved = saved.Members.Where(item => item.PromotionSourceId == null && item.NativeEntryId != null)
            .Select(item => item.NativeEntryId).ToHashSet(StringComparer.Ordinal);
        var result = new List<WritablePlaylistMember>();
        foreach (var member in saved.Members)
        {
            if (member.IsProvider) { result.Add(member); continue; }
            var index = member.NativeEntryId == null ? -1 : remaining.FindIndex(item => item.NativeEntryId == member.NativeEntryId);
            if (index < 0) index = remaining.FindIndex(item => SameNativeId(item.ItemId, member.ItemId) &&
                (member.PromotionSourceId == null || !reserved.Contains(item.NativeEntryId)));
            if (index < 0)
            {
                if (member.PromotionSourceId != null) result.Add(member);
                continue;
            }
            var current = remaining[index];
            remaining.RemoveAt(index);
            result.Add(current with { OccurrenceId = current.NativeEntryId ?? member.OccurrenceId });
        }
        var used = result.Select(member => member.OccurrenceId).ToHashSet(StringComparer.Ordinal);
        foreach (var member in remaining)
        {
            var occurrence = member.OccurrenceId;
            while (!used.Add(occurrence)) occurrence += "-untracked";
            result.Add(member with { OccurrenceId = occurrence });
        }
        return result;
    }

    public static bool HasProviderIds(IEnumerable<string> ids) => ids.Any(id => id.StartsWith("ext-", StringComparison.OrdinalIgnoreCase));
    private static bool SameNativeId(string left, string right) => left == right ||
        Guid.TryParse(left, out var leftId) && Guid.TryParse(right, out var rightId) && leftId == rightId;
    internal static string Key(ProtocolExecutionContext context, string id)
    {
        if (context.Protocol == ProtocolKind.Jellyfin && Guid.TryParse(id, out var guid)) id = guid.ToString("N");
        return CanonicalCatalogKeys.Hash($"{context.Protocol}\n{context.BackendInstanceId}\n{id}");
    }
    // The parts of a saved member a list needs; the rest of its song details are skipped.
    private sealed record StoredMembers(IReadOnlyList<StoredMember> Members);
    private sealed record StoredMember(StoredSong? Song);
    private sealed record StoredSong(int? Duration);
    private sealed class WriterLease(SemaphoreSlim writer) : IDisposable
    {
        public void Dispose() => writer.Release();
    }
}
