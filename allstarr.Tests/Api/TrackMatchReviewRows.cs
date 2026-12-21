namespace allstarr.Tests;

// A Matches row shows itself the way a request does: it makes its own target, then builds its details. The rows these
// tests build already hold their decisions in full.
internal static class TrackMatchReviewRows
{
    public static object Show(object row)
    {
        var lookup = ((Delegate)row.GetType().GetProperty("TargetLookup")!.GetValue(row)!).DynamicInvoke([null]);
        var target = lookup?.GetType().GetProperty("Target")!.GetValue(lookup);
        return ((Delegate)row.GetType().GetProperty("Value")!.GetValue(row)!).DynamicInvoke(target, null)!;
    }
}
