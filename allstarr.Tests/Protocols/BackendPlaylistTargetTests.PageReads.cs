using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using allstarr.Core.Playlists.Targets;

namespace allstarr.Tests;

public sealed partial class BackendPlaylistTargetTests
{
    [Fact]
    public async Task JellyfinPlaylistSnapshotAsksForMetadataAndPagesTogether()
    {
        var ids = Enumerable.Range(0, 2000).Select(index => $"song-{index}").ToArray();
        var backend = new PagedPlaylistBackend(ids);
        // Each of these answers only once the other request has arrived, so a read that asks one at a time times out.
        backend.WaitFor["metadata"] = "page:0";
        backend.WaitFor["page:200"] = "page:400";
        var target = new JellyfinPlaylistTarget(new HttpClient(backend), new Uri("https://jellyfin.test/"));

        var result = await target.ReadAsync(Context(), "p1", default);

        Assert.True(result.IsSuccess, result.ErrorCode);
        Assert.Equal(ids, result.Value!.Members.Select(member => member.BackendItemId));
        Assert.Equal(ids.Select(id => $"entry-{id}"), result.Value.Members.Select(member => member.EntryId));
        Assert.Equal(2000, result.Value.ReportedTrackCount);
        Assert.Equal(1, backend.Requests.Count(request => request == "metadata"));
        Assert.Equal(Enumerable.Range(0, 10).Select(page => $"page:{page * 200}"),
            backend.Requests.Where(request => request.StartsWith("page:", StringComparison.Ordinal)).Order(Comparer<string>.Create(
                (left, right) => int.Parse(left[5..]).CompareTo(int.Parse(right[5..])))));
        Assert.InRange(backend.MaxPagesInFlight, 2, JellyfinPlaylistTarget.ConcurrentMemberPages);
    }

    [Fact]
    public async Task JellyfinPlaylistSnapshotFallsBackToOnePageAtATimeAfterAShortPage()
    {
        var ids = Enumerable.Range(0, 600).Select(index => $"song-{index}").ToArray();
        var backend = new PagedPlaylistBackend(ids);
        backend.PageLengths[200] = 150;
        var target = new JellyfinPlaylistTarget(new HttpClient(backend), new Uri("https://jellyfin.test/"));

        var result = await target.ReadAsync(Context(), "p1", default);

        Assert.True(result.IsSuccess, result.ErrorCode);
        Assert.Equal(ids, result.Value!.Members.Select(member => member.BackendItemId));
        Assert.Contains("page:350", backend.Requests);
        Assert.Contains("page:550", backend.Requests);
    }

    [Fact]
    public async Task JellyfinPlaylistSnapshotReportsALaterPageFailure()
    {
        var ids = Enumerable.Range(0, 900).Select(index => $"song-{index}").ToArray();
        var backend = new PagedPlaylistBackend(ids);
        backend.FailedPages[400] = HttpStatusCode.ServiceUnavailable;
        var target = new JellyfinPlaylistTarget(new HttpClient(backend), new Uri("https://jellyfin.test/"));

        var result = await target.ReadAsync(Context(), "p1", default);

        Assert.Equal(BackendPlaylistTargetStatus.BackendFailure, result.Status);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, result.UpstreamStatus);
    }

    private sealed class PagedPlaylistBackend(IReadOnlyList<string> members) : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _arrived = new();
        private int _pagesInFlight;
        private int _maxPagesInFlight;

        public ConcurrentQueue<string> Requests { get; } = new();
        public Dictionary<string, string> WaitFor { get; } = [];
        public Dictionary<int, int> PageLengths { get; } = [];
        public Dictionary<int, HttpStatusCode> FailedPages { get; } = [];
        public int MaxPagesInFlight => Volatile.Read(ref _maxPagesInFlight);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.Trim('/');
            var query = ParseQuery(request.RequestUri.Query);
            var isPage = path == "Playlists/p1/Items";
            var start = isPage ? int.Parse(query["StartIndex"].Single()) : 0;
            var key = path == "Items/p1" && query.TryGetValue("userId", out var user) && user.Single() == "user-1" ? "metadata" : isPage ? $"page:{start}" : path;
            Requests.Enqueue(key);
            Arrival(key).TrySetResult();
            if (!isPage) return await AnswerAsync(key, () => Json(new { Id = "p1", Name = "Long playlist" }), cancellationToken);
            var inFlight = Interlocked.Increment(ref _pagesInFlight);
            int seen;
            while ((seen = Volatile.Read(ref _maxPagesInFlight)) < inFlight &&
                   Interlocked.CompareExchange(ref _maxPagesInFlight, inFlight, seen) != seen) { }
            try
            {
                return await AnswerAsync(key, () =>
                {
                    if (FailedPages.TryGetValue(start, out var failure)) return new HttpResponseMessage(failure);
                    var limit = PageLengths.GetValueOrDefault(start, int.Parse(query["Limit"].Single()));
                    return Json(new
                    {
                        Items = members.Skip(start).Take(limit).Select(id => new
                        {
                            Id = id,
                            PlaylistItemId = $"entry-{id}",
                            RunTimeTicks = 180_000L * TimeSpan.TicksPerMillisecond
                        }).ToArray(),
                        TotalRecordCount = members.Count
                    });
                }, cancellationToken);
            }
            finally { Interlocked.Decrement(ref _pagesInFlight); }
        }

        private async Task<HttpResponseMessage> AnswerAsync(string key, Func<HttpResponseMessage> answer, CancellationToken cancellationToken)
        {
            if (WaitFor.TryGetValue(key, out var other))
                await Arrival(other).Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            return answer();
        }

        private TaskCompletionSource Arrival(string key) =>
            _arrived.GetOrAdd(key, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
    }
}
