using System.Text.Json;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

public sealed partial class LibraryIndexService
{
    private readonly Dictionary<string, OwnershipEntry> _ownershipCandidates = new(StringComparer.Ordinal);
    private sealed record OwnershipCandidates(LibraryTrackRecord[] Tracks, TrackMatchCandidateSet Candidates, LibraryTrackWords Words);
    private sealed record OwnershipEntry(long Revision, Lazy<Task<OwnershipCandidates>> Work);

    public async Task WarmOwnershipAsync(ProtocolExecutionContext context, CancellationToken cancellationToken = default)
    {
        if (context.Principal == null) return;
        EnsureStorageReady();
        var access = await _libraryAccess.ResolveAsync(context, cancellationToken);
        if (!access.Succeeded || access.LibraryIds.Length == 0) return;
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await RequireUserAsync(db, context.Principal, cancellationToken);
        await OwnershipCandidatesAsync(context, access, cancellationToken);
    }

    /// <summary>
    /// Library songs whose title and artist hold every word of a search, read from the ownership candidates kept in memory
    /// for the library's current revision; songs the media server no longer has are not among them. Search is typed live,
    /// so this never waits for those candidates: until warm-up or a search's own-copy check has built them for the current
    /// revision, it finds nothing.
    /// </summary>
    public async Task<LibraryWordMatch[]> FindByWordsAsync(ProtocolExecutionContext context, string query, int limit,
        CancellationToken cancellationToken = default) =>
        await ReadyWordsAsync(context, query, limit, cancellationToken) is { } words ? words.Find(query, limit) : [];

    /// <inheritdoc cref="ILibraryIndexService.FindNamesAsync"/>
    /// <remarks>Like <see cref="FindByWordsAsync"/>, it finds nothing until the library's current revision is read.</remarks>
    public async Task<LibraryNameMatch> FindNamesAsync(ProtocolExecutionContext context, string query, int limit,
        CancellationToken cancellationToken = default) =>
        await ReadyWordsAsync(context, query, limit, cancellationToken) is { } words ? words.FindNames(query, limit) : LibraryNameMatch.None;

    private async Task<LibraryTrackWords?> ReadyWordsAsync(ProtocolExecutionContext context, string query, int limit, CancellationToken cancellationToken)
    {
        if (context.Principal == null || limit <= 0 || string.IsNullOrWhiteSpace(query)) return null;
        EnsureStorageReady();
        var access = await _libraryAccess.ResolveAsync(context, cancellationToken);
        if (!access.Succeeded || access.LibraryIds.Length == 0) return null;
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        OwnershipEntry? entry;
        lock (_ownershipCandidates) _ownershipCandidates.TryGetValue(OwnershipKey(context, access), out entry);
        if (entry == null || entry.Revision != db.LibraryReadRevision || !entry.Work.IsValueCreated ||
            !entry.Work.Value.IsCompletedSuccessfully) return null;
        await RequireUserAsync(db, context.Principal, cancellationToken);
        return entry.Work.Value.Result.Words;
    }

    private static string OwnershipKey(ProtocolExecutionContext context, BackendLibraryAccess access) => JsonSerializer.Serialize(new
    {
        context.Protocol,
        context.BackendInstanceId,
        Libraries = access.LibraryIds.Order(StringComparer.Ordinal)
    });

    private async Task<OwnershipCandidates> OwnershipCandidatesAsync(ProtocolExecutionContext context,
        BackendLibraryAccess access, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var revision = db.LibraryReadRevision;
        var key = OwnershipKey(context, access);
        OwnershipEntry entry;
        lock (_ownershipCandidates)
        {
            if (!_ownershipCandidates.TryGetValue(key, out entry!) || entry.Revision != revision ||
                entry.Work.IsValueCreated && (entry.Work.Value.IsFaulted || entry.Work.Value.IsCanceled))
            {
                if (!_ownershipCandidates.ContainsKey(key) && _ownershipCandidates.Count >= 32)
                    _ownershipCandidates.Remove(_ownershipCandidates.Keys.First());
                // Only the wait is cancellable: a foreground search can join a startup build even if its first waiter leaves.
                entry = new(revision, new(() => Task.Run(async () =>
                {
                    await using var read = await _contextFactory.CreateDbContextAsync();
                    var tracks = OrderOwnershipTracks(await LibraryTrackAccess.Query(read, context, access).ToArrayAsync());
                    return new OwnershipCandidates(tracks,
                        new TrackMatchDecisionEngine().PrepareCandidates(tracks.Select(LocalCopyPreference.ToCandidate)),
                        new LibraryTrackWords(tracks));
                })));
                _ownershipCandidates[key] = entry;
            }
        }
        return await entry.Work.Value.WaitAsync(cancellationToken).WaitAsync(context.CancellationToken);
    }

    private static LibraryTrackRecord[] OrderOwnershipTracks(IEnumerable<LibraryTrackRecord> tracks) => tracks
        .OrderByDescending(item => LocalCopyPreference.FormatRank(Path.GetExtension(item.FilePath)))
        .ThenByDescending(item => item.SourceModifiedAt)
        .ThenBy(item => item.BackendLibraryId).ThenBy(item => item.BackendItemId).ThenBy(item => item.Id).ToArray();
}
