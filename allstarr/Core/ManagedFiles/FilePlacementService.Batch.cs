namespace allstarr.Core.ManagedFiles;

internal sealed record PromotionPlacement(ManagedFilePlacementRequest Request, string RelativePath);

/// <summary>One song of a batch: its placed file, or why it could not be placed.</summary>
internal sealed record PromotionPlacementOutcome(ManagedFilePlacementResult? Result, IOException? Error);

public sealed partial class FilePlacementService
{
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
