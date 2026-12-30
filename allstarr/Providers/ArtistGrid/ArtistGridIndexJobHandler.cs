using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Jobs;

namespace allstarr.Core.Providers.ArtistGrid;

/// <param name="Refresh">Ask for every list again instead of only the ones that aren't stored yet.</param>
public sealed record ArtistGridIndexPayload(bool Refresh = false);

/// <summary>
/// Fetches every ArtistGrid list, one after another and slowly, and stores them for searches by song title. Only an
/// administrator starts it. Stopped at any point, it goes on with the lists that are still missing the next time.
/// </summary>
public sealed class ArtistGridIndexJobHandler(ArtistGridCatalog catalog, ArtistGridStoredLists store, TimeProvider? clock = null)
    : IDurableJobHandler
{
    public const string Type = "artistgrid.index";
    public const string UnavailableCode = "artistgrid_index_unavailable";
    public const string FolderCode = "artistgrid_index_folder";

    /// <summary>ArtistGrid is run by volunteers: never more than one request a second.</summary>
    internal static readonly TimeSpan Pace = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(1);

    // One list that keeps failing is left out; that many failures in a row mean ArtistGrid itself isn't answering.
    internal const int AttemptsPerList = 3;
    internal const int FailuresInARow = 6;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public string JobType => Type;

    /// <summary>Waits between requests; tests replace it to see the waits without sitting them out.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Wait { get; init; } = Task.Delay;

    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext context, CancellationToken cancellationToken)
    {
        var refresh = context.Claim.Payload.Deserialize<ArtistGridIndexPayload>()?.Refresh == true;
        try { store.Prepare(); }
        catch (UnauthorizedAccessException error) { return DurableJobCompletion.Failure(FolderCode, error.Message); }

        var requests = new Requests(Wait);
        var index = await requests.AskAsync(() => catalog.GetArtistIndexAsync(cancellationToken), cancellationToken);
        if (!index.IsSuccess)
            return DurableJobCompletion.Failure(UnavailableCode, "ArtistGrid's list of artists could not be read. Try again later.");
        var artists = index.RequireValue().Artists;
        var wanted = artists.DistinctBy(artist => artist.Tracker, StringComparer.Ordinal).ToArray();
        var titles = new List<ArtistGridListTitles>(wanted.Length);
        var unread = 0;
        var gone = 0;
        var full = false;
        for (var done = 0; done < wanted.Length; done++)
        {
            await ReportAsync(context, done, wanted.Length, cancellationToken);
            var artist = wanted[done];
            var list = await store.ReadListAsync(artist.Tracker, cancellationToken);
            if (!full && (list == null || refresh && list.BuildId != context.Claim.JobId))
            {
                var download = await requests.AskAsync(
                    () => catalog.DownloadTrackerAsync(artist.Tracker, list is { HasCovers: true } ? list.ETag : null, cancellationToken), cancellationToken);
                if (requests.GaveUp)
                    return DurableJobCompletion.Failure(UnavailableCode,
                        $"ArtistGrid stopped answering after {done} of {wanted.Length} lists. Start again later to go on from there.");
                // ArtistGrid still names artists whose lists were taken down or deleted. Such a list is no longer part
                // of the copy, and neither is what was stored of it.
                if (download.Error?.Kind == ProviderErrorKind.NotFound)
                {
                    gone++;
                    list = null;
                }
                else if (!download.IsSuccess) unread++;
                else
                {
                    var current = download.RequireValue().Tracker is { } tracker
                        ? ArtistGridStoredList.From(context.Claim.JobId, artist, tracker)
                        : list! with { BuildId = context.Claim.JobId, Artist = artist };
                    // A list that doesn't fit leaves its earlier copy, if there is one, in use.
                    if (await store.SaveListAsync(current, cancellationToken)) list = current;
                    else full = true;
                }
            }
            if (list != null) titles.Add(ArtistGridTitleIndex.Pack(artist.Tracker, list.ToTracker().Tracks));
        }

        // A few lists are always gone. Most of them gone means the answers are wrong, not the lists, and an index built
        // from that would replace a good one with nearly nothing.
        if (gone > wanted.Length / 2)
            return DurableJobCompletion.Failure(UnavailableCode,
                $"ArtistGrid said {gone} of {wanted.Length} lists no longer exist, which can't be right. Try again later.");

        await store.PublishAsync(new(ArtistGridStoredLists.Version, _clock.GetUtcNow(), unread, full, artists, titles), cancellationToken);
        await context.ReportProgressAsync(new("Lists", Summary(titles.Count, wanted.Length - gone, unread, full), wanted.Length, wanted.Length),
            cancellationToken);
        return DurableJobCompletion.Success();
    }

    private static Task ReportAsync(DurableJobExecutionContext context, int done, int total, CancellationToken cancellationToken) =>
        context.ReportProgressAsync(new("Lists", $"Stored {done} of {total} ArtistGrid lists.", done, total), cancellationToken);

    private static string Summary(int stored, int total, int unread, bool full) =>
        $"Stored {stored} of {total} ArtistGrid lists." +
        (unread > 0 ? $" {unread} could not be read." : "") +
        (full ? " The rest did not fit in the space set aside for them." : "");

    /// <summary>Asks one thing at a time, with a pause before each request that grows while requests fail.</summary>
    private sealed class Requests(Func<TimeSpan, CancellationToken, Task> wait)
    {
        private bool _asked;
        private int _failures;
        private TimeSpan _askedToWait;

        public bool GaveUp => _failures >= FailuresInARow;

        public async Task<ProviderOutcome<T>> AskAsync<T>(Func<Task<ProviderOutcome<T>>> ask, CancellationToken cancellationToken)
        {
            for (var attempt = 1; ; attempt++)
            {
                if (_asked) await wait(Pause(), cancellationToken);
                _asked = true;
                var outcome = await ask();
                cancellationToken.ThrowIfCancellationRequested();
                // A list that no longer exists is an answer, not a sign that ArtistGrid is in trouble.
                _failures = outcome.IsSuccess || outcome.Error!.Kind == ProviderErrorKind.NotFound ? 0 : _failures + 1;
                _askedToWait = outcome.Error?.RetryAfter ?? TimeSpan.Zero;
                if (outcome.IsSuccess || GaveUp || attempt == AttemptsPerList ||
                    outcome.Error!.Kind is not (ProviderErrorKind.TransientFailure or ProviderErrorKind.RateLimited)) return outcome;
            }
        }

        private TimeSpan Pause()
        {
            var backOff = Pace * Math.Pow(2, _failures);
            if (backOff > LongestPause) backOff = LongestPause;
            return _askedToWait > backOff ? _askedToWait : backOff;
        }
    }
}
