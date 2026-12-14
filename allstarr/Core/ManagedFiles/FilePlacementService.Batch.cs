namespace allstarr.Core.ManagedFiles;

internal sealed record PromotionPlacement(ManagedFilePlacementRequest Request, string RelativePath);

/// <summary>One song of a batch: its placed file, or why it could not be placed.</summary>
internal sealed record PromotionPlacementOutcome(ManagedFilePlacementResult? Result, IOException? Error);

public sealed partial class FilePlacementService
{
    /// <summary>
    /// Takes over the songs of an addition whose move into the library was cut short: the host stopped after a song's
    /// file reached its place and before the file was recorded. The addition's next pass would take them over from their
    /// journals; an addition that stops for good (a cancel) does it here instead, so the file is recorded as placed rather
    /// than lying in the library unowned, where adding the album again would write a numbered copy beside it.
    /// </summary>
    internal async Task<IReadOnlyList<(string ReferenceKey, ManagedFileRecord File)>> AdoptCutShortPlacementsAsync(
        ManagedFileRoot root, string referencePrefix, CancellationToken cancellationToken)
    {
        var rootPath = ValidateRoot(root.CanonicalPath);
        var staging = ContainedPath(rootPath, ".allstarr-staging");
        if (!Directory.Exists(staging)) return [];
        RejectSymlinkLeaf(staging);
        var adopted = new List<(string, ManagedFileRecord)>();
        foreach (var journal in Directory.EnumerateFiles(staging, "*.placement.json").Order(StringComparer.Ordinal))
        {
            RejectSymlinkLeaf(journal);
            PlacementJournal? pending;
            try { pending = await ReadJournalAsync(journal, cancellationToken); }
            catch (Exception error) when (error is IOException or System.Text.Json.JsonException) { continue; }
            if (pending is not { Version: 1 } || pending.RootId != root.Id || pending.OwnerUserId != root.OwnerUserId ||
                !StringComparer.Ordinal.Equals(pending.RootPath, rootPath) ||
                !StringComparer.Ordinal.Equals(pending.ScopeKey, ManagedFileScopeKey.Create(root.OwnerUserId, root.Id)) ||
                !pending.ReferenceKey.StartsWith(referencePrefix, StringComparison.Ordinal)) continue;
            if (!File.Exists(pending.TargetPath))
            {
                // Cut short before the move: nothing reached the library.
                if (StringComparer.Ordinal.Equals(Path.GetDirectoryName(Path.GetFullPath(pending.StagingPath)), staging) &&
                    File.Exists(pending.StagingPath)) File.Delete(pending.StagingPath);
                DeleteJournal(journal);
                continue;
            }
            var request = new ManagedFilePlacementRequest(root, pending.TargetPath, string.Empty,
                new(string.Empty, string.Empty, Extension: Path.GetExtension(pending.TargetPath)), pending.SourceJobId, pending.ScopeKey, true)
            { ReferenceKey = pending.ReferenceKey };
            var placed = await AdoptFinalizedJournalAsync(pending, request, rootPath, pending.ReferenceKey, journal, cancellationToken);
            adopted.Add((pending.ReferenceKey, placed.File));
        }
        return adopted;
    }

    /// <summary>
    /// Places the songs of one addition together. Every song is first copied into the library's hidden staging folder
    /// and checked; only then are they moved into place, one right after another, so the media server never scans an
    /// album with half its songs. A song that cannot be staged or moved is reported on its own and the rest still go in.
    /// </summary>
    internal async Task<IReadOnlyList<PromotionPlacementOutcome>> PlacePromotionBatchAsync(
        IReadOnlyList<PromotionPlacement> items, CancellationToken cancellationToken)
    {
        var claimed = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var prepared = new PreparedPlacement?[items.Count];
        var outcomes = new PromotionPlacementOutcome[items.Count];
        try
        {
            for (var index = 0; index < items.Count; index++)
            {
                try
                {
                    prepared[index] = await PrepareAsync(items[index].Request, reuseExisting: true, cancellationToken,
                        exactDestination: false, items[index].RelativePath, numberedCollisions: true, claimed);
                }
                catch (IOException error) { outcomes[index] = new(null, error); }
            }
            for (var index = 0; index < items.Count; index++)
            {
                if (prepared[index] is not { } item) continue;
                try
                {
                    outcomes[index] = new(item.Done ?? await FinishAsync(item.Staged!, cancellationToken), null);
                }
                catch (IOException error) { outcomes[index] = new(null, error); }
                prepared[index] = null;
            }
            return outcomes;
        }
        finally
        {
            // Staged copies left by an interruption go; their journals restart the placement next time.
            foreach (var item in prepared)
                if (item?.Staged is { } staged && File.Exists(staged.Staging)) File.Delete(staged.Staging);
        }
    }
}
