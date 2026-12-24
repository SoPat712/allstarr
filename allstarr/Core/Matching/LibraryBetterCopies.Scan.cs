using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Enrichment;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

public sealed partial class LibraryBetterCopies
{
    private const int SaveEvery = 200;

    // A service's copy of a library song's recording, by the service that downloads it.
    private sealed record Offer(Song Song, string ProviderId, int Order);

    /// <summary>
    /// Looks at every song in the library for a better copy and brings the proposals up to date. It reads files only to
    /// learn their format and never changes one. A proposal still open whose song no longer has a better copy is
    /// dropped; a dismissed one comes back only for a better quality than the one turned down.
    /// </summary>
    public async Task<LibraryBetterCopyScanResult> ScanAsync(Guid actor, Guid jobId, CancellationToken token,
        Func<int, int, Task>? progress = null)
    {
        await scanning.WaitAsync(token);
        try { return await ScanCoreAsync(actor, jobId, progress, token); }
        finally { scanning.Release(); }
    }

    private async Task<LibraryBetterCopyScanResult> ScanCoreAsync(Guid actor, Guid jobId, Func<int, int, Task>? progress,
        CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var tracks = await db.LibraryTracks.AsNoTracking().Where(item => item.IndexedAt != LibraryTrackRecord.Gone &&
            item.CanonicalRecordingId != null).OrderBy(item => item.Id).ToArrayAsync(token);
        var placed = await duplicates.PlacedFilesAsync(db, tracks, token);
        var folders = await roots.ReadAsync(token);
        var rows = await db.LibraryBetterCopies.ToListAsync(token);
        var byTrack = rows.ToDictionary(item => item.LibraryTrackId);
        var seen = new HashSet<Guid>();
        var offerOrders = new Dictionary<Guid, IReadOnlyList<string>?>();
        int proposed = 0, reopened = 0, removed = 0, pending = 0;
        for (var index = 0; index < tracks.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var track = tracks[index];
            if (progress != null && index % 250 == 0) await progress(index, tracks.Length);
            var file = placed.GetValueOrDefault(track.Id);
            var acting = file?.OwnerUserId ?? actor;
            var format = Path.GetExtension(track.FilePath).TrimStart('.').ToLowerInvariant();
            // Only lossless copies are proposed.
            var offers = (await OffersAsync(acting, jobId, track, offerOrders, token))
                .Where(item => IsLossless(item.Song.Codec, item.Song.Codec!)).ToArray();
            if (offers.Length == 0) continue;
            // The file is read for its format where Allstarr can reach it. A file it cannot read counts only when its
            // extension says it is lossy, since any lossless copy is better than that.
            var current = LocalPath(track, file, folders) is { } local ? await ReadFactsAsync(local, token) : null;
            if (current == null)
            {
                if (!IsLossy(null, format)) continue;
                current = new(format, null, null, null, null, null);
            }
            else if (format.Length > 0) current = current with { Format = format };
            var best = offers.Select(item => (Offer: item, Reason: Better(current, item.Song.Codec, item.Song.BitDepth, item.Song.SampleRate)))
                .Where(item => item.Reason != null)
                .OrderByDescending(item => Rank(item.Offer.Song.Codec, item.Offer.Song.Codec ?? "", item.Offer.Song.BitDepth,
                    item.Offer.Song.SampleRate, item.Offer.Song.Bitrate))
                .ThenBy(item => item.Offer.Order).FirstOrDefault();
            if (best.Offer == null) continue;
            var row = byTrack.GetValueOrDefault(track.Id) ?? Rebind(rows, byTrack, track, file);
            var change = Fill(row, track, file, await BlockedAsync(db, file, token), current, best.Offer, best.Reason!);
            if (row == null)
            {
                db.LibraryBetterCopies.Add(change.Row);
                rows.Add(change.Row);
                byTrack[track.Id] = change.Row;
                proposed++;
            }
            else
            {
                // A proposal whose facts did not change keeps its revision.
                var entry = db.Entry(row);
                entry.DetectChanges();
                if (entry.State == EntityState.Modified)
                {
                    row.UpdatedAt = clock.UtcNow;
                    row.Revision++;
                }
            }
            if (change.Reopened) reopened++;
            seen.Add(change.Row.Id);
            if (++pending >= SaveEvery)
            {
                await db.SaveChangesAsync(token);
                pending = 0;
            }
        }
        // A proposal nobody decided on yet goes once its song has no better copy, or is no longer in the library.
        foreach (var stale in rows.Where(item => item.State == Proposed && !seen.Contains(item.Id)).ToArray())
        {
            db.LibraryBetterCopies.Remove(stale);
            removed++;
        }
        await db.SaveChangesAsync(token);
        if (progress != null) await progress(tracks.Length, tracks.Length);
        logger?.LogInformation("Better copies: {Checked} library songs checked, {Proposed} new proposals, {Reopened} reopened, {Removed} dropped",
            tracks.Length, proposed, reopened, removed);
        return new(tracks.Length, proposed, reopened, removed);
    }

    // The services' copies of this song's recording that the acting person may download, each the same version and
    // length as the library's file.
    private async Task<IReadOnlyList<Offer>> OffersAsync(Guid acting, Guid jobId, LibraryTrackRecord track,
        Dictionary<Guid, IReadOnlyList<string>?> orders, CancellationToken token)
    {
        if (!orders.TryGetValue(acting, out var order))
        {
            order = await DownloadOrderAsync(acting, token);
            orders[acting] = order;
        }
        if (order is { Count: 0 } || track.DurationMilliseconds is not > 0) return [];
        IReadOnlyList<Song> songs;
        try
        {
            songs = await identities.GetStoredSongsAsync(new ProviderActorContext(ProviderActorKind.SystemJob, null,
                durableJobId: jobId, actingForUserId: acting), track.CanonicalRecordingId!.Value.ToString("D"), token);
        }
        catch (UnauthorizedAccessException) { return []; }
        var offers = new List<Offer>();
        foreach (var song in songs)
        {
            if (song.IsLocal || string.IsNullOrWhiteSpace(song.ExternalProvider) || string.IsNullOrWhiteSpace(song.ExternalId) ||
                string.IsNullOrWhiteSpace(song.Codec)) continue;
            var provider = registry?.ResolveProviderId(song.ExternalProvider) ?? song.ExternalProvider;
            if (provider == "allstarr") continue;
            var rank = order == null ? 0 : IndexOf(order, provider);
            if (rank < 0) continue;
            if (song.Duration is not > 0 || Math.Abs(song.Duration.Value * 1000L - track.DurationMilliseconds!.Value) > DurationToleranceMilliseconds)
                continue;
            if (LibraryDuplicates.Veto(track, AsTrack(song)) != null) continue;
            offers.Add(new(song, provider, rank));
        }
        return offers.DistinctBy(item => (item.ProviderId, item.Song.ExternalId)).ToArray();
    }

    private static int IndexOf(IReadOnlyList<string> order, string provider)
    {
        for (var index = 0; index < order.Count; index++)
            if (order[index] == provider) return index;
        return -1;
    }

    // The download services this person uses, in their order; null when every service counts (no registry, in tests).
    private async Task<IReadOnlyList<string>?> DownloadOrderAsync(Guid user, CancellationToken token)
    {
        if (registry == null) return null;
        var available = registry.FindByCapability(ProviderCapabilityKind.Download, includeNonOperational: true)
            .Select(item => item.Id).Where(item => item != "allstarr").ToArray();
        if (policies == null) return available;
        try { return (await policies.ResolveForUserAsync(user, token)).ApplyProviderAvailability(ProviderCapabilityKind.Download, available); }
        catch (UnauthorizedAccessException) { return []; }
    }

    // The service's song as a library song, so the duplicates rules can say whether it is another version or part.
    private static LibraryTrackRecord AsTrack(Song song) => new()
    {
        BackendItemId = "service:" + song.ExternalProvider + ":" + song.ExternalId,
        Title = song.Title,
        Artist = song.Artist,
        Album = string.IsNullOrWhiteSpace(song.Album) ? null : song.Album,
        Isrc = string.IsNullOrWhiteSpace(song.Isrc) ? null : song.Isrc,
        FilePath = ""
    };

    // Where Allstarr can read the library's file: the file it placed, or the library's path under a library folder it
    // was given. Read only, for the file's format.
    private static string? LocalPath(LibraryTrackRecord track, ManagedFileOwnershipEntity? file, IReadOnlyList<PromotionRoot> folders)
    {
        if (file != null) return file.CanonicalPath;
        var path = track.FilePath.Replace('\\', '/');
        foreach (var folder in folders)
        {
            var seen = (folder.BackendPath ?? folder.Path).Replace('\\', '/').TrimEnd('/') + "/";
            if (!path.StartsWith(seen, StringComparison.Ordinal)) continue;
            var relative = path[seen.Length..];
            if (relative.Split('/').Any(part => part is "" or "." or "..")) return null;
            return Path.Combine(folder.Path, relative);
        }
        return null;
    }

    private async Task<LibraryBetterCopyFacts?> ReadFactsAsync(string path, CancellationToken token)
    {
        try { return File.Exists(path) ? await audio.ReadAsync(path, token) : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    // A song the media server gave a new id keeps its decision: the same file Allstarr placed, or the same path.
    private static LibraryBetterCopyRecord? Rebind(List<LibraryBetterCopyRecord> rows, Dictionary<Guid, LibraryBetterCopyRecord> byTrack,
        LibraryTrackRecord track, ManagedFileOwnershipEntity? file)
    {
        var row = rows.FirstOrDefault(item => item.State is Dismissed or Restored && item.Protocol == track.Protocol &&
            item.BackendInstanceId == track.BackendInstanceId &&
            (file != null && item.ManagedFileId == file.Id || item.FilePath == track.FilePath));
        if (row == null || byTrack.ContainsKey(track.Id)) return null;
        byTrack.Remove(row.LibraryTrackId);
        row.LibraryTrackId = track.Id;
        row.BackendItemId = track.BackendItemId;
        byTrack[track.Id] = row;
        return row;
    }

    private sealed record Filled(LibraryBetterCopyRecord Row, bool Reopened);

    /// <summary>
    /// Why Allstarr may not swap this library file, or null when it may: only a file it placed, still exactly as placed,
    /// that is neither an imported original nor a kept copy it plays from.
    /// </summary>
    private async Task<string?> BlockedAsync(AllstarrDbContext db, ManagedFileOwnershipEntity? file, CancellationToken token)
    {
        if (file == null) return "media-server-file";
        if (file.PlacementMethod == ManagedFilePlacementMethod.Adopted ||
            await db.Set<LegacyMediaAdoptionRecord>().AnyAsync(item => item.ManagedFileId == file.Id, token))
            return "imported-original";
        if (await db.Set<RecordingKeptRouteEntity>().AnyAsync(item => item.ManagedFileId == file.Id, token)) return "kept-file";
        return duplicates.IsIntact(file) && file.ScopeKey == ManagedFileScopeKey.Create(file.OwnerUserId, file.RootId)
            ? null : "file-changed";
    }

    private Filled Fill(LibraryBetterCopyRecord? row, LibraryTrackRecord track, ManagedFileOwnershipEntity? file, string? blocked,
        LibraryBetterCopyFacts current, Offer offer, string reason)
    {
        var now = clock.UtcNow;
        var song = offer.Song;
        var rank = Rank(song.Codec, song.Codec!, song.BitDepth, song.SampleRate, song.Bitrate);
        var reopened = false;
        if (row != null)
        {
            switch (row.State)
            {
                case Proposed:
                    break;
                // Turned down, or put back after a swap: only a better quality than that one brings the song back.
                case Dismissed or Restored when rank > (row.DismissedRank ?? row.QualityRank):
                    row.State = Proposed;
                    row.DecidedByUserId = null;
                    row.DecidedAt = null;
                    row.JobId = null;
                    row.QuarantineId = null;
                    row.NewManagedFileId = null;
                    row.NewFilePath = null;
                    row.NewQuarantineId = null;
                    row.Outcome = "A better copy than the one turned down is available.";
                    reopened = true;
                    break;
                // Approved, being replaced, replaced or failed: the decision stands until someone acts on it again.
                default:
                    return new(row, false);
            }
        }
        row ??= new LibraryBetterCopyRecord { Id = Guid.CreateVersion7(), State = Proposed, CreatedAt = now, UpdatedAt = now, Revision = 1 };
        var evidence = new List<string> { "identity" };
        if ((track.Isrc ?? track.FileIsrc) is { Length: > 0 } code && code.Equals(song.Isrc, StringComparison.OrdinalIgnoreCase)) evidence.Add("isrc");
        evidence.Add("duration");
        row.Protocol = track.Protocol;
        row.BackendInstanceId = track.BackendInstanceId;
        row.LibraryTrackId = track.Id;
        row.BackendItemId = track.BackendItemId;
        row.BackendLibraryId = track.BackendLibraryId;
        row.CanonicalRecordingId = track.CanonicalRecordingId;
        row.OwnerUserId = file?.OwnerUserId;
        row.ManagedFileId = file?.Id;
        row.Title = Clip(track.Title, 500) ?? "Unknown song";
        row.Artist = Clip(track.Artist, 500) ?? "";
        row.Album = Clip(track.Album, 500);
        row.FilePath = Clip(track.FilePath, 4096) ?? "";
        row.DurationMilliseconds = track.DurationMilliseconds;
        row.CurrentFormat = Clip(current.Format, 32) ?? "";
        row.CurrentCodec = Clip(current.Codec, 32);
        row.CurrentBitDepth = current.BitDepth;
        row.CurrentSampleRate = current.SampleRate;
        row.CurrentBitrate = current.Bitrate;
        row.ProposedProviderId = Clip(offer.ProviderId, 100)!;
        row.ProposedExternalId = Clip(song.ExternalId, 500)!;
        row.ProposedCodec = Clip(song.Codec!.ToLowerInvariant(), 32)!;
        row.ProposedBitDepth = song.BitDepth;
        row.ProposedSampleRate = song.SampleRate;
        row.ProposedDurationMilliseconds = song.Duration * 1000L;
        row.QualityRank = rank;
        row.Reason = reason;
        row.EvidenceJson = JsonSerializer.Serialize(evidence);
        row.Replaceable = blocked == null;
        row.NotReplaceableReason = blocked;
        return new(row, reopened);
    }
}
