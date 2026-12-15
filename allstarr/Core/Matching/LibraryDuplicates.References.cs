using allstarr.Core.ManagedFiles;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

// What keeps a file Allstarr placed (its addition, a heart, a better copy) is an active reference, and the database
// refuses to mark a file removed while it has one. Holding a file therefore hands its references to the copy that stays
// in the library, when Allstarr placed that one too, or lets them go; putting it back takes them back. The hold's own
// time marks both sides, so a restore finds exactly what to undo without anything else saved: the held file's
// references released at that moment, and the ones added to another copy at that moment.
public sealed partial class LibraryDuplicates
{
    // Inside the hold's transaction. Adds before it releases, so the copy that stays is never left unkept.
    private static async Task HandOverReferencesAsync(AllstarrDbContext db, Guid fileId, Guid? keptId, DateTimeOffset now,
        CancellationToken token)
    {
        var references = await db.ManagedFileReferences.Where(item => item.ManagedFileId == fileId && item.ReleasedAt == null)
            .ToListAsync(token);
        if (references.Count == 0) return;
        var kept = keptId is { } id && id != fileId
            ? await db.ManagedFiles.AsNoTracking().SingleOrDefaultAsync(item => item.Id == id && item.IsManaged && item.RemovedAt == null, token)
            : null;
        if (kept != null)
        {
            var keys = references.Select(item => item.ReferenceKey).ToArray();
            var existing = await db.ManagedFileReferences.Where(item => item.ManagedFileId == kept.Id && keys.Contains(item.ReferenceKey))
                .ToDictionaryAsync(item => item.ReferenceKey, StringComparer.Ordinal, token);
            foreach (var reference in references)
            {
                if (!existing.TryGetValue(reference.ReferenceKey, out var row))
                    db.ManagedFileReferences.Add(new ManagedFileReferenceEntity
                    {
                        Id = Guid.CreateVersion7(),
                        ManagedFileId = kept.Id,
                        OwnerUserId = kept.OwnerUserId,
                        ScopeKey = kept.ScopeKey,
                        ReferenceKey = reference.ReferenceKey,
                        CreatedAt = now,
                        Revision = 1
                    });
                // One the kept copy already holds stays its own and is not taken back on a restore.
                else if (row.ReleasedAt != null)
                {
                    row.ReleasedAt = null;
                    row.CreatedAt = now;
                    row.Revision++;
                }
            }
            await db.SaveChangesAsync(token);
        }
        foreach (var reference in references)
        {
            reference.ReleasedAt = now;
            reference.Revision++;
        }
        await db.SaveChangesAsync(token);
    }

    // Inside the restore's transaction, once the file is back in the library: it takes back the references released at
    // its hold, then any another copy was given at that moment are let go from it.
    private static async Task TakeBackReferencesAsync(AllstarrDbContext db, LibraryQuarantineRecord record, DateTimeOffset now,
        CancellationToken token)
    {
        var references = await ReleasedAtHoldAsync(db, record, token, tracked: true);
        if (references.Count == 0) return;
        foreach (var reference in references)
        {
            reference.ReleasedAt = null;
            reference.Revision++;
        }
        await db.SaveChangesAsync(token);
        var keys = references.Select(item => item.ReferenceKey).ToArray();
        var held = record.QuarantinedAt;
        var lent = await db.ManagedFileReferences.Where(item => item.ManagedFileId != record.ManagedFileId && item.ReleasedAt == null &&
            item.CreatedAt == held && keys.Contains(item.ReferenceKey)).ToListAsync(token);
        if (lent.Count == 0) return;
        foreach (var reference in lent)
        {
            reference.ReleasedAt = now;
            reference.Revision++;
        }
        await db.SaveChangesAsync(token);
    }

    private static async Task<List<ManagedFileReferenceEntity>> ReleasedAtHoldAsync(AllstarrDbContext db, LibraryQuarantineRecord record,
        CancellationToken token, bool tracked = false)
    {
        var held = record.QuarantinedAt;
        var query = db.ManagedFileReferences.Where(item => item.ManagedFileId == record.ManagedFileId && item.ReleasedAt == held);
        return await (tracked ? query : query.AsNoTracking()).ToListAsync(token);
    }

    /// <summary>The references a held file let go of when it was held: what kept it in the library.</summary>
    internal async Task<IReadOnlyList<ManagedFileReferenceEntity>> HeldReferencesAsync(Guid quarantineId, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var record = await db.LibraryQuarantine.AsNoTracking().SingleOrDefaultAsync(item => item.Id == quarantineId, token);
        return record == null ? [] : await ReleasedAtHoldAsync(db, record, token);
    }

    /// <summary>
    /// Moves every active reference of one placed file to another, adding before releasing so the file moved to is never
    /// left unkept. <paramref name="skip"/> names a reference that stays where it is.
    /// </summary>
    internal async Task MoveReferencesAsync(Guid from, Guid to, string? skip, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var references = await db.ManagedFileReferences.AsNoTracking().Where(item => item.ManagedFileId == from && item.ReleasedAt == null &&
            item.ReferenceKey != skip).ToArrayAsync(token);
        if (references.Length == 0) return;
        await AttachReferencesAsync(to, references, token);
        var store = new EfManagedFileOwnershipStore(db);
        foreach (var reference in references) await store.ReleaseReferenceAsync(from, reference.ReferenceKey, token);
    }

    /// <summary>Gives a placed file still in the library the references named, in its own ownership scope.</summary>
    internal async Task AttachReferencesAsync(Guid file, IEnumerable<ManagedFileReferenceEntity> references, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var target = await db.ManagedFiles.AsNoTracking().SingleOrDefaultAsync(item => item.Id == file && item.RemovedAt == null, token)
            ?? throw new KeyNotFoundException("Managed file not found.");
        var store = new EfManagedFileOwnershipStore(db);
        foreach (var reference in references)
            await store.AddReferenceAsync(file, new(Guid.CreateVersion7(), file, target.OwnerUserId, target.ScopeKey,
                reference.ReferenceKey, reference.CreatedAt), token);
    }
}
