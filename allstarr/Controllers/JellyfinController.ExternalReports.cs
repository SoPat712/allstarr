using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Services.Jellyfin;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Controllers;

public partial class JellyfinController
{
    private JsonObject BuildExternalReport(JsonElement payload, string itemId, Song? song, string? deviceId)
    {
        var supplied = JsonNode.Parse(payload.GetRawText())!.AsObject();
        supplied["ItemId"] = itemId;
        var previous = string.IsNullOrWhiteSpace(deviceId) ? null : _sessionManager.GetExternalReport(PlaybackSessionKey(deviceId), includeStopped: true);
        var sameOccurrence = previous != null && JellyfinExternalPlaybackReport.SameOccurrence(previous, supplied);
        var report = sameOccurrence ? previous! : new JsonObject();
        if (!sameOccurrence && previous != null)
        {
            foreach (var field in new[] { "IsMuted", "VolumeLevel", "RepeatMode", "PlaybackOrder" })
                if (previous.ContainsKey(field)) report[field] = previous[field]?.DeepClone();
            var sessionId = JellyfinExternalPlaybackReport.Text(supplied, "SessionId");
            if (sessionId == null || sessionId == JellyfinExternalPlaybackReport.Text(previous, "SessionId"))
                foreach (var field in new[] { "SessionId", "NowPlayingQueue" })
                    if (previous.ContainsKey(field)) report[field] = previous[field]?.DeepClone();
        }
        report.Remove("EventName");
        foreach (var property in supplied)
        {
            if (!JellyfinExternalPlaybackReport.KeptFields.Contains(property.Key)) continue;
            if (property.Key == "NowPlayingQueue" && property.Value == null) continue;
            report[property.Key] = property.Value?.DeepClone();
        }
        report["ItemId"] = itemId;
        if (song != null || report["Item"] == null)
            report["Item"] = ExternalPlaybackItem(itemId, song);
        report["PositionTicks"] = WithinSong(ParsePlaybackPositionTicks(payload) ?? report["PositionTicks"]?.GetValue<long>() ?? 0, song);
        report["IsPaused"] ??= false;
        report["IsMuted"] ??= false;
        report["CanSeek"] ??= true;
        report["PlayMethod"] ??= "DirectPlay";
        return report;
    }

    // Feishin gives the end of a song in milliseconds where seconds belong; twice the length or more is taken as the end.
    private static long WithinSong(long position, Song? song) =>
        song?.Duration is > 0 and var seconds && position > seconds * 2 * TimeSpan.TicksPerSecond ? seconds * TimeSpan.TicksPerSecond : position;

    private static JsonObject ExternalPlaybackItem(string itemId, Song? song)
    {
        static string? Given(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        var artists = song?.Artists?.Select(Given).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
        if (artists.Count == 0) artists.Add(Given(song?.Artist) ?? "Unknown artist");

        var item = new JsonObject
        {
            ["Id"] = itemId,
            ["Type"] = "Audio",
            ["MediaType"] = "Audio",
            ["Name"] = Given(song?.Title) ?? "Unknown",
            ["Artists"] = JsonSerializer.SerializeToNode(artists),
            ["Album"] = Given(song?.Album) ?? "Unknown album",
            ["AlbumArtist"] = Given(song?.AlbumArtist) ?? Given(song?.Artist) ?? artists[0],
            ["RunTimeTicks"] = song?.PreciseDuration is { Ticks: > 0 } precise
                ? precise.Ticks
                : Math.Max(0L, song?.Duration ?? 0) * TimeSpan.TicksPerSecond,
            ["ImageTags"] = new JsonObject { ["Primary"] = $"{itemId}-art-v3" },
            ["AlbumId"] = song?.AlbumId
        };
        if (song?.Track is { } track) item["IndexNumber"] = track;
        return item;
    }

    private bool IsNewExternalOccurrence(JellyfinSessionKey session, JsonElement payload)
    {
        var previous = _sessionManager.GetExternalReport(session);
        return previous != null && !JellyfinExternalPlaybackReport.SameOccurrence(previous,
            JsonNode.Parse(payload.GetRawText())!.AsObject());
    }

    private bool ObservePlaybackActivity(PlaybackReport report, bool stopped = false)
    {
        if (report.Session is not { } session || string.IsNullOrWhiteSpace(report.ItemId)) return false;
        bool? paused = report.Payload.TryGetProperty("IsPaused", out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : null;
        return _sessionManager.ObservePlaybackReport(session, report.Receipt, report.ItemId, ParsePlaybackPositionTicks(report.Payload),
            paused, JsonNode.Parse(report.Payload.GetRawText())!.AsObject(), stopped);
    }

    private async Task<bool> ObserveExternalReportAsync(JsonObject report, PlaybackTransition transition, string? deviceId,
        JellyfinSessionManager.PlaybackReportReceipt receipt, bool stopped = false, bool failed = false)
    {
        var signalType = transition is PlaybackTransition.Start or PlaybackTransition.InferredStart ? "start" :
            transition is PlaybackTransition.Stop or PlaybackTransition.InferredStop ? "stop" : null;
        if (signalType != null)
            await _cache.SetStringAsync(PlaybackSignalCacheKey(signalType, deviceId,
                JellyfinExternalPlaybackReport.Text(report, "ItemId") + ":" + JellyfinExternalPlaybackReport.SignalSession(report)),
                "1", PlaybackSignalDedupeWindow);
        var accepted = !string.IsNullOrWhiteSpace(deviceId) &&
            _sessionManager.UpdateExternalReport(PlaybackSessionKey(deviceId), report, receipt, stopped);
        await QueuePlaybackSignalAsync(transition, JellyfinExternalPlaybackReport.Text(report, "ItemId"), deviceId,
            JellyfinExternalPlaybackReport.SignalSession(report), report["PositionTicks"]?.GetValue<long>(),
            paused: report["IsPaused"]?.ToString().Equals("true", StringComparison.OrdinalIgnoreCase) == true,
            failed: failed || report["Failed"]?.ToString().Equals("true", StringComparison.OrdinalIgnoreCase) == true);
        return accepted;
    }

    private string ExternalDedupeItem(string itemId, JsonElement payload, string? deviceId)
    {
        var current = JsonNode.Parse(payload.GetRawText())!.AsObject();
        var previous = string.IsNullOrWhiteSpace(deviceId) ? null : _sessionManager.GetExternalReport(PlaybackSessionKey(deviceId), includeStopped: true);
        if (previous != null && JellyfinExternalPlaybackReport.SameOccurrence(previous, current))
            foreach (var field in new[] { "PlaySessionId", "SessionId", "PlaylistItemId" })
                current[field] ??= previous[field]?.DeepClone();
        return itemId + ":" + JellyfinExternalPlaybackReport.SignalSession(current);
    }

    private Task<bool> IsDuplicateExternalSignalAsync(string signalType, string? deviceId, string itemId, JsonElement payload) =>
        _cache.ExistsAsync(PlaybackSignalCacheKey(signalType, deviceId, ExternalDedupeItem(itemId, payload, deviceId)));

    private bool IsStaleExternalStop(JellyfinSessionKey session, string itemId, JsonElement payload)
    {
        var tracked = _sessionManager.GetLastPlayingItemId(session);
        return tracked != null && (tracked != itemId || IsNewExternalOccurrence(session, payload));
    }

    private async Task<IActionResult> ReadPlaybackSessionsAsync()
    {
        var endpoint = "Sessions" + Request.QueryString.Value;
        var upstream = await _proxyService.SendPassthroughResponseAsync(Request, endpoint, HttpContext.RequestAborted, readHere: true);
        if (!upstream.IsSuccessStatusCode || upstream.Content.Headers.ContentType?.MediaType != "application/json")
            return new ProtocolRelayResponseResult(upstream);

        try
        {
            var body = await upstream.Content.ReadAsStringAsync(HttpContext.RequestAborted);
            var context = HttpContext.RequireProtocolExecutionContext();
            var projection = _sessionManager.ProjectExternalSessions(body, context.BackendInstanceId);
            if (projection != null)
            {
                var serverId = await _proxyService.GetServerIdAsync(context.BackendInstanceId, HttpContext.RequestAborted);
                projection = _sessionManager.ProjectExternalSessions(body, context.BackendInstanceId, serverId) ?? projection;
            }
            projection = await HideSyntheticPlaysAsync(projection ?? body, context) ?? projection;
            if (projection != null)
            {
                upstream.Content.Dispose();
                upstream.Content = new StringContent(projection, Encoding.UTF8, "application/json");
                upstream.Headers.ETag = null;
                upstream.Headers.CacheControl = new() { Private = true, NoStore = true };
            }
        }
        catch (JsonException) { }
        return new ProtocolRelayResponseResult(upstream);
    }

    // The sessions without what synthetic accounts play from a source, or null when none does.
    private async Task<string?> HideSyntheticPlaysAsync(string body, ProtocolExecutionContext context)
    {
        using var sessions = JsonDocument.Parse(body);
        if (sessions.RootElement.ValueKind != JsonValueKind.Array) return null;
        var changed = false;
        var rows = new List<string>();
        foreach (var row in sessions.RootElement.EnumerateArray())
        {
            var raw = row.GetRawText();
            if (await IsSyntheticPlayAsync(row, context))
            {
                var hidden = JsonNode.Parse(raw)!.AsObject();
                hidden.Remove("NowPlayingItem");
                hidden.Remove("PlayState");
                hidden["NowPlayingQueue"] = new JsonArray();
                raw = hidden.ToJsonString();
                changed = true;
            }
            rows.Add(raw);
        }
        return changed ? "[" + string.Join(',', rows) + "]" : null;
    }

    private async Task<bool> IsSyntheticPlayAsync(JsonElement row, ProtocolExecutionContext context)
    {
        if (TryReadStringProperty(row, "UserId") is not { } userId || !row.TryGetProperty("NowPlayingItem", out var item) ||
            TryReadStringProperty(item, "Id") is not { } itemId || !IsProviderPlay(itemId)) return false;
        if (context.Principal is { IsSynthetic: true } principal && principal.BackendPrincipalId == userId) return true;
        return HttpContext.RequestServices.GetService<IDbContextFactory<AllstarrDbContext>>() is { } factory &&
            await SyntheticActivityPolicy.IsSyntheticPrincipalAsync(factory, "jellyfin", context.BackendInstanceId, userId, HttpContext.RequestAborted);

        // Jellyfin lists a provider song under the id it was reported with.
        bool IsProviderPlay(string id) => SyntheticActivityPolicy.IsProviderItem(id) ||
            TryReadStringProperty(row, "DeviceId") is { } deviceId &&
            _sessionManager.GetExternalReport(new(context.BackendInstanceId, userId, deviceId), includeStopped: true) is { } report &&
            JellyfinExternalPlaybackReport.Text(report, "ItemId") is { } tracked && SyntheticActivityPolicy.IsProviderItem(tracked) &&
            Guid.TryParse(id, out var upstreamId) && upstreamId == Guid.Parse(JellyfinExternalPlaybackReport.UpstreamId(tracked));
    }
}
