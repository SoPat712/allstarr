using allstarr.Providers.Contracts;
using allstarr.Core.Providers.Lyrics;
using allstarr.Core.Storage;

namespace allstarr.Core.Protocols;

internal sealed record LyricsReadSpec(ProviderActorContext Actor, string ProviderId,
    ProviderExternalResourceId SourceTrackId, ProviderLyricsRequest Request,
    IReadOnlyList<ProviderAccountScope> AllowedAccountScopes, string CorrelationId, DateTimeOffset Deadline, bool HouseholdOnly = false)
{
    internal bool ManualSelection { get; init; }
    internal LyricsExecutionSnapshot Snapshot { get; init; } = new();
}
internal sealed record LyricsRouteBinding(string ProviderId, ProviderExternalResourceId TrackId, Guid? AccountId, long? AccountRevision);
internal sealed record PreparedLyricsRead(LyricsReadSpec Spec, LyricsRouteBinding Binding,
    LyricsSourceSnapshot Source, bool MaySpeculate);
internal interface IProtocolLyricsExecutionGateway
{
    ValueTask<PreparedLyricsRead?> PrepareAsync(LyricsReadSpec spec, CancellationToken token);
    Task<ProviderLyricsResult?> ExecuteAsync(PreparedLyricsRead prepared, LyricsCompletionMode completion, CancellationToken token);
    ValueTask<bool> IsCurrentAsync(PreparedLyricsRead prepared, CancellationToken token);
}

public sealed class LyricsLookupOptions
{
    public int ResponseBudgetMilliseconds { get; set; } = 1500;
    public int SourceTimeoutMilliseconds { get; set; } = 3000;
    public int BackgroundTimeoutMilliseconds { get; set; } = 15000;
    public int Concurrency { get; set; } = 4;

    internal TimeSpan ResponseBudget => TimeSpan.FromMilliseconds(Math.Clamp(ResponseBudgetMilliseconds, 1, 15000));
    internal TimeSpan SourceTimeout => TimeSpan.FromMilliseconds(Math.Clamp(SourceTimeoutMilliseconds, 1, 3000));
    internal TimeSpan BackgroundTimeout => TimeSpan.FromMilliseconds(Math.Clamp(BackgroundTimeoutMilliseconds, 1, 30000));
    // A source still working after its turn runs on to here, past the longest budget a source gives itself (6 seconds).
    internal TimeSpan RunOnTimeout => SourceTimeout > RunOnLimit ? SourceTimeout : RunOnLimit;
    // An app that is told "no lyrics" remembers it, so with nothing in hand yet it is worth waiting this long in all.
    internal TimeSpan FirstLyricsBudget => ResponseBudget > FirstLyricsLimit ? ResponseBudget : FirstLyricsLimit;
    private static readonly TimeSpan RunOnLimit = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan FirstLyricsLimit = TimeSpan.FromSeconds(3);
    internal int Parallelism => Math.Clamp(Concurrency, 1, 4);
}
