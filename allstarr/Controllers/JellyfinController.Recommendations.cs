using allstarr.Core.Caching;
using System.Text.Json;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace allstarr.Controllers;

public partial class JellyfinController
{
    private sealed record RecommendationResponse(string Body, string ContentType, int Status);

    // A radio ends within its own budget with the songs it has; one still being written out when the answer is due gets
    // this much longer, so a short stall doesn't turn a song's radio into an empty mix.
    private static readonly TimeSpan RadioGrace = TimeSpan.FromSeconds(1);

    // An app shows a radio without songs as an empty mix, though the same request finds them a moment later: the first
    // read of an artist or album can take longer than the budget. Such a radio is read once more, for this long.
    private static readonly TimeSpan EmptyRadioWait = TimeSpan.FromSeconds(4);

    // How close to its deadline an answer may come and still count as one the deadline didn't cut short: a timer can
    // fire just before the clock reaches the time it was set for.
    private static readonly TimeSpan DeadlineMargin = TimeSpan.FromMilliseconds(100);

    // What the radio behind this request's answer said about itself; null when the answer isn't a radio.
    private bool? _radioKeepable;

    // How much longer than the answer's limit its radio may take.
    private TimeSpan _radioGrace = RadioGrace;

    // The limit is for the services. The media server's own answer is waited for as long as the app waits, since a busy
    // server's mix would otherwise come out empty.
    private bool _waitsForMediaServer;

    // A radio that was cut short, whose service failed or that found nothing beside its seed is never kept here. The mix
    // service remembers the songs it found for a minute, which spares a service that is down.
    private async Task<List<Dictionary<string, object?>>> RadioSongsAsync(string provider, string resourceType, string externalId, string itemId, int limit)
    {
        _radioKeepable = false;
        var context = HttpContext.RequireProtocolExecutionContext();
        var clock = HttpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        var native = MixNativeSearch();
        var radio = await ReadAsync(context);
        if (radio is { Count: 0, Complete: false } && clock.GetUtcNow() >= context.Deadline - DeadlineMargin &&
            !HttpContext.RequestAborted.IsCancellationRequested)
        {
            _radioGrace = EmptyRadioWait + RadioGrace;
            radio = await ReadAsync(new(context.Protocol, context.BackendInstanceId, context.VerifiedBackendPrincipalId,
                context.Principal, context.CorrelationId, clock.GetUtcNow() + EmptyRadioWait, HttpContext.RequestAborted, context.Client)
            { Policy = context.Policy, IsReadOnly = context.IsReadOnly });
        }
        _radioKeepable = radio.Complete && radio.Count > 1;
        return radio.Select(RenderSearchEntry).ToList();

        Task<MusicRadio<Dictionary<string, object?>>> ReadAsync(ProtocolExecutionContext within) => _musicMix.RadioAsync(within, provider,
            resourceType, externalId, itemId, limit, native, HttpContext.RequestAborted);
    }

    // Jellyfin's own mix or similar songs, with new songs from the services when they start from a song. Every other answer is
    // passed on as it is. An app's radio may ask for either: Feishin's asks for similar songs first.
    private async Task<IActionResult> WithNewSongsAsync(string endpoint, string itemId, int limit, bool keepEmpty = false)
    {
        _waitsForMediaServer = true;
        var context = HttpContext.RequireProtocolExecutionContext();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        var reading = _proxyService.GetJsonAsync(endpoint, null, Request.Headers);
        var adding = _libraryRadio.NewSongsAsync(context, itemId, limit, MixNativeSearch(), stop.Token);
        try
        {
            var (result, status) = await reading;
            if (status != StatusCodes.Status200OK || result == null || !result.RootElement.TryGetProperty("Items", out var items) ||
                items.ValueKind != JsonValueKind.Array || keepEmpty && items.GetArrayLength() == 0 ||
                await adding is not { } added) return HandleProxyResponse(result, status);
            _radioKeepable = added.Complete && added.Count > 0;
            if (added.Count == 0) return HandleProxyResponse(result, status);
            using (result)
            {
                var own = items.EnumerateArray().Select(item => ToNativeSearchItem(item.Deserialize<Dictionary<string, object?>>() ?? []))
                    .OfType<NativeMusicItem<Dictionary<string, object?>>>().ToArray();
                return CreateProtocolResponse(_interactionProtocolAdapter.ShapeInstantMix(
                    LibraryRadio.Blend(own, added, Math.Max(limit, own.Length)).Select(RenderSearchEntry).ToList()));
            }
        }
        finally { await stop.CancelAsync(); }
    }

    private async Task<IActionResult> ReadRecommendationAsync(string itemId, int limit, string? fields, string? userId,
        string kind, Func<Task<IActionResult>> read)
    {
        var original = HttpContext.RequireProtocolExecutionContext();
        var key = CacheKeyBuilder.BuildProtocolMetadataKey("allstarr", JsonSerializer.Serialize(new
        {
            original.Protocol,
            original.BackendInstanceId,
            original.VerifiedBackendPrincipalId,
            original.Actor,
            original.Policy,
            original.Client
        }), "recommendation", JsonSerializer.Serialize(new
        {
            itemId,
            limit,
            fields,
            userId,
            kind,
            Request.Path,
            Query = Request.Query.Where(pair => !pair.Key.Contains("token", StringComparison.OrdinalIgnoreCase) &&
                !pair.Key.Contains("auth", StringComparison.OrdinalIgnoreCase) && !pair.Key.Contains("key", StringComparison.OrdinalIgnoreCase))
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(pair => new { pair.Key, Value = pair.Value.ToString() })
        }));
        if (await _cache.GetAsync<RecommendationResponse>(key) is { } cached)
        {
            using var body = JsonDocument.Parse(cached.Body);
            if (kind != "similar" || !body.RootElement.TryGetProperty("AllstarrBasedOn", out _))
                return new ContentResult { Content = cached.Body, ContentType = cached.ContentType, StatusCode = cached.Status };
        }
        var clock = HttpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3), clock);
        var aborted = HttpContext.RequestAborted;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(aborted, timeout.Token);
        var bounded = new ProtocolExecutionContext(original.Protocol, original.BackendInstanceId,
            original.VerifiedBackendPrincipalId, original.Principal, original.CorrelationId, clock.GetUtcNow().AddMilliseconds(2700),
            linked.Token, original.Client)
        { Policy = original.Policy, IsReadOnly = original.IsReadOnly };
        HttpContext.Items[ProtocolExecutionContextFactory.HttpContextItemKey] = bounded;
        try
        {
            var pending = read();
            _ = pending.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            IActionResult result;
            try { result = await pending.WaitAsync(linked.Token); }
            catch (OperationCanceledException) when ((_waitsForMediaServer || _radioKeepable != null) && !pending.IsCompleted &&
                !aborted.IsCancellationRequested)
            {
                using var grace = new CancellationTokenSource(_waitsForMediaServer ? Timeout.InfiniteTimeSpan : _radioGrace, clock);
                using var last = CancellationTokenSource.CreateLinkedTokenSource(aborted, grace.Token);
                result = await pending.WaitAsync(last.Token);
            }
            var options = HttpContext.RequestServices.GetService<IOptions<JsonOptions>>()?.Value.JsonSerializerOptions;
            var response = result switch
            {
                ContentResult { StatusCode: null or 200, Content: { } body } content => new RecommendationResponse(body, content.ContentType ?? "application/json", 200),
                JsonResult { StatusCode: null or 200 } json => new RecommendationResponse(
                    JsonSerializer.Serialize(json.Value, json.SerializerSettings as JsonSerializerOptions ?? options), json.ContentType ?? "application/json", 200),
                _ => null
            };
            // An answer that used the whole budget may be one the budget cut short; keeping it for six hours would leave
            // the listener that short list every time, so only answers well in time are kept, and only complete radios.
            if (response != null && _radioKeepable != false && !linked.IsCancellationRequested &&
                clock.GetUtcNow() < bounded.Deadline - DeadlineMargin)
            {
                using var body = JsonDocument.Parse(response.Body);
                if (body.RootElement.TryGetProperty("Items", out var items) && items.GetArrayLength() > 0 &&
                    (kind != "similar" || !body.RootElement.TryGetProperty("AllstarrBasedOn", out _)))
                    await _cache.SetAsync(key, response, TimeSpan.FromHours(6));
            }
            return result;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !aborted.IsCancellationRequested)
        {
            return kind == "instant" ? CreateProtocolResponse(_interactionProtocolAdapter.ShapeInstantMix([])) :
                _responseBuilder.CreateJsonResponse(new { Items = Array.Empty<object>(), TotalRecordCount = 0, StartIndex = 0 });
        }
        finally
        {
            HttpContext.Items[ProtocolExecutionContextFactory.HttpContextItemKey] = original;
        }
    }
}
