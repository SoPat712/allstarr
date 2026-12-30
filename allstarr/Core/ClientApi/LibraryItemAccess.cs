using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.ClientApi;

public interface ILibraryItemAccess
{
    /// <summary>The ids, as asked for, of library songs in a library the listener may open.</summary>
    Task<IReadOnlySet<string>> ReadableSongsAsync(ProtocolExecutionContext execution, IEnumerable<string> ids);
}

public static class LibraryItemAccessExtensions
{
    public static async Task<bool> ReadableSongAsync(this ILibraryItemAccess access, ProtocolExecutionContext execution, string id) =>
        (await access.ReadableSongsAsync(execution, [id])).Contains(id);
}

/// <summary>
/// Which library songs a listener may read through the client API. The media server answers a read by id for any library,
/// also one the caller cannot open, so every such read is checked here. A song the index does not know counts as missing.
/// </summary>
public sealed class LibraryItemAccess(IDbContextFactory<AllstarrDbContext> factory, IBackendLibraryAccessResolver libraryAccess) : ILibraryItemAccess
{
    public async Task<IReadOnlySet<string>> ReadableSongsAsync(ProtocolExecutionContext execution, IEnumerable<string> ids)
    {
        var requested = ids.Where(id => !id.StartsWith("ext-", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal).ToArray();
        var readable = new HashSet<string>(StringComparer.Ordinal);
        if (requested.Length == 0 || execution.Principal == null) return readable;
        var access = await libraryAccess.ResolveAsync(execution, execution.CancellationToken);
        if (!access.Succeeded || access.LibraryIds.Length == 0) return readable;
        var spellings = requested.SelectMany(Spellings).Distinct(StringComparer.Ordinal).ToArray();
        await using var db = await factory.CreateDbContextAsync(execution.CancellationToken);
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var batch in spellings.Chunk(500))
            found.UnionWith((await LibraryTrackAccess.Query(db, execution, access, includeGone: true)
                .Where(track => batch.Contains(track.BackendItemId)).Select(track => track.BackendItemId)
                .ToArrayAsync(execution.CancellationToken)).Select(Key));
        foreach (var id in requested)
            if (found.Contains(Key(id))) readable.Add(id);
        return readable;
    }

    // The index keeps the media server's own spelling; clients may send the same GUID with or without dashes.
    internal static IEnumerable<string> Spellings(string id) =>
        Guid.TryParse(id, out var parsed) ? [id, parsed.ToString("N"), parsed.ToString("D")] : [id];

    internal static string Key(string id) => Guid.TryParse(id, out var parsed) ? parsed.ToString("N") : id;

    /// <summary>Whether two ids name the same library item, however each is written.</summary>
    internal static bool Same(string? first, string second) => first == second ||
        Guid.TryParse(first, out var firstId) && Guid.TryParse(second, out var secondId) && firstId == secondId;
}
